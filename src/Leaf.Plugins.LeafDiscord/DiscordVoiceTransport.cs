using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Threading.Channels;
using Leaf.Sdk.Services;
using Discord;
using Discord.Audio;
using Discord.WebSocket;

namespace Leaf.Plugins.LeafDiscord;

internal sealed record DiscordVoiceDestination(
    string GuildId, string Server, string? IconUrl, string ChannelId, string Channel, string? Unavailable);

internal sealed record DiscordVoiceInput(VoiceRoomParticipant Speaker, short[] Samples);

/// <summary>One instance per bot runtime. A Discord bot can occupy only one room per guild.</summary>
internal sealed class DiscordVoiceTransport
{
    private readonly ConcurrentDictionary<ulong, byte> occupied = new();

    internal static string? Unavailable(bool canConnect, bool canSpeak, bool useVad,
        int? limit, int connected, bool canMove, bool busy)
        => busy ? "This bot is already in a voice channel on this server."
         : !canConnect ? "The bot needs Connect permission."
         : !canSpeak ? "The bot needs Speak permission."
         : !useVad ? "The bot needs Use Voice Activity permission."
         : limit > 0 && connected >= limit && !canMove ? "This channel is full."
         : null;

    private string? UnavailableFor(SocketVoiceChannel channel)
    {
        var guild = channel.Guild;
        var perms = guild.CurrentUser.GetPermissions(channel);
        return Unavailable(perms.Connect, perms.Speak, perms.UseVAD,
            channel.UserLimit, channel.ConnectedUsers.Count, perms.MoveMembers,
            occupied.ContainsKey(guild.Id) || guild.CurrentUser.VoiceChannel != null || guild.AudioClient != null);
    }

    internal IEnumerable<DiscordVoiceDestination> Destinations(DiscordSocketClient client)
    {
        foreach (var guild in client.Guilds.Where(g => g.IsConnected).OrderBy(g => g.Name))
        foreach (var channel in guild.VoiceChannels.OrderBy(c => c.Position))
        {
            if (!Visible(channel)) continue;
            yield return new(guild.Id.ToString(), guild.Name, guild.IconUrl,
                channel.Id.ToString(), channel.Name, UnavailableFor(channel));
        }
    }

    private static bool Visible(SocketVoiceChannel channel)
        => channel.ChannelType == ChannelType.Voice && channel.Guild.AFKChannel?.Id != channel.Id
            && channel.Guild.CurrentUser.GetPermissions(channel).ViewChannel;

    internal async Task RunAsync(DiscordSocketClient client, ulong guildId, ulong channelId,
        Func<DiscordVoiceConnection, CancellationToken, Task> use, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var channel = client.GetGuild(guildId)?.GetVoiceChannel(channelId);
        if (channel == null || !Visible(channel) || !channel.Guild.IsConnected)
            throw new InvalidOperationException("The voice channel is no longer available.");
        if (UnavailableFor(channel) is { } error) throw new InvalidOperationException(error);
        if (!occupied.TryAdd(guildId, 0)) throw new InvalidOperationException("Another call is starting.");
        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            DiscordVoiceConnection? connection = null;
            Task Moved(SocketUser user, SocketVoiceState before, SocketVoiceState after)
            {
                if (!user.IsBot && (before.VoiceChannel?.Id == channelId) != (after.VoiceChannel?.Id == channelId))
                {
                    Volatile.Read(ref connection)?.RoomMemberChanged(user, after.VoiceChannel?.Id == channelId);
                }
                if (user.Id == client.CurrentUser.Id && before.VoiceChannel?.Id == channelId
                    && (after.VoiceChannel?.Id != channelId || after.IsMuted || after.IsDeafened))
                    lifetime.Cancel();
                return Task.CompletedTask;
            }
            Task Disconnected(Exception _) { lifetime.Cancel(); return Task.CompletedTask; }
            client.UserVoiceStateUpdated += Moved;
            client.Disconnected += Disconnected;
            try
            {
                // Never use ConnectAsync's default of disconnecting an existing call.
                var audio = await channel.ConnectAsync(selfDeaf: false, selfMute: false, disconnect: false);
                audio.Disconnected += Disconnected;
                try
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (audio.ConnectionState != ConnectionState.Connected)
                        throw new InvalidOperationException("Discord audio did not connect.");
                    using var joined = new DiscordVoiceConnection(channel, audio, lifetime.Token);
                    Volatile.Write(ref connection, joined);
                    joined.CheckRoom();
                    // Discord.Net drops undecryptable packets before AudioInStream. Its log
                    // event identifies a speaker, but not a guild. Never guess between calls.
                    Task Observe(LogMessage message)
                    {
                        if (DiscordVoiceReceiveHealth.MissingKeySpeaker(message) is { } id
                            && occupied.Count == 1 && channel.Guild.GetUser(id) is { IsBot: false } user
                            && user.VoiceChannel?.Id == channelId)
                            joined.Reception.MissingKey();
                        return Task.CompletedTask;
                    }
                    client.Log += Observe;
                    try { await use(joined, lifetime.Token); }
                    finally { client.Log -= Observe; }
                }
                finally { audio.Disconnected -= Disconnected; }
            }
            finally
            {
                client.Disconnected -= Disconnected;
                client.UserVoiceStateUpdated -= Moved;
                await channel.DisconnectAsync();
            }
        }
        finally { occupied.TryRemove(guildId, out _); }
    }
}

internal sealed class DiscordVoiceConnection(SocketVoiceChannel channel, IAudioClient audio,
    CancellationToken roomLifetime) : IVoiceRoomConnection, IDisposable
{
    internal DiscordVoiceReceiveHealth Reception { get; } = new();
    private readonly ConcurrentDictionary<ulong, VoiceRoomParticipant> speakers = new();
    private readonly object roomGate = new();
    private ChannelWriter<VoiceRoomInput>? roomInput;
    private readonly SemaphoreSlim playbackGate = new(1);
    private AudioOutStream? output;
    private long nextPacket;

    internal void CheckRoom()
    {
        var me = channel.Guild.CurrentUser;
        var perms = me.GetPermissions(channel);
        if (audio.ConnectionState != ConnectionState.Connected || me.VoiceChannel?.Id != channel.Id
            || me.IsMuted || me.IsDeafened || !perms.ViewChannel || !perms.Connect || !perms.Speak || !perms.UseVAD)
            throw new InvalidOperationException("Discord voice channel or permissions changed.");
    }

    internal static bool CanReceive(ulong id, ulong self, bool? bot, ulong? current, ulong expected)
        => id != self && bot is false && current == expected;

    private VoiceRoomParticipant? Resolve(ulong id)
    {
        var member = channel.Guild.GetUser(id);
        if (member is null || !CanReceive(id, channel.Guild.CurrentUser.Id, member.IsBot, member.VoiceChannel?.Id, channel.Id))
            return null;
        return Describe(member);
    }

    private VoiceRoomParticipant Describe(SocketGuildUser member) => speakers.GetOrAdd(member.Id, _ =>
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var duplicate = channel.ConnectedUsers.Any(other => other.Id != member.Id &&
            string.Equals(other.DisplayName, member.DisplayName, StringComparison.OrdinalIgnoreCase));
        var name = duplicate ? $"{member.DisplayName} (@{member.Username})" : member.DisplayName;
        return new(key, name, member.GetDisplayAvatarUrl(size: 64) ?? member.GetDefaultAvatarUrl());
    });

    internal void RoomMemberChanged(SocketUser user, bool joined)
    {
        lock (roomGate)
        {
            if (roomInput is null) return;
            VoiceRoomInput? change = joined && channel.Guild.GetUser(user.Id) is { } member
                ? new VoiceRoomInput.Joined(Describe(member))
                : !joined && speakers.TryGetValue(user.Id, out var speaker)
                    ? new VoiceRoomInput.Left(speaker.Id) : null;
            if (change is not null && !roomInput.TryWrite(change))
                roomInput.TryComplete(new InvalidOperationException("Discord room media is congested."));
        }
    }

    async IAsyncEnumerable<VoiceRoomInput> IVoiceRoomConnection.ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var input = Channel.CreateBounded<VoiceRoomInput>(new BoundedChannelOptions(240) { SingleReader = true });
        lock (roomGate)
        {
            if (roomInput is not null) throw new InvalidOperationException("Discord room media is already being read.");
            input.Writer.TryWrite(new VoiceRoomInput.Roster(channel.ConnectedUsers.Where(member => !member.IsBot)
                .Select(Describe).ToArray()));
            roomInput = input.Writer;
        }

        async Task CaptureAsync()
        {
            try
            {
                await foreach (var frame in ReadAudioAsync(life.Token))
                    await input.Writer.WriteAsync(new VoiceRoomInput.Audio(frame.Speaker.Id, frame.Samples), life.Token);
                input.Writer.TryComplete();
            }
            catch (Exception ex) { input.Writer.TryComplete(ex); }
        }

        var capture = CaptureAsync();
        try
        {
            await foreach (var item in input.Reader.ReadAllAsync(ct)) yield return item;
        }
        finally
        {
            lock (roomGate) roomInput = null;
            await life.CancelAsync();
            await capture;
        }
    }

    // A DAVE rekey can replace AudioInStream without changing the member. Use the live
    // stream map on each tick, including streams created before ConnectAsync returned.
    private async IAsyncEnumerable<DiscordVoiceInput> ReadAudioAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var active = new Dictionary<ulong, (VoiceRoomParticipant Speaker, long Last)>();
        long tick = 0;
        var lastHuman = TimeSpan.Zero;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        while (await timer.WaitForNextTickAsync(ct))
        {
            CheckRoom();
            tick++;
            var now = clock.Elapsed;
            if (tick % 50 == 0)
            {
                if (channel.ConnectedUsers.Any(user => !user.IsBot)) lastHuman = now;
                else if (now - lastHuman >= TimeSpan.FromSeconds(60)) yield break;
            }
            var streams = audio.GetStreams();
            var decoded = false;
            foreach (var (id, stream) in streams)
            {
                // Keep only a small jitter buffer. Always drain unknown users and bots.
                var member = Resolve(id);
                var discard = member == null ? stream.AvailableFrames : stream.AvailableFrames - 4;
                while (discard-- > 0 && stream.TryReadFrame(ct, out _)) { }
                if (member == null || !stream.TryReadFrame(ct, out var frame) || frame.Missed
                    || frame.Payload is not { Length: DiscordVoicePcm.StereoBytes }) continue;
                decoded = true;
                active[id] = (member, tick);
                yield return new(member, DiscordVoicePcm.Downmix(frame.Payload));
            }
            Reception.Check(now, decoded);
            foreach (var (id, state) in active.ToArray())
            {
                if (tick - state.Last > 75 || Resolve(id) is null) active.Remove(id);
                else if (state.Last != tick)
                    yield return new(state.Speaker, new short[320]);
            }
        }
    }

    public async Task PlayAsync(IAsyncEnumerable<ReadOnlyMemory<short>> monoFrames, CancellationToken ct)
    {
        await playbackGate.WaitAsync(ct);
        var speaking = false;
        var silence = new byte[DiscordVoicePcm.StereoBytes];
        async Task FinishBurstAsync()
        {
            if (!speaking) return;
            speaking = false;
            if (roomLifetime.IsCancellationRequested || audio.ConnectionState != ConnectionState.Connected) return;
            try
            {
                for (var i = 0; i < 5; i++) await SendPacketAsync(silence, roomLifetime);
            }
            finally
            {
                if (audio.ConnectionState == ConnectionState.Connected) await audio.SetSpeakingAsync(false);
            }
        }
        try
        {
            CheckRoom();
            // Keep the same Opus, RTP and encryption state for the entire audio connection.
            output ??= audio.CreateDirectPCMStream(AudioApplication.Voice);
            var bytes = new byte[DiscordVoicePcm.StereoBytes];
            await using var reader = monoFrames.GetAsyncEnumerator(ct);
            while (true)
            {
                var next = reader.MoveNextAsync();
                if (speaking && !next.IsCompleted)
                {
                    var pending = next.AsTask();
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var idle = Task.Delay(TimeSpan.FromMilliseconds(80), wait.Token);
                    if (await Task.WhenAny(pending, idle) == idle) await FinishBurstAsync();
                    else await wait.CancelAsync();
                    next = new ValueTask<bool>(pending);
                }
                if (!await next) break;
                if (!speaking)
                {
                    await audio.SetSpeakingAsync(true);
                    speaking = true;
                    await SendPacketAsync(silence, ct);
                    await SendPacketAsync(silence, ct);
                }
                DiscordVoicePcm.Stereo(reader.Current.Span, bytes);
                await SendPacketAsync(bytes, ct);
            }
        }
        finally
        {
            try { await FinishBurstAsync(); }
            finally { playbackGate.Release(); }
        }
    }

    private async Task SendPacketAsync(byte[] packet, CancellationToken ct)
    {
        long period = Stopwatch.Frequency / 50;
        long now = Stopwatch.GetTimestamp();
        long deadline = nextPacket < now - period ? now : nextPacket;
        var delay = Stopwatch.GetElapsedTime(now, deadline);
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct);
        ct.ThrowIfCancellationRequested();
        CheckRoom();
        nextPacket = deadline + period;
        // Cancel between packets. Canceling within Discord.Net can leave an RTP header without its payload.
        await output!.WriteAsync(packet, 0, packet.Length, CancellationToken.None);
    }

    public void Dispose()
    {
        output?.Dispose();
        playbackGate.Dispose();
    }
}

internal static class DiscordVoicePcm
{
    // Discord.Net emits decoded 20 ms frames of 48 kHz, signed 16-bit stereo PCM.
    internal const int StereoBytes = 960 * 4;

    internal static short[] Downmix(ReadOnlySpan<byte> source)
    {
        if (source.Length != StereoBytes) throw new ArgumentException("Expected 20 ms stereo.", nameof(source));
        var samples = new short[320];
        for (int i = 0; i < samples.Length; i++)
        {
            int sum = 0;
            for (int offset = i * 12; offset < i * 12 + 12; offset += 2)
                sum += BinaryPrimitives.ReadInt16LittleEndian(source[offset..]);
            samples[i] = (short)(sum / 6);
        }
        return samples;
    }

    internal static void Stereo(ReadOnlySpan<short> source, Span<byte> target)
    {
        if (source.Length != 960 || target.Length != StereoBytes)
            throw new ArgumentException("Expected 20 ms at 48 kHz.");
        for (int i = 0; i < source.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(target[(4 * i)..], source[i]);
            BinaryPrimitives.WriteInt16LittleEndian(target[(4 * i + 2)..], source[i]);
        }
    }
}
