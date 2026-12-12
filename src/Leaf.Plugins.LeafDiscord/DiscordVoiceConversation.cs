using System.Text.Json.Nodes;
using Leaf.Sdk.Services;

namespace Leaf.Plugins.LeafDiscord;

public sealed partial class DiscordConversationCoordinator
{
    internal async Task<(IExternalAgentConversationProvider Provider, ExternalConversationHandle Handle)>
        OpenVoiceAsync(LeafDiscordConfig config, DiscordVoiceDestination room, string callId, string owner, CancellationToken ct)
    {
        var provider = ResolveProvider(config.AgentId);
        var request = new ExternalConversationOpenRequest("voice-" + callId, 1, config.AgentId, owner,
            config.AudienceProfile, new("discord", config.ApplicationId, room.ChannelId, "voice-channel", room.GuildId),
            "discord-voice-" + callId, await ResolveComputeAsync(config.SessionQualityMode));
        return (provider, await provider.OpenAsync(request, ct));
    }

    internal async Task<string?> ReviewVoiceAsync(DiscordOutgoingContext context, string text, string key, CancellationToken ct)
    {
        var inspected = egress.Inspect(text);
        if (!inspected.Allowed || inspected.Findings.Count != 0 || inspected.Content.Length > 1000) return null;
        await ReviewOutgoingOrThrowAsync(context, inspected.Content, [], false, key, ct);
        return inspected.Content;
    }
}

// The room has a separate external session. No private discussion history, text-channel
// outbox, local owner turn, intermediate commentary or unreviewed speech is involved.
internal sealed class DiscordVoiceConversation(DiscordConversationCoordinator coordinator,
    LeafDiscordConfig config, DiscordVoiceDestination room, string callId, string owner)
{
    private IExternalAgentConversationProvider? provider;
    private ExternalConversationHandle? handle;
    private ExternalConversationCursor? cursor;
    internal string? SessionId => handle?.SessionId;

    internal async Task<string?> AnswerAsync(DiscordVoiceUtterance turn, ulong account, string text, CancellationToken ct)
    {
        if (provider == null || handle == null)
            (provider, handle) = await coordinator.OpenVoiceAsync(config, room, callId, owner, ct);
        var request = new ExternalConversationInput(turn.Id,
            new(account.ToString(), turn.Speaker.Name, turn.Speaker.Username), text, [],
            new JsonObject
            {
                ["transport"] = "discord", ["binding_id"] = handle.BindingId, ["agent_id"] = config.AgentId,
                ["owner_user_id"] = owner, ["guild_id"] = room.GuildId, ["channel_id"] = room.ChannelId,
                ["kind"] = "voice-channel", ["application_id"] = config.ApplicationId,
            });
        var admission = await provider.SendAsync(handle, request, ct);
        if (string.IsNullOrEmpty(admission.MessageUid)
            || admission.Disposition == ExternalConversationDispositions.RefusedSentinelUnavailable) return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        bool admitted = false;
        string? reply = null;
        while (true)
        {
            var page = await provider.ReadSettledAsync(handle, cursor, 100, deadline.Token);
            if (cursor != null && page.NextCursor != null && cursor.Epoch != page.NextCursor.Epoch)
                throw new InvalidOperationException("Voice conversation changed.");
            foreach (var message in page.Messages.OrderBy(m => m.Cursor.Sequence))
            {
                if (message.Role == "user")
                {
                    if (admitted && message.MessageUid != admission.MessageUid) return null;
                    admitted = message.MessageUid == admission.MessageUid;
                }
                if (admitted && message.Role == "assistant" && message.Kind == "text")
                    reply = message.DeliveryContent ?? message.Content;
            }
            if (page.HasMore && (page.NextCursor == null || page.NextCursor == cursor))
                throw new InvalidOperationException("Voice conversation did not advance.");
            cursor = page.NextCursor ?? cursor;
            if (page.HasMore) continue;
            if (admitted && page.IsQuiescent) break;
            await Task.Delay(650, deadline.Token);
        }
        if (string.IsNullOrWhiteSpace(reply) || DiscordControlMessages.IsNoReply(reply)) return null;
        var context = new DiscordOutgoingContext(owner, config.AgentId, "discord-voice-" + callId,
            "Everyone in the Discord server voice channel, including people who join later");
        return await coordinator.ReviewVoiceAsync(context, reply, turn.Id, ct);
    }
}
