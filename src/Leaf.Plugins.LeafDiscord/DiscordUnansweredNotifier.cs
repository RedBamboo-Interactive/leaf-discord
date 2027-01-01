using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.Extensions.Logging;

namespace Leaf.Plugins.LeafDiscord;

/// <summary>
/// Tells the owner, in their Nova LIVE, that people on Discord are waiting for an answer and why.
/// One line when the first conversation meets an outage and another when it reaches
/// <see cref="Steps"/>, never one per conversation or message.
/// </summary>
/// <remarks>
/// The plugin bus is mirrored and broadcast to every frontend, so the event carries the binding's ID
/// only. The line is built from the stored bindings when Nova asks for it.
/// </remarks>
public sealed class DiscordUnansweredNotifier(
    IPluginEvents events,
    DiscordBindingStore bindings,
    DiscordAgentResolver agents,
    ILogger<DiscordUnansweredNotifier> logger)
{
    public const string EventType = LeafDiscordPlugin.PluginId + ".unanswered";
    public const string LiveExtensionId = "nova-discord-unanswered-live";
    private const string NovaAgent = "nova";
    private const int MaxNames = 5;

    /// <summary>How many conversations must share a cause for the owner to hear about it (again).</summary>
    internal static readonly int[] Steps = [1, 3, 10];

    /// <summary>Never throws: the person's own notice must not depend on it.</summary>
    public async Task TellOwnerAsync(DiscordBinding binding, CancellationToken ct = default)
    {
        try
        {
            await events.PublishAsync(EventType,
                new JsonObject { ["binding_entity_id"] = binding.EntityId.ToString() }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The owner was not told about unanswered Discord binding {BindingId}",
                binding.BindingId);
        }
    }

    internal async Task<PluginLiveEventProjection?> ProjectAsync(PluginEvent evt, CancellationToken ct)
    {
        if (evt.SourcePlugin != LeafDiscordPlugin.PluginId
            || !Guid.TryParse(JsonRead.String(evt.Payload, "binding_entity_id"), out var entityId)
            || await bindings.GetAsync(entityId, ct) is not { Unanswered.Failure: { } failure } binding)
            return null;
        var open = (await OpenAsync(binding.OwnerId, ct))
            .Where(item => item.Unanswered!.Failure!.Cause == failure.Cause).ToArray();
        if (open.Length == 0) return null;
        var step = Steps.Last(count => count <= open.Length);
        var since = open[0].Unanswered!.Failure!.Since;
        return new PluginLiveEventProjection(
            "discord-unanswered",
            Line(open),
            new JsonObject { ["conversations"] = open.Length, ["kind"] = failure.Kind },
            $"discord-unanswered:{DiscordBindingStore.Hash(failure.Cause)}:{since.ToUnixTimeSeconds()}:{step}")
        {
            Recipient = await RecipientAsync(binding, ct),
        };
    }

    /// <summary>The owner's conversations with an open outage, the longest first.</summary>
    internal async Task<IReadOnlyList<DiscordBinding>> OpenAsync(string ownerId, CancellationToken ct)
        => (await bindings.ListAsync(ct))
            .Where(item => item.Enabled && item.Unanswered?.Failure is not null
                && string.Equals(item.OwnerId, ownerId, StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.Unanswered!.Failure!.Since)
            .ThenBy(item => item.BindingId, StringComparer.Ordinal)
            .ToArray();

    /// <summary>Who is waiting, where, since when and why, for conversations that share a cause.</summary>
    internal static string Line(IReadOnlyList<DiscordBinding> open)
    {
        var failure = open[0].Unanswered!.Failure!;
        var since = failure.Since.ToLocalTime().ToString("HH:mm");
        var who = string.Join(", ", open.Take(MaxNames).Select(Waiting))
            + (open.Count > MaxNames ? $" and {open.Count - MaxNames} more" : "");
        var subject = open.Count == 1
            ? $"no answer for {who} since {since}"
            : $"{open.Count} conversations without an answer since {since}: {who}";
        var reason = failure.Reason.TrimEnd('.');
        return $"Discord: {subject}. Reason: {reason}. They were told the problem is on our side.";
    }

    private static string Waiting(DiscordBinding binding)
    {
        var people = string.Join(" and ", binding.Unanswered!.Failure!.Waiting.Take(3).Select(Clean));
        var place = binding.Kind == "dm" ? "direct message" : $"#{Clean(binding.ConversationName)}";
        return $"{(people.Length == 0 ? "someone" : people)} ({place})";
    }

    private static string Clean(string name)
    {
        var clean = new string(name.Where(c => !char.IsControl(c) && c is not ('<' or '>' or '`')).ToArray()).Trim();
        return clean.Length <= 60 ? clean : clean[..60];
    }

    /// <summary>
    /// The binding owner's LIVE with Nova, whichever Agent the bot speaks for: that is where the
    /// owner reads. Without an authenticated owner or a Nova, Nova's own LIVE takes the line.
    /// </summary>
    private async Task<PluginLiveEventRecipient?> RecipientAsync(DiscordBinding binding, CancellationToken ct)
        => Guid.TryParse(binding.OwnerId, out _) && await agents.ResolveAsync(NovaAgent, ct) is { } nova
            ? new PluginLiveEventRecipient(binding.OwnerId, nova.Id.ToString())
            {
                // Laurent asked for this line, with the names, on 2027-01-01.
                Disclosure = PluginLiveDisclosure.OwnerApprovedSummary,
            }
            : null;
}

/// <summary>The bridge's optional contributions to Nova. Without Nova they stay dormant.</summary>
public sealed class DiscordNovaExtensions(
    IPluginExtensions extensions, DiscordUnansweredNotifier unanswered) : IDisposable
{
    private IDisposable? live;

    public void Start()
        => live ??= extensions.RegisterEventProjector(
            DiscordUnansweredNotifier.LiveExtensionId, DiscordUnansweredNotifier.EventType,
            unanswered.ProjectAsync);

    public void Dispose()
    {
        live?.Dispose();
        live = null;
    }
}
