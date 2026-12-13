using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

public sealed class DiscordVoiceTurnsTests
{
    [Theory]
    [InlineData("Bonjour Nova, on y va ?", true)]
    [InlineData("Dis, Nova ?", true)]
    [InlineData("Hey Nova, where is it?", true)]
    [InlineData("Nova!", true)]
    [InlineData("NovaScotia", false)]
    [InlineData("J'ai parlé de Nova.", false)]
    public void Recognizes_direct_addresses_in_group_speech(string text, bool addressed)
        => Assert.Equal(addressed, DiscordVoiceTurns.Addressed(text, "Nova"));

    [Fact]
    public void Concurrent_humans_with_same_nickname_have_separate_audio_and_utterances()
    {
        var turns = new DiscordVoiceTurns();
        var results = new List<DiscordVoiceUtterance>();
        for (int tick = 0; tick < 136; tick++)
        {
            foreach (var key in new[] { "first", "second" })
            {
                short value = tick < 110 ? (short)(key == "first" ? 500 : -500) : (short)0;
                var item = turns.Feed(new(new(key, "Sam", key, ""), tick, TimeSpan.FromMilliseconds(20 * tick),
                    Enumerable.Repeat(value, 320).ToArray()));
                if (item != null) results.Add(item);
            }
        }
        Assert.Equal(4, results.Count);
        Assert.Equal(2, results.Select(t => t.Id).Distinct().Count());
        foreach (var speaker in results.GroupBy(item => item.Speaker.Key))
        {
            var final = Assert.Single(speaker, i => i.Final);
            var preview = Assert.Single(speaker, i => !i.Final);
            Assert.Equal(final.Id, preview.Id);
            Assert.Equal(speaker.Key == "first" ? 500 : -500, BitConverter.ToInt16(final.Audio));
            Assert.True(final.Audio.Length > preview.Audio.Length);
        }
    }
}
