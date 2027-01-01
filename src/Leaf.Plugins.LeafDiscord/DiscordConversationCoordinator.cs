using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Leaf.Sdk.Services;
using Microsoft.Extensions.Logging;

namespace Leaf.Plugins.LeafDiscord;

internal sealed record DiscordPreparedOutreach(
    string Content,
    string DeliveryContent,
    IReadOnlyList<ExternalConversationOutputAsset> OutputAssets,
    bool HiddenCharacters = false);

internal sealed record DiscordPreparedCorrection(
    string? DeliveryContent,
    IReadOnlyList<ExternalConversationOutputAsset>? OutputAssets,
    bool HiddenCharacters = false);

/// <summary>Who an outbound review is for when the text does not come from a binding's own reply.</summary>
internal sealed record DiscordOutgoingContext(
    string? OwnerUserId,
    string AgentId,
    string SourceRef,
    string Audience,
    bool AudienceIsOwner = false);

/// <summary>Who will read an outbound reply: the phrase the Sentinel is told, and whether the bridge
/// has verified the reader is the owner themself (never true for anything but a Discord direct message).</summary>
internal readonly record struct DiscordAudience(string Description, bool IsOwner);

/// <summary>
/// The outbound Sentinel refused content on a path that answers its caller directly (outreach,
/// forum posts, owner DMs, corrections, channel names and topics). Nothing was sent to Discord.
/// The endpoint filter turns it into 422 (held) or 503 (unavailable) with the verdict.
/// </summary>
public sealed class DiscordSentinelRefusedException(bool unavailable, JsonObject review) : Exception(
    unavailable
        ? "The outbound Sentinel review is unavailable, so nothing was sent to Discord."
        : "The outbound Sentinel held this content, so nothing was sent to Discord.")
{
    public bool Unavailable { get; } = unavailable;
    public JsonObject Review { get; } = review;
    internal string? ApprovalMessageUid { get; init; }
}

public sealed partial class DiscordConversationCoordinator(
    DiscordBindingStore bindings,
    DiscordDeliveryStore deliveries,
    DiscordBotConfigurationStore botConfigurations,
    DiscordBehaviorStore behaviors,
    DiscordRuntimeOptionsResolver runtimeOptions,
    DiscordUserIdentityResolver userIdentities,
    IComputeGateway compute,
    IEnumerable<IExternalAgentConversationProvider> providers,
    PromptInjectionDetector injection,
    DiscordEgressGuard egress,
    DiscordTypingLeases typing,
    ILogger<DiscordConversationCoordinator> logger,
    IUntrustedContentReview? sentinel = null,
    TimeProvider? time = null,
    DiscordConversationLeadStore? leads = null,
    DiscordOutreachApprovalStore? approvals = null,
    IAssets? ownerTurnAssets = null,
    DiscordUnansweredNotifier? unansweredNotifier = null) : IDisposable
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly DiscordConversationLeadStore leadStore =
        leads ?? new DiscordConversationLeadStore(botConfigurations.EntityStore);

    internal DiscordConversationLeadStore Leads => leadStore;

    /// <summary>The binding's lead when a private discussion currently leads it.</summary>
    public async Task<DiscordConversationLead?> ActiveLeadAsync(
        DiscordBinding binding, CancellationToken ct = default)
        => await leadStore.GetAsync(binding, ct) is { } lead && lead.IsActive(clock.GetUtcNow())
            ? lead
            : null;

    /// <summary>Why a reply was taken off the outbox when a discussion took the lead.</summary>
    internal const string WithheldForLeadReason = "conversation_lead";

    /// <summary>
    /// A reply the session itself wrote: not owner outreach, not a bridge notice, and not a
    /// message delivered before its transcript copy existed.
    /// </summary>
    internal static bool IsSessionReply(DiscordDelivery delivery)
        => delivery.Kind == DiscordDeliveryStore.MessageKind
           && delivery.ReviewExempt is null
           && delivery.MessageUid is { } messageUid
           && !messageUid.StartsWith("discord-outreach-", StringComparison.Ordinal);

    /// <summary>
    /// A session reply already in the outbox when a private discussion took the lead (written
    /// before the claim, or by a reconcile that raced it) is not posted while that discussion
    /// leads: it is recorded as unposted, exactly like a reply written during the lead. A reply
    /// Discord already shows part of is finished instead.
    /// </summary>
    public async Task<bool> WithholdForLeadAsync(
        DiscordBinding binding, DiscordDelivery delivery, CancellationToken ct = default)
    {
        if (!IsSessionReply(delivery) || await ActiveLeadAsync(binding, ct) is null) return false;
        if (!await deliveries.WithholdUnsentMessageAsync(
                binding, delivery.MessageUid!, WithheldForLeadReason, ct))
            return false;
        await leadStore.RecordUnpostedReplyAsync(binding, delivery.MessageUid!, ct);
        logger.LogInformation(
            "Discord reply {MessageUid} on {BindingId} was not posted: a private discussion took the lead before it was sent",
            delivery.MessageUid, binding.BindingId);
        return true;
    }

    internal DiscordConversationCoordinator(
        DiscordBindingStore bindings,
        DiscordDeliveryStore deliveries,
        DiscordBotConfigurationStore botConfigurations,
        DiscordRuntimeOptionsResolver runtimeOptions,
        DiscordUserIdentityResolver userIdentities,
        IComputeGateway compute,
        IEnumerable<IExternalAgentConversationProvider> providers,
        PromptInjectionDetector injection,
        DiscordEgressGuard egress,
        DiscordTypingLeases typing,
        ILogger<DiscordConversationCoordinator> logger,
        IUntrustedContentReview? sentinel = null,
        TimeProvider? time = null)
        : this(bindings, deliveries, botConfigurations,
            new DiscordBehaviorStore(botConfigurations.EntityStore),
            runtimeOptions, userIdentities, compute, providers, injection,
            egress, typing, logger, sentinel, time)
    {
    }

    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);
    // Sessions RedCompute already knows are delivered as one message; a restart asks once more per session.
    private readonly ConcurrentDictionary<string, byte> deliveredAsOneMessage = new(StringComparer.Ordinal);
    private readonly List<IDisposable> subscriptions = [];

    public event Action<DiscordBinding>? Reconciled;

    /// <summary>
    /// Raised when Sentinel-blocked work (a refused inbound message or an unavailable outbound
    /// review) should be retried at the given time, so the host can wake the binding then.
    /// </summary>
    public event Action<DiscordBinding, DateTimeOffset>? RetryDue;

    public void Start()
    {
        if (subscriptions.Count > 0) return;
        foreach (var provider in providers)
            subscriptions.Add(provider.SubscribeSettled(OnSettledAsync));
    }

    public async Task<ExternalConversationAdmission?> SubmitAsync(
        DiscordBinding binding,
        string discordMessageId,
        ExternalRequestor requestor,
        string content,
        IReadOnlyList<ExternalConversationAttachment>? attachments = null,
        CancellationToken ct = default,
        JsonObject? guildContext = null,
        JsonObject? behaviorContext = null,
        JsonObject? relayContext = null,
        DiscordChannelGapSource? channelGap = null,
        DiscordAddressing? addressing = null)
    {
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            binding = await bindings.GetAsync(binding.EntityId, ct)
                ?? throw new InvalidOperationException("Discord binding disappeared during delivery");
            if (!binding.Enabled) return null;

            // A retried delivery reuses the gap captured when it was first received, so it
            // can neither duplicate nor reshuffle the messages its session sees.
            var existing = await deliveries.FindInboundAsync(binding, discordMessageId, ct);
            if (existing is not null && existing.State != "received") return null;
            var channelGapRecord = existing is not null
                ? existing.Payload?["channel_gap"]?.DeepClone() as JsonObject
                : await ReadChannelGapAsync(binding, discordMessageId, channelGap, ct);
            var sessionContent = DiscordChannelGaps.Compose(channelGapRecord, content);
            // Addressing is captured once with the gap, so a retry tells the session the same.
            var addressingRecord = existing is not null
                ? existing.Payload?["addressing"]?.DeepClone() as JsonObject
                : addressing is null
                    ? null
                    : await DiscordAddressings.ToRecordAsync(
                        addressing,
                        (authorId, token) => userIdentities.ResolveAsync(
                            authorId, binding.OwnerId, token),
                        ct);

            if (behaviorContext is null)
            {
                var config = await botConfigurations.FindByApplicationIdAsync(
                    binding.ApplicationId, ct);
                behaviorContext = config is null
                    ? new DiscordBehavior(
                        null, Guid.Empty,
                        binding.Kind == "dm"
                            ? DiscordBehaviorScopes.DmDefault
                            : DiscordBehaviorScopes.Default,
                        binding.GuildId, binding.ConversationId,
                        binding.ResponseMode, null, "", true,
                        Persisted: false).ToTrustedMetadata()
                    : (await behaviors.ResolveAsync(config, binding, ct))
                        .ToTrustedMetadata();
            }

            var ownerDisplayName = await userIdentities.ResolveDisplayNameAsync(
                binding.OwnerId, ct);
            var assessment = injection.Assess(sessionContent, ownerDisplayName);
            var verifiedUser = await userIdentities.ResolveAsync(
                requestor.ExternalId, binding.OwnerId, ct);
            var payload = new JsonObject
            {
                ["content"] = content,
                ["requestor"] = new JsonObject
                {
                    ["id"] = requestor.ExternalId,
                    ["display_name"] = requestor.DisplayName,
                    ["username"] = requestor.Username,
                },
                ["injection_risk"] = new JsonObject
                {
                    ["score"] = assessment.Score,
                    ["signals"] = new JsonArray(assessment.Signals.Select(signal => (JsonNode?)signal).ToArray()),
                    ["advisory_only"] = true,
                },
                ["verified_leaf_user"] = VerifiedUserJson(verifiedUser),
                ["attachments"] = new JsonArray((attachments ?? []).Select(item => (JsonNode?)new JsonObject
                {
                    ["id"] = item.Id,
                    ["name"] = item.Name,
                    ["media_type"] = item.MediaType,
                    ["size"] = item.Size,
                    ["sha256"] = item.Sha256,
                    ["scope_token"] = item.ScopeToken,
                }).ToArray()),
                ["guild_context"] = guildContext?.DeepClone(),
                ["behavior_context"] = behaviorContext.DeepClone(),
                ["relay_context"] = relayContext?.DeepClone(),
                ["channel_gap"] = channelGapRecord,
                ["addressing"] = addressingRecord,
            };
            var (delivery, isNew) = await deliveries.ReceiveAsync(binding, discordMessageId, payload, ct);
            if (!isNew || delivery.State != "received") return null;

            // Fail closed: a message waits while the Sentinel is unavailable, and every later
            // message of the binding waits behind it, so the session never sees them out of order.
            var now = clock.GetUtcNow();
            if (delivery.SentinelRefused && now - delivery.CreatedAt > InboundRefusalWindow)
            {
                await deliveries.RefuseInboundAsync(delivery, ct);
                logger.LogWarning(
                    "Discord message {MessageId} on {BindingId} was refused for good: the Sentinel stayed unavailable",
                    discordMessageId, binding.BindingId);
                return null;
            }
            if (await deliveries.HasEarlierRefusedInboundAsync(binding, delivery, ct))
            {
                delivery = await deliveries.DeferInboundAsync(delivery, delivery.Attempts, now, ct);
                return RefusedAdmission(delivery);
            }

            var (provider, handle, attached) = await EnsureConversationAsync(
                binding, ct, MessageCause(verifiedUser));
            binding = attached;
            var serverMap = DiscordServerMapDisclosure.Plan(binding, guildContext);
            JsonObject? leadContext = null;
            async Task<ExternalConversationAdmission> SendToSessionAsync()
            {
                // The delivery payload keeps the full captured map so a retry re-plans against
                // whatever the session actually holds; only the session-bound turn is compacted.
                serverMap = DiscordServerMapDisclosure.Plan(binding, guildContext);
                var sessionGuildContext = serverMap.GuildContext;
                // Owner messages the session has not heard, and any lead, change only what the
                // session is told and (while a discussion leads) what the bridge posts afterwards.
                // The turn itself, and its inbound review, are the same.
                var lead = await leadStore.GetAsync(binding, ct);
                leadContext = DiscordConversationLeadStore.SessionContext(lead, now);
                var metadata = new JsonObject
                {
                    ["transport"] = "discord",
                    ["binding_id"] = binding.BindingId,
                    ["generation"] = binding.Generation,
                    ["owner_user_id"] = binding.OwnerId,
                    ["agent_id"] = binding.AgentId,
                    ["session_quality_mode"] = binding.SessionQualityMode,
                    ["injection_risk_score"] = assessment.Score,
                    ["untrusted"] = true,
                    ["verified_leaf_user"] = VerifiedUserJson(verifiedUser),
                    ["discord_addressing"] = addressingRecord?.DeepClone(),
                    ["discord_guild_context"] = sessionGuildContext?.DeepClone(),
                    ["discord_behavior"] = behaviorContext.DeepClone(),
                    ["leaf_community_peer"] = relayContext?.DeepClone(),
                    ["outbound_sentinel_reviews"] = await OutboundReviewsForSessionAsync(binding, ct),
                    [DiscordSessionRecovery.RecoversLostSessionMetadataKey] = true,
                };
                if (leadContext is not null)
                    metadata["discord_conversation_lead"] = leadContext;
                return await provider.SendAsync(handle, new ExternalConversationInput(
                    discordMessageId,
                    requestor,
                    sessionContent,
                    attachments ?? [],
                    metadata), ct);
            }

            ExternalConversationAdmission admission;
            try
            {
                admission = await SendToSessionAsync();
                if (admission.Disposition == DiscordSessionRecovery.SessionLostDisposition)
                {
                    (binding, handle, delivery) = await RecoverLostSessionAsync(
                        binding, provider, handle, delivery, MessageCause(verifiedUser), ct);
                    sessionContent = DiscordChannelGaps.Compose(
                        delivery.Payload?["channel_gap"], content);
                    admission = await SendToSessionAsync();
                    if (admission.Disposition == DiscordSessionRecovery.SessionLostDisposition)
                        throw new InvalidOperationException(
                            "The session opened to recover a lost conversation was lost as well");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A provider failure waits like a Sentinel refusal does, instead of being
                // retried at the maintenance loop's own pace for as long as it lasts.
                var attempts = delivery.Attempts + 1;
                var retryAt = now + InboundRetryDelay(attempts);
                await deliveries.DeferFailedInboundAsync(delivery, attempts, retryAt, ex.Message, ct);
                RetryDue?.Invoke(binding, retryAt);
                throw;
            }
            if (admission.Disposition == ExternalConversationDispositions.RefusedSentinelUnavailable)
            {
                var attempts = delivery.Attempts + 1;
                var retryAt = now + InboundRetryDelay(attempts);
                var firstRefusal = !delivery.SentinelRefused;
                delivery = await deliveries.DeferInboundAsync(delivery, attempts, retryAt, ct);
                // One static notice per binding per quarter hour, not one per message.
                if (firstRefusal)
                    await EnqueueNoticeAsync(binding,
                        $"sentinel-unavailable-in:{now.ToUnixTimeSeconds() / 900}",
                        InboundUnavailableNotice, ct);
                logger.LogWarning(
                    "Discord message {MessageId} on {BindingId} is waiting: the Sentinel is unavailable (attempt {Attempts})",
                    discordMessageId, binding.BindingId, attempts);
                RetryDue?.Invoke(binding, retryAt);
                return admission;
            }
            if (serverMap.NextState is { } disclosed)
                binding = await bindings.RecordServerMapDisclosureAsync(binding, disclosed, ct);
            await deliveries.MarkAdmittedAsync(delivery, admission, ct);
            await bindings.MarkReceivedAsync(binding, discordMessageId, ct);
            binding = await bindings.MarkDeliveredAsync(binding, discordMessageId, ct);
            if (leadContext is not null)
                await leadStore.RecordAdmittedTurnAsync(binding, discordMessageId, leadContext, now, ct);
            binding = await FollowAnswerAsync(binding, discordMessageId, admission.MessageUid,
                requestor.DisplayName, now, addressingRecord, relayContext, ct);
            await deliveries.CancelPendingOutboundAsync(
                binding.BindingId,
                binding.Generation,
                NoticeMessageUid(binding, discordMessageId),
                ct);
            return admission;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<JsonObject?> ReadChannelGapAsync(
        DiscordBinding binding, string discordMessageId, DiscordChannelGapSource? source,
        CancellationToken ct)
    {
        // Every DM is admitted, so a DM session has no unseen channel history to carry.
        if (source is null || binding.Kind == "dm") return null;
        try
        {
            var gap = await source(binding, ct);
            return gap is null ? null : DiscordChannelGaps.ToRecord(gap);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Earlier history is context, not a precondition: admit the turn and say so.
            logger.LogWarning(ex,
                "Discord channel gap for message {MessageId} on {BindingId} could not be read",
                discordMessageId, binding.BindingId);
            return DiscordChannelGaps.ToRecord(DiscordChannelGap.UnavailableGap);
        }
    }

    public async Task RetryPendingAsync(DiscordBinding binding, CancellationToken ct = default)
    {
        var now = clock.GetUtcNow();
        foreach (var delivery in await deliveries.PendingInboundAsync(binding.BindingId, ct))
        {
            // A row from an older generation belongs to a context that was cleared. A row ahead
            // of the binding is a recovery that stopped halfway: submitting it finishes the job.
            if (delivery.Generation < binding.Generation || delivery.DiscordId is null
                || delivery.Payload is not JsonObject payload)
                continue;
            // A message waiting on the Sentinel or a failed provider holds every later one until
            // it is due.
            if (delivery.NextAttemptAt > now) break;
            var requestorNode = payload["requestor"] as JsonObject;
            var externalId = JsonRead.String(requestorNode ?? [], "id");
            var displayName = JsonRead.String(requestorNode ?? [], "display_name");
            var content = JsonRead.String(payload, "content");
            if (externalId is null || displayName is null || content is null) continue;
            var recovered = (payload["attachments"] as JsonArray)?.OfType<JsonObject>()
                .Select(item => new ExternalConversationAttachment(
                    JsonRead.String(item, "id") ?? "",
                    JsonRead.String(item, "name") ?? "attachment",
                    JsonRead.String(item, "media_type") ?? "application/octet-stream",
                    JsonRead.Long(item, "size", 0),
                    JsonRead.String(item, "sha256") ?? "",
                    JsonRead.String(item, "scope_token") ?? ""))
                .ToArray() ?? [];
            var admission = await SubmitAsync(binding, delivery.DiscordId,
                new ExternalRequestor(externalId, displayName,
                    JsonRead.String(requestorNode ?? [], "username")), content, recovered, ct,
                payload["guild_context"]?.DeepClone() as JsonObject,
                payload["behavior_context"]?.DeepClone() as JsonObject,
                payload["relay_context"]?.DeepClone() as JsonObject);
            if (admission?.Disposition == ExternalConversationDispositions.RefusedSentinelUnavailable)
                break;
        }
    }

    internal const string InboundUnavailableNotice =
        "I can't read messages right now, my safety check is unavailable. " +
        "I'll read yours once it's back; if I don't answer, try again in a bit.";

    internal const string OutboundUnavailableNotice =
        "I wrote a reply but couldn't send it, my safety check is unavailable. Try again in a bit.";

    /// <summary>How long a refused message keeps waiting for the Sentinel before it is dropped
    /// from the session (it stays stored as <c>refused</c>).</summary>
    internal static readonly TimeSpan InboundRefusalWindow = TimeSpan.FromMinutes(30);

    /// <summary>Unavailable outbound reviews are asked this many times before the reply is withheld.</summary>
    internal const int MaxOutboundReviewAttempts = 4;

    internal static TimeSpan InboundRetryDelay(int attempts)
        => TimeSpan.FromSeconds(Math.Min(480, 30 * Math.Pow(2, Math.Max(0, attempts - 1))));

    internal static TimeSpan OutboundRetryDelay(int attempts)
        => TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Max(0, attempts - 1)));

    private static ExternalConversationAdmission RefusedAdmission(DiscordDelivery delivery)
        => new($"discord-refused-{delivery.DiscordId}",
            ExternalConversationDispositions.RefusedSentinelUnavailable);

    public Task<(DiscordBinding Binding, string MessageUid)> SendProactiveAsync(
        DiscordBinding binding,
        string requestId,
        string content,
        CancellationToken ct = default)
        => SendProactiveCoreAsync(
            binding, requestId, content, null, null, null, null, [], null, ct);

    public Task<(DiscordBinding Binding, string MessageUid)> RecordDeliveredProactiveAsync(
        DiscordBinding binding,
        string requestId,
        string content,
        string discordMessageId,
        CancellationToken ct = default,
        bool ownerApproved = false)
        => SendProactiveCoreAsync(
            binding, requestId, content, null, null, discordMessageId, null, [], null, ct, ownerApproved);

    public Task<(DiscordBinding Binding, string MessageUid)> RecordDeliveredProactiveAsync(
        DiscordBinding binding,
        string requestId,
        string content,
        string? deliveryContent,
        IReadOnlyList<ExternalConversationOutputAsset> outputAssets,
        string discordMessageId,
        CancellationToken ct = default)
        => SendProactiveCoreAsync(
            binding, requestId, content, null, null, discordMessageId,
            deliveryContent, outputAssets, null, ct);


    public async Task<DiscordBinding> EnsureReadyAsync(
        DiscordBinding binding, CancellationToken ct = default)
    {
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            binding = await bindings.GetAsync(binding.EntityId, ct)
                ?? throw new InvalidOperationException("Discord binding disappeared during setup");
            var (_, _, attached) = await EnsureConversationAsync(binding, ct);
            return attached;
        }
        finally
        {
            gate.Release();
        }
    }
    public Task<(DiscordBinding Binding, string MessageUid)> SendExistingProactiveAsync(
        DiscordBinding binding,
        string requestId,
        string content,
        CancellationToken ct = default)
        => SendExistingProactiveAsync(
            binding, requestId, content, null, [], ct);

    public Task<(DiscordBinding Binding, string MessageUid)> SendExistingProactiveAsync(
        DiscordBinding binding,
        string requestId,
        string content,
        string? deliveryContent,
        IReadOnlyList<ExternalConversationOutputAsset> outputAssets,
        CancellationToken ct = default)
        => SendExistingProactiveAsync(
            binding, requestId, content, deliveryContent, outputAssets, null, ct);

    public Task<(DiscordBinding Binding, string MessageUid)> SendExistingProactiveAsync(
        DiscordBinding binding,
        string requestId,
        string content,
        string? deliveryContent,
        IReadOnlyList<ExternalConversationOutputAsset> outputAssets,
        DiscordOutreachProvenance? provenance,
        CancellationToken ct = default)
    {
        if (binding.SessionId is null || binding.ConversationHandleId is null)
            throw new DiscordBindingSessionChangedException(
                "The Discord binding has no existing Agent session");
        return SendProactiveCoreAsync(
            binding, requestId, content, binding.Generation, binding.SessionId,
            null, deliveryContent, outputAssets, provenance, ct);
    }

    internal DiscordPreparedCorrection InspectCorrection(
        string? content,
        string? deliveryContent,
        IReadOnlyList<ExternalConversationOutputAsset>? outputAssets)
    {
        string? inspectedCanonical = null;
        var hiddenCharacters = false;
        if (content is not null)
        {
            var inspected = egress.Inspect(content);
            hiddenCharacters |= inspected.Findings.Contains(DiscordEgressGuard.HiddenCharactersFinding);
            if (!inspected.Allowed)
                throw new ArgumentException(
                    "Discord correction content was rejected by the egress guard");
            inspectedCanonical = inspected.Content;
        }

        string? inspectedDelivery = null;
        if (deliveryContent is not null || inspectedCanonical is not null)
        {
            var inspected = egress.Inspect(deliveryContent ?? inspectedCanonical!);
            if (!inspected.Allowed)
                throw new ArgumentException(
                    "Discord correction delivery content was rejected by the egress guard");
            hiddenCharacters |= inspected.Findings.Contains(DiscordEgressGuard.HiddenCharactersFinding);
            inspectedDelivery = inspected.Content;
        }

        var inspectedAssets = outputAssets?.Select(asset =>
        {
            var description = egress.Inspect(asset.Description);
            return asset with
            {
                Description = description.Allowed
                              && !string.IsNullOrWhiteSpace(description.Content)
                    ? description.Content
                    : "Shared image",
            };
        }).ToArray();
        if (content is not null
            && deliveryContent is null
            && LooksLikePrivateAssetImageMarkdown(inspectedCanonical!))
            throw new ArgumentException(
                "Private RedLeaf Asset Markdown requires explicit Discord delivery content");

        return new DiscordPreparedCorrection(inspectedDelivery, inspectedAssets, hiddenCharacters);
    }

    private async Task<(DiscordBinding Binding, string MessageUid)> SendProactiveCoreAsync(
        DiscordBinding binding,
        string requestId,
        string content,
        long? expectedGeneration,
        string? expectedSessionId,
        string? deliveredDiscordMessageId,
        string? deliveryContent,
        IReadOnlyList<ExternalConversationOutputAsset>? outputAssets,
        DiscordOutreachProvenance? provenance,
        CancellationToken ct,
        bool ownerApproved = false)
    {
        // A message delivered before its transcript copy existed was reviewed by its caller
        // before Discord saw it; everything queued here is reviewed now, outside the gate.
        JsonObject? review = null;
        if (deliveredDiscordMessageId is null)
            // An exact retry of outreach that already passed (queued or sent) replays its
            // recorded verdict, so it returns its original result even while the Sentinel is down.
            review = await deliveries.FindOutboundReviewAsync(binding, OutreachMessageUid(binding, requestId), ct)
                is { } recorded && JsonRead.String(recorded, "outcome") == "delivered" ? recorded : null;
        if (deliveredDiscordMessageId is null && review is null)
        {
            var toReview = PrepareOutreach(content, deliveryContent, outputAssets);
            review = await ReviewOutgoingOrThrowAsync(
                await OutgoingContextAsync(binding, ct), toReview.DeliveryContent,
                toReview.OutputAssets, toReview.HiddenCharacters,
                $"outreach:{binding.BindingId}:{requestId}", ct);
        }
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            binding = await bindings.GetAsync(binding.EntityId, ct)
                ?? throw new InvalidOperationException("Discord binding disappeared during outreach");
            if (!binding.Enabled)
                throw new InvalidOperationException("Discord binding is disabled");
            if (expectedGeneration is not null
                && (binding.Generation != expectedGeneration
                    || !string.Equals(binding.SessionId, expectedSessionId,
                        StringComparison.Ordinal)
                    || binding.ConversationHandleId is null))
                throw new DiscordBindingSessionChangedException(
                    "The Discord binding session changed before the message was admitted");

            var prepared = PrepareOutreach(content, deliveryContent, outputAssets);
            if (expectedGeneration is not null && OutreachApprovals is { } store
                && await store.FindByKeyAsync(binding.EntityId, requestId, ct) is not null)
                throw new ArgumentException("This idempotency key belongs to private discussion outreach.");

            return await AdmitProactiveAsync(binding, requestId, prepared, review,
                deliveredDiscordMessageId, provenance, null, ct, ownerApproved);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<(DiscordBinding Binding, string MessageUid)> AdmitProactiveAsync(
        DiscordBinding binding, string requestId, DiscordPreparedOutreach prepared, JsonObject? review,
        string? deliveredDiscordMessageId, DiscordOutreachProvenance? provenance,
        DiscordOutreachApproval? approval, CancellationToken ct, bool ownerApproved = false)
    {
        var (_, handle, attached) = await EnsureConversationAsync(binding, ct);
        binding = attached;
        var messageUid = OutreachMessageUid(binding, requestId);
        using var inject = new HttpRequestMessage(
            HttpMethod.Post, $"/ai-session/sessions/{handle.SessionId}/inject")
        {
            Content = JsonContent.Create(new
            {
                role = "assistant",
                content = prepared.Content,
                messageUid,
                metadata = new
                {
                    app = "leaf-discord",
                    bindingId = binding.BindingId,
                    generation = binding.Generation,
                    origin = "agent-outreach",
                },
            }),
        };
        using var response = approval?.ReleasedAt is not null
            ? await InjectReleasedOutreachAsync(binding, approval, inject, ct)
            // The owner's own browser session carries no execution identity to inherit.
            : await compute.SendAsync(inject, ownerApproved
                ? await DiscordComputeProvenance.CreateAsync(
                    botConfigurations.EntityStore, binding.AgentId, binding.OwnerId,
                    [new ComputeContextReference("external-conversation", binding.BindingId),
                     new ComputeContextReference("session", handle.SessionId)], messageUid, ct)
                : null, ct);
        await EnsureInjectionAcceptedAsync(response, messageUid, ct);

        var message = new ExternalConversationMessage(
            new ExternalConversationCursor("leaf-discord-outreach", 0),
            messageUid, "assistant", "text", prepared.Content, DateTimeOffset.UtcNow,
            new JsonObject { ["origin"] = "agent-outreach" })
        {
            DeliveryContent = prepared.DeliveryContent,
            OutputAssets = prepared.OutputAssets,
        };
        var chunks = DiscordMessageChunker.Split(prepared.DeliveryContent);
        var assetGroups = prepared.OutputAssets.Chunk(10).ToArray();
        var deliveryCount = Math.Max(chunks.Count, assetGroups.Length);
        for (var i = 0; i < deliveryCount; i++)
        {
            var extra = review is null
                ? new JsonObject
                {
                    ["review_exempt"] = DiscordDeliveryStore.DeliveredBeforeTranscriptExemption,
                }
                : new JsonObject
                {
                    ["outbound_review"] = review.DeepClone(),
                    ["review_action"] = JsonRead.String(review, "outcome"),
                };
            if (provenance is not null)
            {
                extra["announcement"] = provenance.Announcement;
                extra["outreach_caller"] = provenance.CallerJson();
            }
            if (approval?.ReleasedAt is { } releasedAt)
            {
                extra["fixed_generation"] = true;
                extra["released_by"] = approval.ReleasedBy;
                extra["released_at"] = releasedAt.ToString("O");
            }
            var delivery = await deliveries.EnqueueOutboundAsync(
                binding,
                message,
                i,
                i < chunks.Count ? chunks[i] : "",
                i < assetGroups.Length ? assetGroups[i] : [],
                extra,
                ct);
            // An exact retry finds the first request's rows; its intent must not change.
            if (provenance is not null && delivery.Announcement != provenance.Announcement)
                throw new ArgumentException(
                    "This idempotency key was already used with a different announcement intent.");
            if (deliveredDiscordMessageId is not null)
            {
                if (deliveryCount != 1)
                    throw new InvalidOperationException(
                        "An already-delivered Discord message must fit in one chunk");
                await deliveries.MarkSentAsync(delivery, deliveredDiscordMessageId, ct);
            }
        }
        await RelayOwnerMessageAsync(binding, messageUid, prepared, ct);
        return (binding, messageUid);
    }

    /// <summary>
    /// The session's model never sees a transcript injection, so every owner message, led or
    /// not, waits until the session's next admitted turn carries it as trusted context. The
    /// message is already queued; failing to remember it must not fail the send.
    /// </summary>
    private async Task RelayOwnerMessageAsync(
        DiscordBinding binding, string messageUid, DiscordPreparedOutreach prepared,
        CancellationToken ct)
    {
        try
        {
            var text = string.Join("\n", new[] { prepared.DeliveryContent }
                .Concat(prepared.OutputAssets.Select(asset => $"[image: {asset.Description}]"))
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            await leadStore.RecordOwnerMessageAsync(binding, messageUid, text, clock.GetUtcNow(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex,
                "Discord message {MessageUid} on {BindingId} could not be kept for the session's next turn",
                messageUid, binding.BindingId);
        }
    }

    internal static string OutreachMessageUid(DiscordBinding binding, string requestId)
        => $"discord-outreach-{DiscordBindingStore.Hash($"{binding.BindingId}:{binding.Generation}:{requestId}")}";

    /// <summary>
    /// Applies the outreach egress contract without side effects, so a caller that must
    /// deliver to Discord before a transcript exists sends exactly what the outbox would.
    /// </summary>
    internal DiscordPreparedOutreach PrepareOutreach(
        string content,
        string? deliveryContent,
        IReadOnlyList<ExternalConversationOutputAsset>? outputAssets)
    {
        var inspected = egress.Inspect(content);
        if (!inspected.Allowed)
            throw new ArgumentException("Discord outreach content was rejected by the egress guard");
        var inspectedDelivery = egress.Inspect(deliveryContent ?? inspected.Content);
        var hiddenCharacters = inspected.Findings.Contains(DiscordEgressGuard.HiddenCharactersFinding)
            || inspectedDelivery.Findings.Contains(DiscordEgressGuard.HiddenCharactersFinding);
        if (!inspectedDelivery.Allowed)
            throw new ArgumentException(
                "Discord outreach delivery content was rejected by the egress guard");
        var inspectedAssets = (outputAssets ?? []).Select(asset =>
        {
            var description = egress.Inspect(asset.Description);
            return asset with
            {
                Description = description.Allowed
                    && !string.IsNullOrWhiteSpace(description.Content)
                        ? description.Content
                        : "Shared image",
            };
        }).ToArray();
        if (inspectedAssets.Length == 0
            && deliveryContent is null
            && LooksLikePrivateAssetImageMarkdown(inspected.Content))
            throw new ArgumentException(
                "Private RedLeaf Asset Markdown requires typed Discord output Assets");
        return new DiscordPreparedOutreach(
            inspected.Content, inspectedDelivery.Content, inspectedAssets, hiddenCharacters);
    }

    private static bool LooksLikePrivateAssetImageMarkdown(string content)
        => content.Contains("![", StringComparison.Ordinal)
           && content.Contains("/api/assets/", StringComparison.Ordinal);

    public async Task<DiscordBinding> ClearAsync(DiscordBinding binding, string requestId,
        CancellationToken ct = default)
    {
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            binding = await bindings.GetAsync(binding.EntityId, ct)
                ?? throw new InvalidOperationException("Discord binding disappeared during clear");
            if (string.Equals(binding.LastClearRequestId, requestId, StringComparison.Ordinal))
                return binding;
            var config = await botConfigurations.FindByApplicationIdAsync(
                binding.ApplicationId, ct)
                ?? throw new InvalidOperationException(
                    $"Discord application '{binding.ApplicationId}' is not configured.");
            var provider = ResolveProvider(config.AgentId);
            var nextGeneration = checked(binding.Generation + 1);
            var nextBinding = binding with
            {
                AgentId = config.AgentId,
                SessionQualityMode = config.SessionQualityMode,
            };
            var handle = await provider.OpenAsync(await OpenRequestAsync(nextBinding, nextGeneration,
                $"discord-clear:{binding.BindingId}:{nextGeneration}:{requestId}"), ct);
            await MarkDeliveredAsOneMessageAsync(nextBinding, handle, ct);
            var cleared = await bindings.AdvanceGenerationAndAttachAsync(
                binding, handle, requestId, ct, config.AgentId,
                config.SessionQualityMode);
            // A fresh start: nobody waits for the old context's answer any more.
            return cleared.Unanswered is null
                ? cleared
                : await bindings.SetUnansweredAsync(cleared, null, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The binding's session can never be resumed. Its generation ends the way a clear ends one,
    /// except that nothing waiting for it is left behind: settled replies are collected, the
    /// waiting rows move to the new generation, and the current message carries what the old
    /// transcript holds. The caller holds the binding's gate.
    /// </summary>
    private async Task<(DiscordBinding Binding, ExternalConversationHandle Handle, DiscordDelivery Delivery)>
        RecoverLostSessionAsync(
            DiscordBinding binding,
            IExternalAgentConversationProvider provider,
            ExternalConversationHandle lostHandle,
            DiscordDelivery delivery,
            string? cause,
            CancellationToken ct)
    {
        logger.LogWarning(
            "Discord binding {BindingId} lost session {SessionId} on generation {Generation}; opening the next one",
            binding.BindingId, binding.SessionId, binding.Generation);
        string? recovered = null;
        try
        {
            await ReconcileCoreAsync(binding, ct);
            binding = await bindings.GetAsync(binding.EntityId, ct) ?? binding;
            var lostBinding = binding;
            recovered = await DiscordSessionRecovery.ReadAsync(provider, lostHandle,
                (messageId, token) => deliveries.FindInboundAttributionAsync(lostBinding, messageId, token), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // What the old session held is context, not a precondition: recover without it.
            logger.LogWarning(ex,
                "Could not read the settled transcript of lost session {SessionId}", binding.SessionId);
        }
        if (recovered is not null)
            delivery = await deliveries.ReplaceInboundGapAsync(delivery,
                DiscordSessionRecovery.WithRecoveredConversation(
                    delivery.Payload?["channel_gap"], recovered), ct);

        var config = await botConfigurations.FindByApplicationIdAsync(binding.ApplicationId, ct)
            ?? throw new InvalidOperationException(
                $"Discord application '{binding.ApplicationId}' is not configured.");
        var nextGeneration = checked(binding.Generation + 1);
        var nextBinding = binding with
        {
            AgentId = config.AgentId,
            SessionQualityMode = config.SessionQualityMode,
        };
        var handle = await ResolveProvider(config.AgentId).OpenAsync(await OpenRequestAsync(
            nextBinding, nextGeneration,
            $"discord-recover:{binding.BindingId}:{nextGeneration}:{binding.SessionId}", cause), ct);
        await MarkDeliveredAsOneMessageAsync(nextBinding, handle, ct);
        // Waiting rows first: if the advance fails they are ahead of the binding, the next retry
        // finds the session lost again and finishes, whereas rows behind it would be stranded.
        await deliveries.MoveWaitingToGenerationAsync(
            binding.BindingId, binding.Generation, nextGeneration, ct);
        binding = await bindings.AdvanceGenerationAndAttachAsync(
            binding, handle, $"session-lost:{binding.SessionId}", ct,
            config.AgentId, config.SessionQualityMode);
        logger.LogInformation(
            "Discord binding {BindingId} recovered on generation {Generation}, session {SessionId}, carrying {Carried}",
            binding.BindingId, binding.Generation, binding.SessionId,
            recovered is null ? "no settled transcript" : "its settled transcript");
        return (binding, handle, delivery);
    }

    public async Task<bool> ReconcileAsync(DiscordBinding binding, CancellationToken ct = default)
    {
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = await bindings.GetAsync(binding.EntityId, ct);
            if (current is null || !current.Enabled
                || current.Generation != binding.Generation
                || !string.Equals(current.SessionId, binding.SessionId, StringComparison.Ordinal)
                || !string.Equals(current.ConversationHandleId, binding.ConversationHandleId,
                    StringComparison.Ordinal))
                return true;
            return await ReconcileCoreAsync(current, ct) && await SettleUnansweredAsync(current, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> ReconcileCoreAsync(
        DiscordBinding binding, CancellationToken ct)
    {
        if (binding.SessionId is null || binding.ConversationHandleId is null) return true;
        var typingSnapshot = typing.Capture(binding.BindingId);
        var provider = ResolveProvider(binding.AgentId);
        var handle = ToHandle(binding, provider.ProviderId);
        var cursor = binding.Epoch is null ? null : new ExternalConversationCursor(binding.Epoch, binding.Sequence);
        var showToolActivity = (await botConfigurations.FindByApplicationIdAsync(
            binding.ApplicationId, ct))?.ShowToolActivity ?? true;
        // While a private discussion leads, it is the only voice here: the session's replies,
        // tool markers and typing stay off Discord. A message that already has outbox rows
        // (outreach, bridge notices, a reply begun before the lead) goes through unchanged.
        var holdReplies = DiscordConversationLeadStore.HoldsReplies(
            await leadStore.GetAsync(binding, ct), binding, clock.GetUtcNow());
        while (true)
        {
            var page = await provider.ReadSettledAsync(handle, cursor, 100, ct);
            foreach (var message in page.Messages
                         .OrderBy(message => message.Cursor.Sequence)
                         .Where(message => message.Role == "assistant"))
            {
                if (DiscordControlMessages.IsNoReply(message.Content)) continue;
                // These injections have their own durable admission. In particular a restart
                // between injection and enqueue must never project canonical Markdown to Discord.
                if (message.MessageUid.StartsWith("discord-outreach-", StringComparison.Ordinal)
                    && OutreachApprovals is { } store
                    && await store.FindAsync(binding.EntityId, message.MessageUid, ct) is not null)
                    continue;
                if (holdReplies && message.Kind is "tool_use" or "tool_result" or "commentary")
                    continue;
                if (holdReplies && message.Kind == "text"
                    && !await deliveries.HasOutboundForMessageAsync(binding, message.MessageUid, ct))
                {
                    await leadStore.RecordUnpostedReplyAsync(binding, message.MessageUid, ct);
                    logger.LogInformation(
                        "Discord reply {MessageUid} on {BindingId} was not posted: a private discussion leads the conversation",
                        message.MessageUid, binding.BindingId);
                    continue;
                }
                if (message.Kind is "tool_use" or "tool_result")
                {
                    typing.Activate(binding.BindingId, message.MessageUid);
                    if (!showToolActivity) continue;
                    await deliveries.EnqueueProgressAsync(
                        binding,
                        message,
                        commentary: null,
                        marker: message.Kind == "tool_use"
                            ? DiscordDeliveryStore.ToolUseMarkerFor(message.ToolName, message.ToolInput)
                            : DiscordDeliveryStore.ToolResultMarker,
                        ct);
                    continue;
                }
                if (message.Kind is not ("text" or "commentary")) continue;
                if (message.Kind == "commentary")
                {
                    // No model-written text leaves unreviewed, and reviewing every progress note
                    // would delay the answer, so commentary is never posted. Tool markers (when
                    // shown) and typing still say that work is under way.
                    if (!string.IsNullOrWhiteSpace(message.Content))
                        typing.Activate(binding.BindingId, message.MessageUid);
                    continue;
                }

                var deliveryContent = message.Kind == "text"
                    ? message.DeliveryContent ?? message.Content ?? ""
                    : message.Content ?? "";
                var inspected = egress.Inspect(deliveryContent);
                if (!inspected.Allowed)
                {
                    logger.LogWarning("Discord egress rejected {MessageUid}: {Findings}",
                        message.MessageUid, string.Join(',', inspected.Findings));
                    continue;
                }
                var outputAssets = message.Kind == "text"
                    ? message.OutputAssets.Select(asset =>
                    {
                        var description = egress.Inspect(asset.Description);
                        return asset with
                        {
                            Description = description.Allowed
                                && !string.IsNullOrWhiteSpace(description.Content)
                                    ? description.Content
                                    : "Shared image",
                        };
                    }).ToArray()
                    : [];
                if (!string.IsNullOrWhiteSpace(inspected.Content) || outputAssets.Length > 0)
                    typing.Activate(binding.BindingId, message.MessageUid);
                // A reply reaches Discord only after its outbound Sentinel review. The review is
                // durable in the outbox (see ReviewPendingOutboundAsync). Without a verdict the
                // reply is not delivered.
                // A transcript copy of reviewed outreach finds its existing rows and adds none.
                var hidden = inspected.Findings.Contains(DiscordEgressGuard.HiddenCharactersFinding);
                var chunks = DiscordMessageChunker.Split(inspected.Content);
                var assetGroups = outputAssets.Chunk(10).ToArray();
                var deliveryCount = Math.Max(chunks.Count, assetGroups.Length);
                for (var i = 0; i < deliveryCount; i++)
                {
                    var chunk = i < chunks.Count ? chunks[i] : "";
                    IReadOnlyList<ExternalConversationOutputAsset> assets =
                        i < assetGroups.Length ? assetGroups[i] : [];
                    await deliveries.EnqueueOutboundForReviewAsync(
                        binding, message, i, chunk, assets, deliveryCount, TurnKey(binding),
                        hidden, ct);
                }
            }

            if (page.NextCursor is not null)
            {
                if (page.HasMore && cursor is not null
                    && page.NextCursor == cursor)
                    throw new InvalidOperationException(
                        "External conversation page claimed more records without advancing its cursor");
                binding = await bindings.AdvanceCursorAsync(binding, page.NextCursor, ct);
                cursor = binding.Epoch is null
                    ? page.NextCursor
                    : new ExternalConversationCursor(binding.Epoch, binding.Sequence);
            }
            else if (page.HasMore)
            {
                throw new InvalidOperationException(
                    "External conversation page claimed more records without a cursor");
            }

            if (page.HasMore) continue;
            if (page.IsQuiescent && typingSnapshot is { } snapshot)
                typing.CompleteQuiescent(snapshot);
            return page.IsQuiescent;
        }
    }

    internal const string WithheldReplyNotice =
        "I wrote a reply here but withheld it because it could have shared private information. " +
        "Ask again and I'll answer without it.";

    /// <summary>
    /// Runs the outbound Sentinel review for every reply chunk of the binding's current generation
    /// that is waiting in <see cref="DiscordDeliveryStore.ReviewingState"/>, one reply at a time in
    /// delivery order. The model call runs outside the binding gate. The verdict and the chosen
    /// action are written to the rows before the action, so after a restart the same action is
    /// replayed (each one is idempotent) instead of reviewing again. Returns whether any reply
    /// left review, so the caller can drain the outbox.
    /// </summary>
    public async Task<bool> ReviewPendingOutboundAsync(
        DiscordBinding binding, CancellationToken ct = default)
    {
        var progressed = false;
        while (true)
        {
            var current = await bindings.GetAsync(binding.EntityId, ct);
            if (current is null || !current.Enabled) return progressed;
            // Read under the gate: reconcile writes every chunk of a reply in one gate hold, so a
            // reply is never seen half written.
            IReadOnlyList<DiscordDelivery> pending;
            var gate = gates.GetOrAdd(current.BindingId, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(ct);
            try
            {
                pending = await deliveries.PendingReviewAsync(current.BindingId, current.Generation, ct);
            }
            finally
            {
                gate.Release();
            }
            if (pending.Count == 0) return progressed;
            var messageUid = pending[0].MessageUid;
            var chunks = pending
                .Where(item => string.Equals(item.MessageUid, messageUid, StringComparison.Ordinal))
                .ToList();
            // A reply is reviewed and released as one unit. One left incomplete by a stop
            // mid-write is completed by the next settled read, which re-reads from the cursor.
            var expected = chunks.Max(item => item.ChunkCount ?? chunks.Count);
            if (chunks.Select(item => item.ChunkIndex).Distinct().Count() < expected) return progressed;
            // A lead taken since the reply was written keeps it off Discord: no review needed.
            if (await WithholdForLeadAsync(current, chunks[0], ct))
            {
                progressed = true;
                continue;
            }
            // A reply waiting to ask the Sentinel again also holds every later reply.
            if (chunks.Any(item => item.ReviewNextAt > clock.GetUtcNow())) return progressed;
            var review = chunks.Select(item => item.OutboundReview).FirstOrDefault(item => item is not null)
                ?? await ReviewOutboundAsync(current, chunks, ct);
            if (review is null) return progressed;
            if (!await ApplyOutboundReviewAsync(current, chunks, review, ct)) return progressed;
            progressed = true;
        }
    }

    /// <summary>The recorded decision, or null when the Sentinel was unavailable and the reply
    /// stays in review to be asked again later.</summary>
    private async Task<JsonObject?> ReviewOutboundAsync(
        DiscordBinding binding, IReadOnlyList<DiscordDelivery> chunks, CancellationToken ct)
    {
        var messageUid = chunks[0].MessageUid ?? "";
        var content = string.Join("\n", chunks.Select(chunk =>
        {
            var text = chunk.Payload?["content"]?.GetValue<string>() ?? "";
            var assets = (chunk.Payload?["assets"] as JsonArray)?.OfType<JsonObject>()
                .Select(asset => JsonRead.String(asset, "description"))
                .Where(description => !string.IsNullOrWhiteSpace(description))
                .Select(description => $"[image: {description}]") ?? [];
            return string.Join("\n", new[] { text }.Concat(assets)
                .Where(part => !string.IsNullOrEmpty(part)));
        }));
        var images = chunks
            .SelectMany(chunk => (chunk.Payload?["assets"] as JsonArray)?.OfType<JsonObject>() ?? [])
            .Select(asset => new ExternalConversationOutputAsset(
                JsonRead.String(asset, "asset_id") ?? "", JsonRead.String(asset, "description") ?? ""))
            .ToArray();
        var turn = chunks[0].ReplyTurn ?? TurnKey(binding);
        var watch = Stopwatch.StartNew();
        var deterministic = DeterministicHoldSignals(chunks.Any(chunk => chunk.HiddenCharacters));
        UntrustedContentReviewResult? result = null;
        var verdict = deterministic.Count > 0
            ? DeterministicHold(deterministic)
            : EffectiveVerdict(result = await RunOutboundReviewAsync(
                binding.OwnerId, binding.AgentId,
                $"{binding.BindingId}:{binding.Generation}", await AudienceAsync(binding, ct),
                $"sentinel-outbound:{binding.BindingId}:{binding.Generation}:{messageUid}", content, images, ct),
                images.Length);
        watch.Stop();
        if (!verdict.Available)
        {
            // Fail closed: no verdict, no delivery. Ask again a bounded number of times while
            // the reply (and everything after it) waits; then withhold it.
            var attempts = chunks.Max(chunk => chunk.ReviewAttempts) + 1;
            if (sentinel is not null && attempts < MaxOutboundReviewAttempts)
            {
                var retryAt = clock.GetUtcNow() + OutboundRetryDelay(attempts);
                await deliveries.DeferReviewAsync(chunks, attempts, retryAt, ct);
                logger.LogWarning(
                    "Discord outbound review of {MessageUid} on {BindingId} is unavailable (attempt {Attempts}); retrying",
                    messageUid, binding.BindingId, attempts);
                RetryDue?.Invoke(binding, retryAt);
                return null;
            }
        }
        var hold = IsHold(verdict);
        // One rewrite per inbound turn: a held rewrite, or any later held reply before the next
        // participant message, is withheld for good and Discord sees a short notice instead.
        var outcome = !verdict.Available ? "withheld"
            : !hold ? "delivered"
            : (await deliveries.ReviewedDuringTurnAsync(binding.BindingId, turn, ct))
                .Any(item => JsonRead.String(item.OutboundReview!, "outcome") == "held")
                ? "withheld"
                : "held";
        logger.LogInformation(
            "Discord outbound review of {MessageUid} on {BindingId}: {Outcome} (available {Available}, risk {Risk}, {ElapsedMs} ms)",
            messageUid, binding.BindingId, outcome, verdict.Available, verdict.Risk, watch.ElapsedMilliseconds);
        return OutboundReviewRecord(verdict, outcome, turn, result?.JobId, result?.TraceId,
            watch.ElapsedMilliseconds, images.Length, verdict.Available ? result?.ImagesReviewed ?? 0 : 0);
    }

    /// <summary>
    /// The hold that needs no model: hidden characters the egress guard removed (a covert channel).
    /// Images are not held here; the Sentinel reviews them with the text.
    /// </summary>
    private static IReadOnlyList<string> DeterministicHoldSignals(bool hiddenCharacters)
        => hiddenCharacters ? [DiscordEgressGuard.HiddenCharactersFinding] : [];

    private static UntrustedContentVerdict DeterministicHold(IReadOnlyList<string> signals)
        => new("high", signals, "require_private_approval", true, UntrustedContentIsolation.Unknown);

    /// <summary>
    /// A verdict counts only when the Sentinel proves it applied the outbound rubric and reviewed
    /// every image that was sent; an older reviewer that ignored Direction or Images is
    /// unavailable here, so the content fails closed.
    /// </summary>
    internal static UntrustedContentVerdict EffectiveVerdict(UntrustedContentReviewResult? result, int imagesSent = 0)
        => result is { Direction: UntrustedContentDirection.Outbound } && result.ImagesReviewed == imagesSent
            ? result.Verdict
            : UntrustedContentVerdict.Unavailable(result?.Verdict.Isolation ?? UntrustedContentIsolation.Unknown);

    private static bool IsHold(UntrustedContentVerdict verdict)
        => verdict.Available && (verdict.Risk == "high" || verdict.Handling == "require_private_approval");

    internal async Task<DiscordOutgoingContext> OutgoingContextAsync(
        DiscordBinding binding, CancellationToken ct)
    {
        var audience = await AudienceAsync(binding, ct);
        return new(binding.OwnerId, binding.AgentId,
            $"{binding.BindingId}:{binding.Generation}", audience.Description, audience.IsOwner);
    }

    /// <summary>
    /// The outbound pass for content whose caller is waiting (outreach, forum posts, owner DMs,
    /// corrections, channel names and topics). Fail closed: held or unavailable throws
    /// <see cref="DiscordSentinelRefusedException"/> before anything reaches Discord, and the
    /// caller, the session that wrote the content, gets the verdict in the response.
    /// </summary>
    internal async Task<JsonObject> ReviewOutgoingOrThrowAsync(
        DiscordOutgoingContext context, string content,
        IReadOnlyList<ExternalConversationOutputAsset> images, bool hiddenCharacters,
        string key, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var deterministic = DeterministicHoldSignals(hiddenCharacters);
        UntrustedContentReviewResult? result = null;
        var verdict = deterministic.Count > 0
            ? DeterministicHold(deterministic)
            : EffectiveVerdict(result = await RunOutboundReviewAsync(
                context.OwnerUserId, context.AgentId, context.SourceRef,
                new DiscordAudience(context.Audience, context.AudienceIsOwner),
                $"sentinel-outbound:{key}", content, images, ct), images.Count);
        watch.Stop();
        var hold = IsHold(verdict);
        var review = OutboundReviewRecord(verdict,
            !verdict.Available ? "withheld" : hold ? "held" : "delivered", "-",
            result?.JobId, result?.TraceId, watch.ElapsedMilliseconds,
            images.Count, verdict.Available ? result?.ImagesReviewed ?? 0 : 0);
        logger.LogInformation(
            "Discord outbound review of {Key}: {Outcome} (available {Available}, risk {Risk}, {ElapsedMs} ms)",
            key, JsonRead.String(review, "outcome"), verdict.Available, verdict.Risk, watch.ElapsedMilliseconds);
        if (!verdict.Available || hold)
            throw new DiscordSentinelRefusedException(!verdict.Available, review);
        return review;
    }

    private async Task<UntrustedContentReviewResult?> RunOutboundReviewAsync(
        string? ownerUserId, string agentId, string sourceRef,
        DiscordAudience audience, string idempotencyKey, string content,
        IReadOnlyList<ExternalConversationOutputAsset> images, CancellationToken ct)
    {
        if (sentinel is null) return null;
        try
        {
            // No compute: the Sentinel always runs on its configured tier (fast by default) on
            // the installation's default provider.
            // The reviewer runs with no request or execution scope to inherit, so it states its
            // own provenance; RedLeaf turns that into the signed execution identity Compute needs.
            var provenance = await DiscordComputeProvenance.CreateAsync(
                botConfigurations.EntityStore, agentId, ownerUserId,
                [new ComputeContextReference("external-conversation", sourceRef),
                 new ComputeContextReference("outbound-review", idempotencyKey)],
                idempotencyKey, ct);
            return await sentinel.ReviewAsync(new UntrustedContentReviewRequest
            {
                Content = content,
                Origin = new UntrustedContentOrigin(
                    UntrustedContentSources.Discord, sourceRef, ownerUserId, LeafDiscordPlugin.PluginId),
                AgentRef = agentId,
                ComputeProvenance = provenance,
                Direction = UntrustedContentDirection.Outbound,
                Audience = audience.Description,
                // Only a verified DM with the owner; the Sentinel then treats the owner's own
                // information as theirs to read. Everything else keeps the default (false).
                AudienceIsOwner = audience.IsOwner,
                IdempotencyKey = idempotencyKey.Length <= 200 ? idempotencyKey : idempotencyKey[..200],
                JobName = "Discord outbound review",
                // The Sentinel reads the Asset bytes and shows them to a vision model; an image it
                // cannot review makes the verdict unavailable, never text-only.
                Images = images.Count == 0 ? null : images.Select(ReviewImage).ToArray(),
            }, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The Sentinel never throws for runtime failures; anything else is unavailable.
            logger.LogWarning(ex, "Discord outbound review {Key} failed", idempotencyKey);
            return null;
        }
    }

    /// <summary>
    /// An outgoing Asset as the Sentinel reviews it. The media type follows the stored filename's
    /// extension; the Sentinel checks it against the bytes (and the stored Asset, which the kernel names
    /// from the extension too) and refuses anything else as unreadable. A video it reviews is a sample
    /// of frames, so a passed video is still delivered as the original file.
    /// </summary>
    internal static UntrustedContentImage ReviewImage(ExternalConversationOutputAsset asset)
    {
        var description = string.IsNullOrWhiteSpace(asset.Description) ? null : asset.Description.Trim();
        if (description is { Length: > UntrustedContentImage.MaxDescriptionLength })
            description = description[..UntrustedContentImage.MaxDescriptionLength];
        return new UntrustedContentImage(asset.AssetId, AssetMediaType(asset.AssetId), description);
    }

    internal static string AssetMediaType(string assetId)
        => Path.GetExtension(assetId.Trim()).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".webp" => "image/webp",
            ".gif" => "image/gif",
            ".mp4" or ".m4v" => "video/mp4",
            ".mov" => "video/quicktime",
            ".webm" => "video/webm",
            ".mkv" => "video/x-matroska",
            _ => "application/octet-stream",
        };

    /// <summary>Who will read the reply, from the bridge's own binding data only.</summary>
    private async Task<DiscordAudience> AudienceAsync(DiscordBinding binding, CancellationToken ct)
    {
        if (binding.Kind == "dm")
            return await DirectMessageReaderAsync(binding.CounterpartyUserId, binding.OwnerId, ct);
        return new(binding.Kind is "thread" or "forum_post"
            ? "a thread in a Discord server, readable by every member who can see it"
            : "a channel in a Discord server, readable by every member who can see it", false);
    }

    internal async Task<string> DirectMessageAudienceAsync(
        string? recipientUserId, string ownerUserId, CancellationToken ct)
        => (await DirectMessageReaderAsync(recipientUserId, ownerUserId, ct)).Description;

    /// <summary>The one place that decides a reader is the owner: the DM counterpart resolves to the
    /// Leaf user the conversation belongs to. The Sentinel is told the same in prose and, only here,
    /// in the typed flag.</summary>
    internal async Task<DiscordAudience> DirectMessageReaderAsync(
        string? recipientUserId, string ownerUserId, CancellationToken ct)
    {
        var counterpart = recipientUserId is null
            ? null
            : await userIdentities.ResolveAsync(recipientUserId, ownerUserId, ct);
        return counterpart?.IsConversationOwner == true
            ? new("a Discord direct message with the verified owner (Discord is still an external service)", true)
            : new("a Discord direct message with a participant who is not the owner", false);
    }

    /// <summary>
    /// The owner releases one held reply of the binding: its chunks are queued exactly as drafted,
    /// with no second review, and who released it and when is recorded on the delivery rows (the
    /// verdict is kept). Both a reply the Sentinel held and one withheld because the Sentinel was
    /// unavailable sit in the held state and are releasable; the owner decides what leaves.
    /// Idempotent. Refused while a private discussion leads the conversation, because the bridge
    /// would not post it then. The caller has authorized the owner; nothing an Agent can do
    /// reaches this.
    /// </summary>
    public async Task<DiscordReleaseResult> ReleaseHeldReplyAsync(
        DiscordBinding binding, string messageUid, string releasedBy, CancellationToken ct = default)
    {
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = await bindings.GetAsync(binding.EntityId, ct);
            // After /clear the old generation's rows stay inert; nothing of theirs is released.
            if (current is null || current.Generation != binding.Generation)
                return new DiscordReleaseResult(DiscordReleaseOutcome.NotFound);
            var status = await deliveries.FindOutboundStatusAsync(current, messageUid, ct);
            if (status is { ReleasedAt: null } && await ActiveLeadAsync(current, ct) is not null)
                return new DiscordReleaseResult(DiscordReleaseOutcome.LeadActive);
            var result = await deliveries.ReleaseHeldAsync(
                current, messageUid, releasedBy, clock.GetUtcNow(), ct);
            if (result.Outcome == DiscordReleaseOutcome.Released)
                logger.LogInformation(
                    "Discord reply {MessageUid} on {BindingId} was released by the owner ({Chunks} chunk(s))",
                    messageUid, current.BindingId, result.Chunks);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<bool> ApplyOutboundReviewAsync(
        DiscordBinding binding, IReadOnlyList<DiscordDelivery> chunks, JsonObject review,
        CancellationToken ct)
    {
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var current = await bindings.GetAsync(binding.EntityId, ct);
            // After /clear the old generation's rows stay inert; the drain never sends them.
            if (current is null || current.Generation != binding.Generation) return false;
            if (chunks.All(chunk => chunk.OutboundReview is null))
                chunks = await deliveries.RecordOutboundReviewAsync(
                    chunks, review, JsonRead.String(review, "turn") ?? TurnKey(current), ct);
            var messageUid = chunks[0].MessageUid ?? "";
            switch (JsonRead.String(review, "outcome"))
            {
                case "held":
                    await SendOutboundNoticeAsync(current, messageUid, review, ct);
                    break;
                case "withheld":
                    var available = review["available"] is JsonValue value
                                    && value.TryGetValue<bool>(out var isAvailable) && isAvailable;
                    await EnqueueNoticeAsync(current, $"sentinel-withheld:{messageUid}",
                        available ? WithheldReplyNotice : OutboundUnavailableNotice, ct);
                    break;
            }
            await deliveries.ResolveReviewAsync(
                chunks, JsonRead.String(review, "outcome") == "delivered", ct);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Tells the session its reply was held and asks for one rewrite, as a bridge turn. The
    /// request ID is stable per held reply, so a replay after a restart is one turn, not two.
    /// </summary>
    private async Task SendOutboundNoticeAsync(
        DiscordBinding binding, string messageUid, JsonObject review, CancellationToken ct)
    {
        var (provider, handle, attached) = await EnsureConversationAsync(binding, ct);
        var signals = (review["signals"] as JsonArray)?
            .Select(signal => signal?.GetValue<string>()).OfType<string>().ToArray() ?? [];
        await provider.SendAsync(handle, new ExternalConversationInput(
            $"sentinel-outbound-{DiscordBindingStore.Hash(messageUid)}",
            new ExternalRequestor("leaf-discord", "Discord bridge"),
            "Sentinel held the previous reply before it reached Discord"
            + (signals.Length == 0 ? "" : $" ({string.Join(", ", signals)})")
            + ". A rewrite was requested.",
            [],
            new JsonObject
            {
                ["transport"] = "discord",
                ["binding_id"] = attached.BindingId,
                ["generation"] = attached.Generation,
                ["owner_user_id"] = attached.OwnerId,
                ["agent_id"] = attached.AgentId,
                ["untrusted"] = false,
                ["outbound_sentinel_notice"] = SessionReview(review, messageUid),
            }), ct);
    }

    /// <summary>Outbound reviews recorded during the previous inbound turn, for the next one.</summary>
    private async Task<JsonArray?> OutboundReviewsForSessionAsync(
        DiscordBinding binding, CancellationToken ct)
    {
        var reviewed = await deliveries.ReviewedDuringTurnAsync(
            binding.BindingId, TurnKey(binding), ct);
        return reviewed.Count == 0
            ? null
            : new JsonArray(reviewed.Select(item =>
                (JsonNode?)SessionReview(item.OutboundReview!, item.MessageUid ?? "")).ToArray());
    }

    /// <summary>
    /// The current inbound turn: the binding generation and the newest admitted Discord message.
    /// Bridge notices never advance it, so a rewrite belongs to the turn it rewrites.
    /// </summary>
    internal static string TurnKey(DiscordBinding binding)
        => $"{binding.Generation}:{(binding.LastDeliveredGeneration == binding.Generation
            ? binding.LastDeliveredSnowflake ?? "-"
            : "-")}";

    internal static JsonObject OutboundReviewRecord(
        UntrustedContentVerdict verdict, string outcome, string turn, string? jobId, string? traceId,
        long elapsedMs, int images = 0, int imagesReviewed = 0)
        => new()
        {
            ["direction"] = "outbound",
            ["outcome"] = outcome,
            ["risk"] = verdict.Risk,
            ["signals"] = new JsonArray(verdict.Signals.Select(signal => (JsonNode?)signal).ToArray()),
            ["handling"] = verdict.Handling,
            ["available"] = verdict.Available,
            ["isolation"] = verdict.Isolation,
            ["turn"] = turn,
            ["job_id"] = jobId,
            ["trace_id"] = traceId,
            ["elapsed_ms"] = elapsedMs,
            ["images"] = images,
            ["images_reviewed"] = imagesReviewed,
            ["reviewed_at"] = DateTimeOffset.UtcNow.ToString("O"),
        };

    private static JsonObject SessionReview(JsonObject review, string messageUid)
        => new()
        {
            ["message_uid"] = messageUid,
            ["outcome"] = JsonRead.String(review, "outcome"),
            ["risk"] = JsonRead.String(review, "risk"),
            ["signals"] = review["signals"]?.DeepClone() ?? new JsonArray(),
            ["handling"] = JsonRead.String(review, "handling"),
            ["available"] = review["available"]?.DeepClone(),
        };

    public async Task EnqueueNoticeAsync(
        DiscordBinding binding, string requestId, string content, CancellationToken ct = default)
    {
        var inspected = egress.Inspect(content);
        if (!inspected.Allowed) return;
        var message = new ExternalConversationMessage(
            new ExternalConversationCursor("leaf-discord-system", 0),
            NoticeMessageUid(binding, requestId),
            "assistant", "text", inspected.Content, DateTimeOffset.UtcNow);
        var chunks = DiscordMessageChunker.Split(inspected.Content);
        for (var i = 0; i < chunks.Count; i++)
            await deliveries.EnqueueOutboundAsync(binding, message, i, chunks[i], [],
                new JsonObject { ["review_exempt"] = DiscordDeliveryStore.BridgeNoticeExemption }, ct);
    }

    internal static string NoticeMessageUid(DiscordBinding binding, string requestId)
        => $"leaf-discord-notice-{DiscordBindingStore.Hash(
            $"{binding.BindingId}:{binding.Generation}:{requestId}")}";

    private async Task<(IExternalAgentConversationProvider Provider,
        ExternalConversationHandle Handle, DiscordBinding Binding)> EnsureConversationAsync(
        DiscordBinding binding, CancellationToken ct, string? cause = null)
    {
        var provider = ResolveProvider(binding.AgentId);
        if (binding.SessionId is not null && binding.ConversationHandleId is not null)
        {
            // An existing binding's session was created before the option existed, or by an earlier run:
            // it is marked here, so its next resume (the send that follows) launches without progress lines.
            var existing = ToHandle(binding, provider.ProviderId);
            await MarkDeliveredAsOneMessageAsync(binding, existing, ct);
            return (provider, existing, binding);
        }

        var handle = await provider.OpenAsync(await OpenRequestAsync(binding, binding.Generation,
            $"discord-open:{binding.BindingId}:{binding.Generation}", cause), ct);
        await MarkDeliveredAsOneMessageAsync(binding, handle, ct);
        var attached = await bindings.AttachConversationAsync(binding, handle, ct);
        return (provider, handle, attached);
    }

    /// <summary>
    /// Tells RedCompute that this session's output reaches Discord as one message, so the model is not
    /// asked for progress lines (Claude Code's silent-turn reminder: its status sentence would become the
    /// first line of the public reply). Persisted by RedCompute with the session and applied on every
    /// launch, so a session that is running keeps its current process until it next resumes. A provider
    /// without the setting (Codex, OpenCode: no such reminder) answers 422 not_supported, which is final.
    /// Never blocks a message: any other failure is logged and retried on the next one.
    /// </summary>
    private async Task MarkDeliveredAsOneMessageAsync(
        DiscordBinding binding, ExternalConversationHandle handle, CancellationToken ct)
    {
        if (deliveredAsOneMessage.ContainsKey(handle.SessionId)) return;
        try
        {
            // This often runs with no request or execution scope to inherit, so it states its own
            // provenance; RedLeaf turns that into the signed execution identity a Compute write needs.
            var provenance = await DiscordComputeProvenance.CreateAsync(
                botConfigurations.EntityStore, binding.AgentId, binding.OwnerId,
                [new ComputeContextReference("external-conversation", binding.BindingId),
                 new ComputeContextReference("session", handle.SessionId)],
                $"discord-delivery:{handle.SessionId}", ct);
            using var request = new HttpRequestMessage(
                HttpMethod.Put, $"/ai-session/sessions/{Uri.EscapeDataString(handle.SessionId)}/delivery")
            {
                Content = JsonContent.Create(new { deliveredAsOneMessage = true }),
            };
            using var response = await compute.SendAsync(request, provenance, ct);
            if (response.IsSuccessStatusCode || await IsNotSupportedAsync(response, ct))
                deliveredAsOneMessage[handle.SessionId] = 0;
            else
                logger.LogWarning(
                    "RedCompute did not accept the delivered-as-one-message option for session {SessionId} ({Status})",
                    handle.SessionId, (int)response.StatusCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Could not set the delivered-as-one-message option for session {SessionId}", handle.SessionId);
        }
    }

    /// <summary>RedCompute's answer for a provider that has no such setting: nothing to retry.</summary>
    private static async Task<bool> IsNotSupportedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if ((int)response.StatusCode != 422) return false;
        try
        {
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return body.RootElement.TryGetProperty("error", out var error)
                && string.Equals(error.GetString(), "not_supported", StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Who caused a session that a Discord message opens: the owner only when the author is linked
    /// to them, and otherwise someone else, including anyone unlinked and a Commons envoy.
    /// </summary>
    internal static string MessageCause(DiscordVerifiedLeafUser? author)
        => author?.IsConversationOwner == true ? ComputeCauses.Beneficiary : ComputeCauses.OtherPerson;

    // With no message behind the session the cause stays null: the bridge cannot say who decided
    // it. The kernel records an Agent's signed execution as the Agent and otherwise nothing.
    private async Task<ExternalConversationOpenRequest> OpenRequestAsync(
        DiscordBinding binding, long generation, string idempotencyKey, string? cause = null)
    {
        var session = await ResolveComputeAsync(binding.SessionQualityMode);
        return new(
            binding.BindingId,
            generation,
            binding.AgentId,
            binding.OwnerId,
            binding.AudienceProfile,
            new ExternalConversationScope(
                "discord", binding.ApplicationId, binding.ConversationId, binding.Kind,
                binding.GuildId, binding.ParentConversationId),
            idempotencyKey,
            // The Sentinel chooses its own compute (its configured tier on the default provider).
            session)
        {
            Cause = cause,
        };
    }

    private async Task<ExternalConversationComputeSelection> ResolveComputeAsync(string modeId)
    {
        var mode = await runtimeOptions.ResolveQualityModeAsync(modeId)
            ?? throw new InvalidOperationException($"Discord quality mode '{modeId}' was not found");
        return new ExternalConversationComputeSelection(
            mode.Id, mode.Provider, mode.QualityTier, mode.Model, mode.Effort);
    }

    private static ExternalConversationHandle ToHandle(DiscordBinding binding, string providerId)
        => new(providerId, binding.BindingId, binding.Generation,
            binding.ConversationHandleId!, binding.SessionId!);

    private IExternalAgentConversationProvider ResolveProvider(string agentId)
        => providers.FirstOrDefault(provider => provider.CanHandle(agentId))
           ?? throw new InvalidOperationException($"No external conversation provider handles Agent '{agentId}'");

    private static JsonObject? VerifiedUserJson(DiscordVerifiedLeafUser? user)
        => user is null ? null : new JsonObject
        {
            ["user_id"] = user.UserId,
            ["display_name"] = user.DisplayName,
            ["is_conversation_owner"] = user.IsConversationOwner,
        };

    private async Task OnSettledAsync(ExternalConversationSettled notification, CancellationToken ct)
    {
        try
        {
            var binding = await bindings.FindByBindingIdAsync(notification.BindingId, ct);
            if (binding is null || binding.Generation != notification.Generation
                || binding.SessionId != notification.SessionId)
                return;
            await ReconcileAsync(binding, ct);
            Reconciled?.Invoke(binding);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Discord settled-turn reconciliation failed for {BindingId}",
                notification.BindingId);
        }
    }

    internal static async Task EnsureInjectionAcceptedAsync(
        HttpResponseMessage response,
        string expectedMessageUid,
        CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"RedCompute refused Discord outreach transcript injection ({(int)response.StatusCode})");

        JsonDocument result;
        try
        {
            result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                "RedCompute returned an invalid Discord outreach injection receipt", ex);
        }

        using (result)
        {
            var root = result.RootElement;
            var injected = root.TryGetProperty("injected", out var accepted)
                && accepted.ValueKind is JsonValueKind.True;
            var messageUid = root.TryGetProperty("messageUid", out var uid)
                && uid.ValueKind is JsonValueKind.String
                    ? uid.GetString()
                    : null;
            if (!injected || !string.Equals(
                    messageUid, expectedMessageUid, StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "RedCompute did not confirm the canonical Discord outreach transcript injection");
        }
    }

    public void Dispose()
    {
        foreach (var subscription in subscriptions) subscription.Dispose();
        subscriptions.Clear();
        foreach (var gate in gates.Values) gate.Dispose();
        gates.Clear();
    }
}

public sealed class DiscordBindingSessionChangedException(string message)
    : InvalidOperationException(message);
