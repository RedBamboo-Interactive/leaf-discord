using Leaf.Sdk.Services;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

public sealed class DiscordAgentForumPostsTests
{
    [Fact]
    public void Approved_pictures_keep_their_order_bytes_and_descriptions()
    {
        var files = DiscordBotRuntime.ForumFiles([
            new([1, 2], "image/png", "The filter box"),
            new([3], "image/jpeg"),
        ]);

        Assert.Equal(["image-1.png", "image-2.jpg"], files.Select(file => file.FileName));
        Assert.Equal("The filter box", files[0].Description);
        Assert.Equal([1, 2], ((MemoryStream)files[0].Stream).ToArray());
        foreach (var file in files) file.Dispose();
    }

    [Fact]
    public void A_file_that_is_not_a_picture_is_refused()
        => Assert.Throws<ArgumentException>(() => DiscordBotRuntime.ForumFiles([new([1], "text/html")]));

    [Theory]
    [InlineData("someone-else", true)]
    [InlineData("owner", false)]
    public async Task Only_the_owner_of_an_enabled_bot_can_post_through_it(string ownerUserId, bool enabled)
    {
        var entities = new MemoryEntityStore();
        var configurations = new DiscordBotConfigurationStore(entities, new LeafDiscordConfigStore(entities));
        var bot = await configurations.CreateAsync(new(
            "100000000000000001", new string('a', 64), "token", false, enabled, [], [], AgentId: "nova"), ownerUserId: "owner");
        // The refusal comes before Discord is reached, so no bot service is needed.
        var posts = new DiscordAgentForumPosts(configurations, new DiscordAgentResolver(entities), null!);

        await Assert.ThrowsAsync<InvalidOperationException>(() => posts.CreateApprovedPostAsync(
            new(bot.EntityId.ToString("D"), "1", "Leaf", "2", "workstreams"),
            new(ownerUserId, "Title", "Content", [], "key")));
    }
}
