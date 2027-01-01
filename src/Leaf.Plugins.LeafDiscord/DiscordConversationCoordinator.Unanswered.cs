using System.Text.Json;
using System.Text.Json.Nodes;
using Leaf.Sdk.Services;
using Microsoft.Extensions.Logging;

namespace Leaf.Plugins.LeafDiscord;

/// <summary>
/// Sees to it that a message which ended without an answer, because its turn failed, does not end in
/// silence: the person gets one fixed line and the owner is told who is waiting and why.
/// </summary>
public sealed partial class DiscordConversationCoordinator
{
    private const int AftermathMessages = 200;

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
                Failure = binding.Unanswered?.Failure?.With(person),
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
                Failure = (opened with { TurnId = turn.TurnId, Kind = kind, Error = turn.Error }).With(waiting.Person),
            };
            binding = await bindings.SetUnansweredAsync(binding, waiting, ct);
            logger.LogWarning(
                "Discord message {MessageId} on {BindingId} got no answer: turn {TurnId} failed ({Kind}): {Error}",
                waiting.MessageId, binding.BindingId, turn.TurnId, kind, turn.Error);
        }
        await TellAsync(binding, waiting, texts, ct);
        return true;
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
                    error, now, [])).With(person),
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
            .Select(DiscordTranscriptProjection.PersonText).ToArray());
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
