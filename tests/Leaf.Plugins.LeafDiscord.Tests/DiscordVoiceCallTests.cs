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

    [Theory(Timeout = 8000)]
    [InlineData("solo", "Can you hear me?", true, true)]
    [InlineData("solo", "  ", false, false)]
    [InlineData("quiet listener", "Can you hear me?", false, false)]
    [InlineData("join while talking", "Can you hear me?", false, false)]
    [InlineData("leave while talking", "Can you hear me?", false, false)]
    [InlineData("join during recognition", "Can you hear me?", false, false)]
    [InlineData("join during reply", "Can you hear me?", true, false)]
    [InlineData("join during synthesis", "Can you hear me?", true, false)]
    [InlineData("join while talking", "Hey Nova, can you hear me?", true, true)]
    public async Task One_on_one_turn_needs_no_name_only_while_alone(
        string scenario, string words, bool shouldAsk, bool shouldPlay)
    {
        var call = NewCall();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var audience = new DiscordVoiceAudience();
        var alone = scenario is not ("quiet listener" or "leave while talking");
        void Change(string stage)
        {
            if (scenario != stage) return;
            alone = !alone;
            audience.Changed();
        }
        var room = new TestRoom(
            key => audience.ForSpeaker(11, () => alone ? [11UL] : [11UL, 22UL]),
            () => { Change("join while talking"); Change("leave while talking"); });
        const string control = "Nova, next question.";
        var asked = new List<string>();
        var listens = 0;
        Task<string?> Answer(DiscordVoiceUtterance item, ulong account, string recognized, CancellationToken ct)
        {
            Assert.Equal(11UL, account);
            Assert.True(item.Final);
            asked.Add(recognized);
            if (recognized != control) Change("join during reply");
            return Task.FromResult<string?>(recognized == control ? "Next." : "Yes.");
        }
        Task<RoomSpeechResult> Process(string op, byte[]? audio, string? text, CancellationToken ct)
        {
            if (op == "listen")
            {
                Change("join during recognition");
                return Task.FromResult(new RoomSpeechResult(++listens == 1 ? words : control, null));
            }
            if (text == "Yes.") Change("join during synthesis");
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(new RoomSpeechResult(null, new byte[] { (byte)(text == "Next." ? 2 : 1), 0 }));
        }
        try
        {
            await DiscordVoiceCalls.ProcessAsync(call, room, new("agent", "Nova", "nova", ""),
                Answer, Process, timeout.Token);
            Assert.Equal(shouldAsk ? new[] { words, control } : new[] { control }, asked);
            var spoken = call.Poll(0).Events.Where(row => row.Role == "assistant" && row.Final).Select(row => row.Text);
            Assert.Equal(shouldPlay ? new[] { "Yes.", "Next." } : new[] { "Next." }, spoken);
            Assert.Equal(shouldPlay ? 2 : 1, room.Played);
        }
        finally { call.Life.Dispose(); }
    }

    [Theory(Timeout = 8000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_solo_speech_prepares_the_session_during_recognition(bool alone)
    {
        var call = NewCall();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var room = new TestRoom(_ => alone ? CancellationToken.None : null, () => { });
        var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heard = 0;
        var replies = 0;
        Task Open(CancellationToken ct)
        {
            Assert.True(opened.TrySetResult());
            return Task.CompletedTask;
        }
        async Task<RoomSpeechResult> Speech(string operation, byte[]? audio, string? text, CancellationToken ct)
        {
            if (operation == "speak") return new(null, [2, 0]);
            if (++heard == 1)
            {
                if (alone) await opened.Task.WaitAsync(ct);
                else Assert.False(opened.Task.IsCompleted);
                return new("Hello", null);
            }
            if (!alone) Assert.False(opened.Task.IsCompleted);
            return new("Hey Nova", null);
        }
        Task<string?> Answer(DiscordVoiceUtterance turn, ulong user, string text, CancellationToken ct)
        {
            Assert.True(opened.Task.IsCompletedSuccessfully);
            Assert.True(turn.Final);
            replies++;
            return Task.FromResult(text == "Hello" ? null : "Hi");
        }
        try
        {
            await DiscordVoiceCalls.ProcessAsync(call, room, new("agent", "Nova", "nova", ""),
                Answer, Speech, timeout.Token, open: Open);
            Assert.Equal(alone ? 2 : 1, replies);
            Assert.Equal(1, room.Played);
        }
        finally { call.Life.Dispose(); }
    }

    private sealed class TestRoom(Func<string, CancellationToken?>? solo = null, Action? duringSpeech = null)
        : IDiscordVoiceConnection
    {
        private readonly TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Played;
        public CancellationToken? SoloSpeaker(string key) => solo?.Invoke(key);
        public ulong Account(string key) => key == "one" ? 11UL : 22UL;

        public async IAsyncEnumerable<DiscordVoiceInput> ReadAsync(Func<bool> paused,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (duringSpeech != null)
            {
                // Finish with a named control turn so silence is tested without a timing guess.
                for (int tick = 0; tick < 100; tick++)
                {
                    if (tick == 10) duringSpeech();
                    short amplitude = (short)(tick % 50 < 20 ? 1000 : 0);
                    yield return new(new("one", "Sam", "sam", ""), tick, TimeSpan.FromMilliseconds(20 * tick),
                        Enumerable.Repeat(amplitude, 320).ToArray());
                }
                await done.Task.WaitAsync(ct);
                yield break;
            }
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
            short payload = 0;
            await foreach (var frame in frames.WithCancellation(ct))
            {
                Assert.Equal(960, frame.Length);
                payload = frame[0];
                Played++;
            }
            if (duringSpeech == null || payload == 2) done.TrySetResult();
        }
    }
}
