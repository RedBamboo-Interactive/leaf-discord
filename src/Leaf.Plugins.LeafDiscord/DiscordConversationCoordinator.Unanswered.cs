using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Leaf.Sdk.Services;
using Microsoft.Extensions.Logging;

namespace Leaf.Plugins.LeafDiscord;

/// <summary>
/// Sees to it that a message which ended without an answer, because its turn failed, does not end in
/// silence: the person gets one fixed line, the owner is told who is waiting and why, and the answer
/// still comes once the cause is gone.
/// </summary>
public sealed partial class DiscordConversationCoordinator
{
    private const int AftermathMessages = 200;
    internal const string RetryDisplayContent = "The previous turn failed before it answered. The answer was asked for again.";

    /// <summary>
    /// Whether a message is still where the conversation stands on Discord: it exists and nobody else
    /// has written since. Null when Discord could not say. Each connected bot supplies its own.
    /// </summary>
    internal ConcurrentDictionary<string, Func<DiscordBinding, string, CancellationToken, Task<bool?>>> StillAwaited { get; }
        = new(StringComparer.Ordinal);

    /// <summary>Starts following a message just admitted to the session. Called under the binding's gate.</summary>
    private async Task<DiscordBinding> FollowAnswerAsync(
        DiscordBinding binding, string discordMessageId, string messageUid, string person,
        DateTimeOffset askedAt, JsonObject? addressing, JsonObject? relayContext, CancellationToken ct)
    {
        // While a private discussion leads, the session's answer is not the one that counts.
        if (!DiscordUnanswered.Expected(binding.Kind, addressing, relayContext)
            || await ActiveLeadAsync(binding, ct) is not null)
            return binding;
        return await bindings.SetUnansweredAsync(binding,
            new DiscordUnanswered(discordMessageId, messageUid, person, askedAt)
            {
                Failure = binding.Unanswered?.Failure?.MetBy(person),
            }, ct);
    }

    /// <summary>
    /// Decides what became of the followed message once the session is quiet. Returns false while
    /// RedCompute has not recorded the end of its turn, so the caller asks again. Called under the
    /// binding's gate.
    /// </summary>
    private async Task<bool> SettleUnansweredAsync(DiscordBinding binding, CancellationToken ct)
    {
        binding = await bindings.GetAsync(binding.EntityId, ct) ?? binding;
        if (binding.Unanswered is not { } waiting) return true;
        // A private discussion that took the lead answers instead, and an old message has had its time.
        if (clock.GetUtcNow() - waiting.AskedAt > DiscordUnanswered.Window
            || await ActiveLeadAsync(binding, ct) is not null)
            return await StopFollowingAsync(binding, ct);

        // Told, and the next attempt is not due yet: nothing to ask RedCompute meanwhile.
        if (waiting.Failure is { Told: true, RetryAt: { } notBefore } && notBefore > clock.GetUtcNow())
            return true;

        var turn = await ReadLastTurnAsync(binding, ct);
        if (turn?.EndedAt is not { } endedAt || endedAt < waiting.AskedAt) return false;
        // Completed (a deliberate no-reply included) or stopped by someone: nothing failed.
        if (DiscordTurnFailures.Kind(turn) is not { } kind) return await StopFollowingAsync(binding, ct);
        var (answered, texts) = await ReadAftermathAsync(binding, waiting, ct);
        if (answered) return await StopFollowingAsync(binding, ct);

        if (waiting.Failure?.TurnId != turn.TurnId)
        {
            var opened = waiting.Failure ?? new DiscordAnswerFailure(turn.TurnId, kind, turn.Error, endedAt, []);
            waiting = waiting with
            {
                Failure = (opened with { TurnId = turn.TurnId, Kind = kind, Error = turn.Error })
                    .With(waiting.Person).Scheduled(clock.GetUtcNow()),
            };
            binding = await bindings.SetUnansweredAsync(binding, waiting, ct);
            logger.LogWarning(
                "Discord message {MessageId} on {BindingId} got no answer: turn {TurnId} failed ({Kind}): {Error}",
                waiting.MessageId, binding.BindingId, turn.TurnId, kind, turn.Error);
            if (waiting.Failure!.RetryAt is { } due) RetryDue?.Invoke(binding, due);
        }
        // The attempt already admitted has not ended.
        else if (waiting.Failure!.RetrySent) return false;

        if (waiting.Failure.RetryAt <= clock.GetUtcNow())
        {
            try
            {
                return await AskAgainAsync(binding, waiting, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // The session cannot even be asked: whoever waits hears it now, and the same attempt,
                // under the same request ID, comes back later.
                logger.LogWarning("Could not ask again for Discord message {MessageId} on {BindingId}: {Reason}",
                    waiting.MessageId, binding.BindingId, ex.Message);
                var later = clock.GetUtcNow() + DiscordAnswerFailure.HandoverRetry;
                waiting = waiting with { Failure = waiting.Failure with { RetryAt = later } };
                binding = await bindings.SetUnansweredAsync(
                    await bindings.GetAsync(binding.EntityId, ct) ?? binding, waiting, ct);
                await TellAsync(binding, waiting, texts, ct);
                RetryDue?.Invoke(binding, later);
                return true;
            }
        }
        if (waiting.Failure is not { HealsQuickly: true, Retries: 0, RetryAt: not null })
            await TellAsync(binding, waiting, texts, ct);
        return true;
    }

    /// <summary>
    /// Asks the session for the answer it owes, as a bridge turn about the message it already has.
    /// Called under the binding's gate with the session quiet and that message's failed turn still its
    /// last, so nothing else is answering. The request ID is stable per attempt: a stop after the
    /// admission asks for the same turn, never for a second answer. When Discord cannot say whether the
    /// message still stands, nothing is sent.
    /// </summary>
    private async Task<bool> AskAgainAsync(DiscordBinding binding, DiscordUnanswered waiting, CancellationToken ct)
    {
        var failure = waiting.Failure!;
        var awaited = StillAwaited.TryGetValue(binding.ApplicationId, out var check)
            ? await check(binding, waiting.MessageId, ct) : null;
        if (awaited is null) return false;
        if (awaited is false)
        {
            // The outage stays open for whoever writes next; this message no longer needs an answer.
            await bindings.SetUnansweredAsync(binding,
                waiting with { Failure = failure with { RetryAt = null, Told = true } }, ct);
            return true;
        }

        var (provider, handle, attached) = await EnsureConversationAsync(binding, ct);
        var attempt = failure.Retries + 1;
        await provider.SendAsync(handle, new ExternalConversationInput(
            $"unanswered-{waiting.MessageId}-{attempt}",
            new ExternalRequestor("leaf-discord", "Discord bridge"),
            RetryDisplayContent,
            [],
            new JsonObject
            {
                ["transport"] = "discord",
                ["binding_id"] = attached.BindingId,
                ["generation"] = attached.Generation,
                ["owner_user_id"] = attached.OwnerId,
                ["agent_id"] = attached.AgentId,
                ["untrusted"] = false,
                ["unanswered_message_notice"] = new JsonObject { ["message_id"] = waiting.MessageId },
            }), ct);
        var current = await bindings.GetAsync(attached.EntityId, ct) ?? attached;
        await bindings.SetUnansweredAsync(current,
            waiting with { Failure = failure with { Retries = attempt, RetryAt = null, RetrySent = true } }, ct);
        logger.LogInformation("Asked again for the answer to Discord message {MessageId} on {BindingId} (attempt {Attempt})",
            waiting.MessageId, binding.BindingId, attempt);
        return false;
    }

    /// <summary>
    /// A message that could not even be handed to the session. Its delivery stays durable and is
    /// retried; the person and the owner hear about it once, like any other outage.
    /// </summary>
    public async Task ReportFailedAdmissionAsync(
        DiscordBinding binding, string discordMessageId, string person, string content, string error,
        CancellationToken ct = default)
    {
        var gate = gates.GetOrAdd(binding.BindingId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (await bindings.GetAsync(binding.EntityId, ct) is not { Enabled: true } current) return;
            var now = clock.GetUtcNow();
            var waiting = new DiscordUnanswered(discordMessageId, "", person, now)
            {
                Failure = (current.Unanswered?.Failure ?? new DiscordAnswerFailure(
                    DiscordAnswerFailure.AdmissionTurn, DiscordAnswerFailure.AdmissionKind,
                    error, now, [])).MetBy(person),
            };
            current = await bindings.SetUnansweredAsync(current, waiting, ct);
            await TellAsync(current, waiting, [content], ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// Once per outage. The mark is written last and both notices are keyed by the outage, so a stop
    /// in between says them again without doubling either.
    /// </summary>
    private async Task TellAsync(
        DiscordBinding binding, DiscordUnanswered waiting, IReadOnlyList<string> newestFirst,
        CancellationToken ct)
    {
        if (waiting.Failure is not { Told: false } failure) return;
        await EnqueueNoticeAsync(binding, $"unanswered:{failure.Since.ToUnixTimeMilliseconds()}",
            DiscordUnansweredNotices.Text(newestFirst), ct);
        if (unansweredNotifier is not null)
            await unansweredNotifier.TellOwnerAsync(binding, ct);
        await bindings.SetUnansweredAsync(binding,
            waiting with { Failure = failure with { Told = true } }, ct);
    }

    private async Task<bool> StopFollowingAsync(DiscordBinding binding, CancellationToken ct)
    {
        await bindings.SetUnansweredAsync(binding, null, ct);
        return true;
    }

    /// <summary>
    /// Whether the session wrote anything after the message (a reply, one held for review, a
    /// deliberate no-reply, or a message sent for the owner), and what people wrote, newest first.
    /// </summary>
    private async Task<(bool Answered, IReadOnlyList<string> Texts)> ReadAftermathAsync(
        DiscordBinding binding, DiscordUnanswered waiting, CancellationToken ct)
    {
        var provider = ResolveProvider(binding.AgentId);
        // Without a cursor the provider returns the newest records.
        var page = await provider.ReadSettledAsync(
            ToHandle(binding, provider.ProviderId), null, AftermathMessages, ct);
        var messages = page.Messages.OrderBy(message => message.Cursor.Sequence).ToArray();
        var asked = Array.FindLastIndex(messages, message => message.Role == "user"
            && (message.MessageUid == waiting.MessageUid
                || DiscordTranscriptProjection.DiscordMessageIds(message).Contains(waiting.MessageId)));
        var answered = messages.Where((message, index) => asked >= 0
                ? index > asked
                : message.Timestamp >= waiting.AskedAt)
            .Any(message => message.Role == "assistant" && message.Kind == "text");
        return (answered, messages.Reverse()
            .Where(message => message.Role == "user" && message.Kind == "text")
            .Select(DiscordTranscriptProjection.PersonText)
            .Where(text => text != RetryDisplayContent).ToArray());
    }

    /// <summary>Null when RedCompute could not say; the caller then asks again later.</summary>
    private async Task<DiscordSessionTurn?> ReadLastTurnAsync(DiscordBinding binding, CancellationToken ct)
    {
        try
        {
            var provenance = await DiscordComputeProvenance.CreateAsync(
                botConfigurations.EntityStore, binding.AgentId, binding.OwnerId,
                [new ComputeContextReference("external-conversation", binding.BindingId),
                 new ComputeContextReference("session", binding.SessionId!)],
                $"discord-unanswered:{binding.SessionId}", ct);
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"/ai-session/sessions/{Uri.EscapeDataString(binding.SessionId!)}?tail=0");
            using var response = await compute.SendAsync(request, provenance, ct);
            if (response.IsSuccessStatusCode)
                return DiscordTurnFailures.Read(JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)));
            logger.LogWarning("RedCompute did not report the last turn of Discord session {SessionId} ({Status})",
                binding.SessionId, (int)response.StatusCode);
            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or InvalidOperationException)
        {
            logger.LogWarning("Could not read the last turn of Discord session {SessionId}: {Reason}",
                binding.SessionId, ex.Message);
            return null;
        }
    }
}
