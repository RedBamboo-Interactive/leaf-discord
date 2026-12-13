using Leaf.Sdk.Services;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

public sealed class DiscordVoiceReplyTests
{
    private static readonly ExternalConversationHandle Handle = new("test", "voice-call", 1, "room", "session");

    private static ExternalConversationMessage Entry(long seq, string role, string kind, string uid, string text)
        => new(new("epoch", seq), uid, role, kind, text, DateTimeOffset.UnixEpoch);

    private static ExternalConversationPage Page(bool idle, params ExternalConversationMessage[] entries)
        => new(entries, entries.LastOrDefault()?.Cursor, idle);

    [Fact(Timeout = 8000)]
    public async Task Idle_immediately_after_second_input_is_not_a_reply()
    {
        // The session status and transcript are separate reads. The new input can appear first.
        var provider = new Script(
            Page(true, Entry(1, "user", "text", "a", "Hello"), Entry(16, "assistant", "text", "one", "Hi"),
                Entry(18, "assistant", "status", "", "completed")),
            Page(true, Entry(19, "user", "text", "b", "Why?")),
            Page(false, Entry(22, "assistant", "thinking", "two", "")),
            Page(true, Entry(61, "assistant", "text", "two", "Answer"),
                Entry(63, "assistant", "status", "", "completed")));
        var reader = new DiscordVoiceReplyReader();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        Assert.Equal("Hi", await reader.WaitAsync(provider, Handle, "a", timeout.Token));
        Assert.Equal("Answer", await reader.WaitAsync(provider, Handle, "b", timeout.Token));
        Assert.Equal(new long[] { 0, 18, 19, 22 }, provider.Reads);
    }

    [Fact]
    public async Task Only_final_delivery_text_for_the_admitted_turn_is_returned()
    {
        var provider = new Script(
            Page(true, Entry(1, "assistant", "text", "stale", "Old answer"),
                Entry(2, "assistant", "status", "", "completed"),
                Entry(3, "user", "text", "current", "Hello"),
                Entry(4, "assistant", "commentary", "draft", "Still working")) with { HasMore = true },
            Page(true, Entry(5, "assistant", "text", "answer", "Original") with { DeliveryContent = "Spoken" }));
        Assert.Equal("Spoken", await new DiscordVoiceReplyReader().WaitAsync(provider, Handle, "current", default));
        Assert.Equal(new long[] { 0, 4 }, provider.Reads);
    }

    [Theory]
    [InlineData("assistant", "status", "completed")]
    [InlineData("assistant", "text", DiscordControlMessages.NoReply)]
    [InlineData("user", "text", "A different turn")]
    public async Task Explicit_silence_or_a_superseding_user_turn_stays_silent(string role, string kind, string value)
    {
        var provider = new Script(Page(true, Entry(1, "user", "text", "a", "Hello"),
            Entry(2, role, kind, "other", value)));
        Assert.Null(await new DiscordVoiceReplyReader().WaitAsync(provider, Handle, "a", default));
        Assert.Single(provider.Reads);
    }

    [Fact]
    public async Task Callback_wakes_a_fresh_read_and_cannot_supply_text()
    {
        var provider = new Script(
            Page(true, Entry(1, "user", "text", "a", "Hello")),
            Page(true, Entry(2, "assistant", "text", "answer", "Confirmed")));
        var waiting = new DiscordVoiceReplyReader().WaitAsync(provider, Handle, "a", default);
        Assert.False(waiting.IsCompleted);
        await provider.SignalAsync(Handle);
        Assert.Equal("Confirmed", await waiting);
        Assert.Null(provider.Listener);
    }

    [Fact]
    public async Task Disconnect_cancels_a_wait_for_an_unfinished_turn()
    {
        var provider = new Script(Page(true, Entry(1, "user", "text", "a", "Question")));
        using var stop = new CancellationTokenSource();
        var waiting = new DiscordVoiceReplyReader().WaitAsync(provider, Handle, "a", stop.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Null(provider.Listener);
    }

    private sealed class Script(params ExternalConversationPage[] pages) : IExternalAgentConversationProvider
    {
        public List<long> Reads { get; } = [];
        public string ProviderId => "test";
        public bool CanHandle(string agentSlugOrId) => true;
        public Task<ExternalConversationHandle> OpenAsync(ExternalConversationOpenRequest request, CancellationToken ct)
            => throw new NotSupportedException();
        public Task<ExternalConversationAdmission> SendAsync(ExternalConversationHandle handle,
            ExternalConversationInput input, CancellationToken ct) => throw new NotSupportedException();
        public Task<ExternalConversationPage> ReadSettledAsync(ExternalConversationHandle handle,
            ExternalConversationCursor? after, int limit, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Reads.Add(after?.Sequence ?? 0);
            return Task.FromResult(pages[Reads.Count - 1]);
        }
        public Func<ExternalConversationSettled, CancellationToken, Task>? Listener { get; private set; }
        public Task SignalAsync(ExternalConversationHandle handle)
            => Listener!(new(handle.ProviderId, handle.BindingId, handle.Generation, handle.SessionId,
                new("epoch", 2)), default);

        public IDisposable SubscribeSettled(Func<ExternalConversationSettled, CancellationToken, Task> handler)
        {
            Assert.Null(Listener);
            Listener = handler;
            return new Subscription(this);
        }

        private sealed class Subscription(Script owner) : IDisposable
        {
            public void Dispose() => owner.Listener = null;
        }
    }
}
