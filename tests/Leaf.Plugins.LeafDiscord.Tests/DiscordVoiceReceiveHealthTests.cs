using Discord;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

public sealed class DiscordVoiceReceiveHealthTests
{
    [Fact]
    public void Only_a_missing_key_from_a_DAVE_receive_stream_identifies_a_speaker()
    {
        const string detail = "Failed to decrypt audio packet for 42: MissingKeyRatchet";
        static ulong? Speaker(string source, string message) =>
            DiscordVoiceReceiveHealth.MissingKeySpeaker(new LogMessage(LogSeverity.Warning, source, message));
        Assert.Equal(42UL, Speaker("Dave decrypt stream 42", detail));
        Assert.Null(Speaker("Dave encrypt stream", detail));
        Assert.Null(Speaker("Dave decrypt stream 42", "Unexpected transition id: 1"));
        Assert.Null(Speaker("Dave decrypt stream unknown", detail));
        Assert.Null(Speaker("Gateway", detail));
    }

    [Fact]
    public void A_burst_of_undecryptable_speech_followed_by_silence_surfaces_the_failure()
    {
        var health = new DiscordVoiceReceiveHealth();
        // The salon failure delivered 94 consecutive 20 ms packets, then silence.
        for (var i = 0; i < 94; i++)
        {
            health.MissingKey();
            health.Check(TimeSpan.FromMilliseconds(i * 20), false);
        }
        Assert.Throws<DiscordVoiceDecryptionException>(() => health.Check(TimeSpan.FromSeconds(3), false));
    }

    [Fact]
    public void A_decoded_frame_or_pause_clears_the_window_and_brief_rekeys_do_not_accumulate()
    {
        var health = new DiscordVoiceReceiveHealth();
        health.Check(TimeSpan.Zero, false);
        for (var i = 0; i < 60; i++) health.MissingKey();
        health.Check(TimeSpan.FromSeconds(1), false);
        health.Check(TimeSpan.FromSeconds(2), true);
        for (var i = 4; i <= 28; i += 4)
        {
            for (var j = 0; j < 25; j++) health.MissingKey();
            health.Check(TimeSpan.FromSeconds(i), false);
            health.Check(TimeSpan.FromSeconds(i + 3), false);
        }
        health.Check(TimeSpan.FromMinutes(1), false);
    }
}
