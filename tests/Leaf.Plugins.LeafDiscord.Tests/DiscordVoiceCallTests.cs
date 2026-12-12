using System.Runtime.CompilerServices;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

public sealed class DiscordVoiceCallTests
{
    private static DiscordVoiceCalls.Call NewCall() => new("owner",
        new(Guid.NewGuid(), Guid.NewGuid(), "guild", "channel", "tts", "test", "en", "auto"));

    [Fact]
    public void Pause_revokes_queued_speech_and_clears_unfinished_captions_once()
    {
        var call = NewCall();
        try
        {
            var version = call.ListenVersion;
            call.Caption("turn", "user", new("first", "Sam", "sam", ""), "Hello", false);
            call.SetPaused(true);
            call.SetPaused(true);
            Assert.False(call.Heard(new("late", new("first", "Sam", "sam", ""), [], false, version), "late"));
            var snapshot = call.Poll(1);
            Assert.True(snapshot.Paused);
            var end = Assert.Single(snapshot.Events);
            Assert.True(end.Final);
            Assert.Equal("", end.Text);
            call.SetPaused(false);
            Assert.False(call.Paused);
            Assert.NotEqual(version, call.ListenVersion);
        }
        finally { call.Life.Dispose(); }
    }

    [Fact]
    public async Task Playback_captions_progress_during_speech_and_stop_with_the_audio()
    {
        var words = "A quick test with multiple words.";
        var shown = new List<(string Text, bool Final)>();
        var pcm = new byte[50 * 1920];
        int count = 0;
        await foreach (var frame in DiscordVoiceCalls.Frames(pcm, words, (s, f) => shown.Add((s, f))))
        {
            if (++count == 17)
            {
                Assert.NotEmpty(shown);
                Assert.False(shown.Last().Final);
            }
        }
        Assert.True(shown.Last().Final);
        Assert.Equal(words, string.Concat(shown.Select(part => part.Text)));
        shown.Clear();
        count = 0;
        await foreach (var frame in DiscordVoiceCalls.Frames(pcm, words, (s, f) => shown.Add((s, f))))
            if (++count == 17) break;
        Assert.False(shown.Last().Final);
        Assert.DoesNotContain("multiple", string.Concat(shown.Select(part => part.Text)));
    }

    [Fact(Timeout = 8000)]
    public async Task Two_people_one_addressed_turn_one_reviewed_reply_to_the_same_room()
    {
        var call = NewCall();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var room = new TestRoom();
        var asked = 0;
        var outputs = 0;
        Task<string?> Answer(DiscordVoiceUtterance item, ulong account, string recognized, CancellationToken ct)
        {
            Assert.Equal(11UL, account);
            Assert.True(item.Final);
            Assert.Equal("Hey Nova, are you there?", recognized);
            asked++;
            return Task.FromResult<string?>("Yes.");
        }
        Task<RoomSpeechResult> Process(string op, byte[]? audio, string? text, CancellationToken ct)
        {
            if (op == "listen")
            {
                Assert.Null(text);
                var first = BitConverter.ToInt16(audio!) > 0;
                return Task.FromResult(new RoomSpeechResult(first ? "Hey Nova, are you there?" : "Hi Sam.", null));
            }
            outputs++;
            Assert.Equal("speak", op);
            Assert.Equal("Yes.", text);
            Assert.Null(audio);
            return Task.FromResult(new RoomSpeechResult(null, new byte[2000]));
        }
        try
        {
            await DiscordVoiceCalls.ProcessAsync(call, room, new("agent", "Nova", "nova", ""),
                Answer, Process, timeout.Token);
            Assert.Equal(1, asked);
            Assert.Equal(1, outputs);
            Assert.Equal(2, room.Played);
            var entries = call.Poll(0).Events;
            Assert.Equal(new[] { "one", "two", "agent" }, entries.Where(row => row.Final).Select(row => row.Speaker.Key));
            Assert.Equal("Yes.", entries.Last().Text);
            Assert.Empty(call.Poll(entries.Last().Sequence).Events);
        }
        finally { call.Life.Dispose(); }
    }

    private sealed class TestRoom : IDiscordVoiceConnection
    {
        private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Played;
        public ulong Account(string key) => key == "one" ? 11UL : 22UL;

        public async IAsyncEnumerable<DiscordVoiceInput> ReadAsync(Func<bool> paused,
            [EnumeratorCancellation] CancellationToken ct)
        {
            for (int tick = 0; tick < 132; tick++)
                foreach (var key in new[] { "one", "two" })
                {
                    short amplitude = tick < 105 ? (short)(key == "one" ? 1000 : -1000) : (short)0;
                    yield return new(new(key, "Sam", key, ""), tick, TimeSpan.FromMilliseconds(20 * tick),
                        Enumerable.Repeat(amplitude, 320).ToArray());
                }
            await done.Task.WaitAsync(ct);
        }

        public async Task PlayAsync(IAsyncEnumerable<short[]> frames, CancellationToken ct)
        {
            await foreach (var frame in frames.WithCancellation(ct))
            {
                Assert.Equal(960, frame.Length);
                Played++;
            }
            done.TrySetResult();
        }
    }
}
