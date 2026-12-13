using System.Globalization;
using Leaf.Sdk.Services;

namespace Leaf.Plugins.LeafDiscord;

internal sealed class DiscordVoiceRoomProvider(DiscordBotConfigurationStore configurations, DiscordAgentResolver agents,
    DiscordBotService bots) : IVoiceRoomTransport
{
    public string Id => "discord";

    public async Task<IReadOnlyList<VoiceRoomDestination>> ListDestinationsAsync(VoiceRoomContext context, CancellationToken ct)
    {
        if (!context.IsAdministrator) return [];
        var destinations = new List<VoiceRoomDestination>();
        foreach (var config in await configurations.ListAsync(ct))
        {
            if (!await AllowedAsync(config, context, ct)) continue;
            foreach (var room in bots.VoiceDestinations(config.EntityId))
            {
                var groupId = $"{config.EntityId:D}/{room.GuildId}";
                destinations.Add(new($"{groupId}/{room.ChannelId}", room.Channel, groupId, room.Server, room.IconUrl,
                    room.Unavailable));
            }
        }
        return destinations;
    }

    public async Task RunAsync(VoiceRoomContext context, string destinationId,
        Func<IVoiceRoomConnection, CancellationToken, Task> connected, CancellationToken ct)
    {
        var parts = destinationId.Split('/');
        if (parts.Length != 3 || !Guid.TryParseExact(parts[0], "D", out var bot)
            || !ulong.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var guild)
            || !ulong.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var channel))
            throw new ArgumentException("Invalid Discord voice destination.", nameof(destinationId));
        var config = await configurations.GetAsync(bot, ct);
        if (config is null || !await AllowedAsync(config, context, ct))
            throw new UnauthorizedAccessException("The Discord bot is unavailable to this Agent.");
        await bots.RunVoiceAsync(bot, guild, channel, (connection, life) => connected(connection, life), ct);
    }

    private async Task<bool> AllowedAsync(LeafDiscordConfig config, VoiceRoomContext context, CancellationToken ct)
        => context.IsAdministrator && config.Enabled
            && (string.IsNullOrWhiteSpace(config.OwnerUserId)
                || string.Equals(config.OwnerUserId, context.ControllerUserId, StringComparison.OrdinalIgnoreCase))
            && Guid.TryParse(context.AgentId, out var agent)
            && (await agents.ResolveAsync(config.AgentId, ct))?.Id == agent;
}
