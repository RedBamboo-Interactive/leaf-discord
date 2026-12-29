using Leaf.Sdk.Services;

namespace Leaf.Plugins.LeafDiscord;

/// <summary>Lets another plugin open an owner-approved forum post as the Agent's own bot.</summary>
internal sealed class DiscordAgentForumPosts(
    DiscordBotConfigurationStore configurations, DiscordAgentResolver agents, DiscordBotService bots)
    : IAgentForumPosts
{
    public async Task<AgentForum?> FindForumAsync(
        string ownerUserId, string agentEntityId, string guildId, string forumName, CancellationToken ct = default)
    {
        foreach (var config in await configurations.ListAsync(ct))
            if (await BelongsToAsync(config, ownerUserId, agentEntityId, ct)
                && await bots.FindForumAsync(config.EntityId, guildId, forumName, ct) is { } forum)
                return forum;
        return null;
    }

    public async Task<AgentForumPost> CreateApprovedPostAsync(
        AgentForum forum, AgentForumPostRequest request, CancellationToken ct = default)
    {
        if (!Guid.TryParse(forum.BotId, out var botId)
            || await configurations.GetAsync(botId, ct) is not { Enabled: true } config
            || !string.Equals(config.OwnerUserId, request.OwnerUserId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This Discord bot is not available to the owner.");
        try
        {
            var post = await bots.CreateForumPostAsync(botId, forum.GuildId, forum.ForumId, request.Title,
                request.Content, request.IdempotencyKey, request.OwnerUserId, ct, request.Images);
            return new(post.PostId);
        }
        catch (Exception error) when (error is KeyNotFoundException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(error.Message, error);
        }
    }

    private async Task<bool> BelongsToAsync(
        LeafDiscordConfig config, string ownerUserId, string agentEntityId, CancellationToken ct)
        => DiscordEndpoints.CanAddressBot(new LeafAgentCaller(agentEntityId, ownerUserId), config,
            (await agents.ResolveAsync(config.AgentId, ct))?.Id.ToString());
}
