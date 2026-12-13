using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Threading.Channels;
using Leaf.Sdk.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Leaf.Plugins.LeafDiscord;

internal sealed record VoiceJoin(Guid AgentId, Guid BotId, string GuildId, string ChannelId,
    string SpeechProvider, string Voice, string? Language, string? ListeningLanguage);
internal sealed record RoomSpeechResult(string? Text, byte[]? Pcm);
internal sealed record VoiceCaption(long Sequence, string Id, string Role, DiscordVoiceSpeaker Speaker, string Text, bool Final);
internal sealed record VoiceSnapshot(string State, bool Paused, IReadOnlyList<VoiceCaption> Events, string? Error);

internal sealed class DiscordVoiceCalls(DiscordBotService bots, DiscordBotConfigurationStore configurations,
    DiscordAgentResolver agents, IComputeGateway compute, DiscordConversationCoordinator conversations,
    IHostApplicationLifetime lifetime, ILogger<DiscordVoiceCalls> log)
{
    private readonly ConcurrentDictionary<string, Call> calls = new();

    internal sealed class Call(string owner, VoiceJoin join)
    {
        internal readonly string Owner = owner;
        internal readonly VoiceJoin Join = join;
        internal readonly CancellationTokenSource Life = new(TimeSpan.FromSeconds(35));
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal volatile string State = "starting";
        private int listenVersion;
        internal int ListenVersion => Volatile.Read(ref listenVersion);
        internal bool Paused => (ListenVersion & 1) != 0;
        internal void SetPaused(bool paused)
        {
            lock (events)
            {
                if (paused == Paused) return;
                Interlocked.Increment(ref listenVersion);
                if (!paused) return;
                // Remove provisional text for utterances cut short by the pause.
                var open = events.Where(e => e.Role == "user").GroupBy(e => e.Id).Select(g => g.Last()).Where(e => !e.Final).ToArray();
                foreach (var item in open) Caption(item.Id, item.Role, item.Speaker, "", true);
            }
        }
        internal string? Error;
        private readonly Queue<VoiceCaption> events = new();
        private long sequence;

        internal VoiceSnapshot Poll(long after)
        {
            if (State is "connected" or "starting" && !Life.IsCancellationRequested)
                Life.CancelAfter(TimeSpan.FromSeconds(35));
            lock (events) return new(State, Paused, events.Where(e => e.Sequence > after).ToArray(), Error);
        }

        internal bool Heard(DiscordVoiceUtterance item, string text)
        {
            lock (events)
            {
                if (Paused || item.Version != ListenVersion) return false;
                Caption(item.Id, "user", item.Speaker, text, item.Final);
                return true;
            }
        }

        internal void Caption(string id, string role, DiscordVoiceSpeaker speaker, string text, bool final)
        {
            lock (events)
            {
                events.Enqueue(new(++sequence, id, role, speaker, text, final));
                if (events.Count > 150) events.Dequeue();
            }
        }
    }

    internal Call? Find(string owner, string id)
        => calls.TryGetValue(id, out var call) && call.Owner == owner ? call : null;

    internal async Task<Call> StartAsync(string owner, LeafDiscordConfig config, VoiceJoin join,
        CancellationToken ct)
    {
        if (!ulong.TryParse(join.GuildId, out var guild) || !ulong.TryParse(join.ChannelId, out var channel))
            throw new ArgumentException("Invalid destination.");
        var target = bots.VoiceDestinations(join.BotId).SingleOrDefault(d =>
            d.GuildId == join.GuildId && d.ChannelId == join.ChannelId);
        if (target == null || target.Unavailable != null)
            throw new InvalidOperationException(target?.Unavailable ?? "Channel unavailable.");
        var agent = await agents.ResolveAsync(config.AgentId, ct) ?? throw new InvalidOperationException("Missing Agent.");
        var call = new Call(owner, join);
        var origin = await DiscordComputeProvenance.CreateAsync(configurations.EntityStore, config.AgentId, owner,
            [new("voice-call", call.Id)], call.Id, ct);
        var provenance = origin with { Origin = origin.Origin with {
            Entrypoint = new ComputeEntrypoint("discord", "/api/apps/leaf-discord/voice/calls", "POST") } };
        var speech = new DiscordRoomSpeech(compute, provenance, call.Id, join);
        // No bot movement if this installation cannot serve the selected speech route.
        await speech.InvokeAsync("check", null, null, ct);
        ct.ThrowIfCancellationRequested();
        if (!calls.TryAdd(call.Id, call)) throw new InvalidOperationException("Call identity collision.");
        var bot = new DiscordVoiceSpeaker("agent", agent.Name, agent.Slug, JsonRead.String(agent.Data, "avatar") ?? "");
        var session = new DiscordVoiceConversation(conversations, config, target, call.Id, owner);
        using (ExecutionContext.SuppressFlow())
            _ = Task.Run(async () =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping, call.Life.Token);
                linked.CancelAfter(TimeSpan.FromHours(2));
                try
                {
                    await bots.RunVoiceAsync(join.BotId, guild, channel, async (connection, token) =>
                    {
                        call.State = "connected";
                        await ProcessAsync(call, connection, bot, session.AnswerAsync, speech.InvokeAsync,
                            token, log, session.OpenAsync);
                    }, linked.Token);
                }
                catch (OperationCanceledException) { }
                catch (DiscordVoiceDecryptionException)
                {
                    log.LogWarning("Discord voice call {Id} stopped after repeated audio key failures", call.Id);
                    call.Error = "Discord connected, but Leaf couldn't decrypt incoming audio. Please rejoin the channel.";
                }
                catch (Exception ex)
                {
                    log.LogWarning("Discord voice call {Id} ended with {ErrorType}", call.Id, ex.GetType().Name);
                    call.Error = "Discord voice disconnected. Check channel permissions and speech availability.";
                }
                finally
                {
                    call.State = "ended";
                    call.Life.Cancel();
                    if (session.SessionId is { } sessionId)
                    {
                        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        try
                        {
                            using var request = new HttpRequestMessage(HttpMethod.Post,
                                $"/ai-session/sessions/{Uri.EscapeDataString(sessionId)}/stop");
                            using var response = await compute.SendAsync(request,
                                provenance with { CapturedAt = DateTimeOffset.UtcNow }, stop.Token);
                            response.EnsureSuccessStatusCode();
                        }
                        catch (Exception ex)
                        {
                            log.LogWarning("Discord voice session stop failed for call {Id}: {Type}", call.Id, ex.GetType().Name);
                        }
                    }
                    try { await Task.Delay(TimeSpan.FromSeconds(40), lifetime.ApplicationStopping); }
                    catch (OperationCanceledException) { }
                    calls.TryRemove(call.Id, out _);
                }
            });
        return call;
    }

    internal static async Task ProcessAsync(Call call, IDiscordVoiceConnection connection, DiscordVoiceSpeaker bot,
        Func<DiscordVoiceUtterance, ulong, string, CancellationToken, Task<string?>> answer,
        Func<string, byte[]?, string?, CancellationToken, Task<RoomSpeechResult>> speech, CancellationToken ct,
        ILogger<DiscordVoiceCalls>? logger = null, Func<CancellationToken, Task>? open = null)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = Channel.CreateBounded<DiscordVoiceUtterance>(new BoundedChannelOptions(12)
            { SingleReader = true, SingleWriter = true });
        var replies = Channel.CreateBounded<(DiscordVoiceUtterance Utterance, string Text)>(4);
        var startConversation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var playbackGate = new object();
        CancellationTokenSource? playing = null;
        var lastSpeech = Environment.TickCount64;
        var input = ReadAsync();
        var recognition = RecognizeAsync();
        var playback = ReplyAsync();
        try { await await Task.WhenAny(input, recognition, playback); }
        finally
        {
            life.Cancel();
            try { await Task.WhenAll(input, recognition, playback); } catch (OperationCanceledException) { }
        }

        async Task ReadAsync()
        {
            var turns = new DiscordVoiceTurns(connection.SoloSpeaker);
            var version = call.ListenVersion;
            await foreach (var frame in connection.ReadAsync(() => call.Paused, life.Token))
            {
                if (version != call.ListenVersion)
                {
                    version = call.ListenVersion;
                    turns = new DiscordVoiceTurns(connection.SoloSpeaker);
                }
                if (call.Paused) continue;
                if (DiscordVoiceTurns.Voiced(frame.Samples))
                    Interlocked.Exchange(ref lastSpeech, Environment.TickCount64);
                if (turns.Feed(frame) is not { } utterance) continue;
                if (!queue.Writer.TryWrite(utterance with { Version = version }) && utterance.Final)
                    throw new InvalidOperationException("Recognition queue is full.");
            }
        }

        async Task RecognizeAsync()
        {
            await foreach (var item in queue.Reader.ReadAllAsync(life.Token))
            {
                if (call.Paused || item.Version != call.ListenVersion) continue;
                // Overlap cold session setup with solo recognition. No text is sent
                // until the final caption qualifies, and groups wait for an address.
                if (item.Solo is { IsCancellationRequested: false }) startConversation.TrySetResult();
                var result = await speech("listen", item.Audio, null, life.Token);
                var text = result.Text?.Trim() ?? "";
                if (!call.Heard(item, text)) continue;
                var named = DiscordVoiceTurns.Addressed(text, bot.Name);
                var eligible = text.Length > 0 && (named || item.Solo is { IsCancellationRequested: false });
                if (item.Final)
                    logger?.LogInformation("Discord voice call {Id} turn: {Decision}", call.Id,
                        text.Length == 0 ? "empty" : named ? "addressed" : eligible ? "solo" : "caption only");
                if (!eligible) continue;
                lock (playbackGate) playing?.Cancel();
                // Only unnamed turns require the speaker to stay alone until playback ends.
                if (!item.Final) continue;
                startConversation.TrySetResult();
                await replies.Writer.WriteAsync((named ? item with { Solo = null } : item, text), life.Token);
            }
        }

        async Task ReplyAsync()
        {
            await startConversation.Task.WaitAsync(life.Token);
            if (open != null) await open(life.Token);
            await foreach (var (item, text) in replies.Reader.ReadAllAsync(life.Token))
            {
                bool Stale() => call.Paused || item.Version != call.ListenVersion
                    || item.Solo is { IsCancellationRequested: true };
                if (Stale()) continue;
                string? reply;
                try { reply = await answer(item, connection.Account(item.Speaker.Key), text, life.Token); }
                catch (DiscordSentinelRefusedException)
                {
                    logger?.LogWarning("Discord voice call {Id} reply withheld by review", call.Id);
                    continue;
                }
                if (Stale()) continue;
                if (string.IsNullOrWhiteSpace(reply))
                {
                    logger?.LogInformation("Discord voice call {Id} has no speakable reply", call.Id);
                    continue;
                }
                using var playback = CancellationTokenSource.CreateLinkedTokenSource(life.Token, item.Solo ?? default);
                bool sent = false;
                lock (playbackGate) playing = playback;
                try
                {
                    var output = await speech("speak", null, reply, playback.Token);
                    if (Stale()) continue;
                    if (output.Pcm is not { Length: > 0 } pcm)
                    {
                        logger?.LogWarning("Discord voice call {Id} received empty playback audio", call.Id);
                        continue;
                    }
                    while (!Stale() && Environment.TickCount64 - Interlocked.Read(ref lastSpeech) < 350)
                        await Task.Delay(50, playback.Token);
                    if (Stale()) continue;
                    await connection.PlayAsync(Frames(pcm, reply, (delta, final) =>
                    {
                        sent = !final;
                        call.Caption(item.Id, "assistant", bot, delta, final);
                    }), playback.Token);
                    logger?.LogInformation("Discord voice call {Id} finished playback", call.Id);
                }
                catch (OperationCanceledException) when (playback.IsCancellationRequested && !life.IsCancellationRequested)
                {
                    if (sent) call.Caption(item.Id, "assistant", bot, "", true);
                }
                finally { lock (playbackGate) playing = null; }
            }
        }
    }

    // The speech provider returns PCM without word timings. Pace complete words by the
    // frames accepted by Discord's short output buffer and keep the last word for the end.
    internal static async IAsyncEnumerable<short[]> Frames(byte[] pcm, string reply, Action<string, bool> caption)
    {
        await Task.CompletedTask;
        int shown = 0;
        for (int pos = 0; pos < pcm.Length; pos += 1920)
        {
            var frame = new short[960];
            Buffer.BlockCopy(pcm, pos, frame, 0, Math.Min(1920, pcm.Length - pos));
            yield return frame;
            var played = pos + 1920;
            if (played >= pcm.Length)
            {
                caption(reply[shown..], true);
                yield break;
            }
            if (played % (15 * 1920) != 0) continue;
            var limit = (int)((long)played * reply.Length / pcm.Length);
            while (limit > shown && !char.IsWhiteSpace(reply[limit])) limit--;
            if (limit == shown || string.IsNullOrWhiteSpace(reply[shown..limit])) continue;
            caption(reply[shown..limit], false);
            shown = limit;
        }
    }
}

internal sealed class DiscordRoomSpeech(IComputeGateway compute, ComputeProvenance provenance, string callId, VoiceJoin join)
{
    public async Task<RoomSpeechResult> InvokeAsync(string operation, byte[]? pcm, string? text, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/voice-session/room-speech")
        {
            Content = JsonContent.Create(new { operation, callId, join.Voice, join.SpeechProvider, join.Language,
                join.ListeningLanguage, pcm, text })
        };
        await request.Content.LoadIntoBufferAsync(1_400_000, ct);
        using var response = await compute.SendAsync(request, provenance with { CapturedAt = DateTimeOffset.UtcNow }, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<RoomSpeechResult>(ct)
            ?? throw new InvalidOperationException("Missing speech result.");
    }
}
