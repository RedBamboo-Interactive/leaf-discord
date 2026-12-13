using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Discord;
using Discord.Audio;
using Discord.WebSocket;

namespace Leaf.Plugins.LeafDiscord;

internal sealed record DiscordVoiceDestination(
    string GuildId, string Server, string? IconUrl, string ChannelId, string Channel, string? Unavailable);

internal sealed record DiscordVoiceSpeaker(string Key, string Name, string Username, string AvatarUrl);
internal sealed record DiscordVoiceInput(DiscordVoiceSpeaker Speaker, long Sequence, TimeSpan Time, short[] Samples);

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
            using var audience = new DiscordVoiceAudience();
            Task Moved(SocketUser user, SocketVoiceState before, SocketVoiceState after)
            {
                if (!user.IsBot && (before.VoiceChannel?.Id == channelId) != (after.VoiceChannel?.Id == channelId))
                    audience.Changed();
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
                    var connection = new DiscordVoiceConnection(channel, audio, audience);
                    connection.CheckRoom();
                    // Discord.Net drops undecryptable packets before AudioInStream. Its log
                    // event identifies a speaker, but not a guild. Never guess between calls.
                    Task Observe(LogMessage message)
                    {
                        if (DiscordVoiceReceiveHealth.MissingKeySpeaker(message) is { } id
                            && occupied.Count == 1 && channel.Guild.GetUser(id) is { IsBot: false } user
                            && user.VoiceChannel?.Id == channelId)
                            connection.Reception.MissingKey();
                        return Task.CompletedTask;
                    }
                    client.Log += Observe;
                    try { await use(connection, lifetime.Token); }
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

// A turn which began one-on-one stays eligible only while the same person is alone.
// Even a brief join invalidates pending recognition, replies and playback.
internal sealed class DiscordVoiceAudience : IDisposable
{
    private readonly object gate = new();
    private CancellationTokenSource? solo;

    internal CancellationToken? ForSpeaker(ulong speaker, Func<IEnumerable<ulong>> humans)
    {
        lock (gate)
        {
            if (!humans().SequenceEqual([speaker])) return null;
            return (solo ??= new()).Token;
        }
    }

    internal void Changed()
    {
        CancellationTokenSource? previous;
        lock (gate) { previous = solo; solo = null; }
        using (previous) previous?.Cancel();
    }

    public void Dispose() => Changed();
}

internal interface IDiscordVoiceConnection
{
    ulong Account(string speakerKey);
    CancellationToken? SoloSpeaker(string speakerKey);
    IAsyncEnumerable<DiscordVoiceInput> ReadAsync(Func<bool> paused, CancellationToken ct);
    Task PlayAsync(IAsyncEnumerable<short[]> monoFrames, CancellationToken ct);
}

internal sealed class DiscordVoiceConnection(SocketVoiceChannel channel, IAudioClient audio,
    DiscordVoiceAudience audience) : IDiscordVoiceConnection
{
    internal DiscordVoiceReceiveHealth Reception { get; } = new();
    private readonly Dictionary<ulong, DiscordVoiceSpeaker> speakers = new();
    private readonly ConcurrentDictionary<string, ulong> accounts = new(StringComparer.Ordinal);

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

    private DiscordVoiceSpeaker? Resolve(ulong id)
    {
        var member = channel.Guild.GetUser(id);
        if (member is null || !CanReceive(id, channel.Guild.CurrentUser.Id, member.IsBot, member.VoiceChannel?.Id, channel.Id))
            return null;
        if (speakers.TryGetValue(id, out var existing)) return existing;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var duplicate = channel.ConnectedUsers.Any(other => other.Id != member.Id &&
            string.Equals(other.DisplayName, member.DisplayName, StringComparison.OrdinalIgnoreCase));
        var name = duplicate ? $"{member.DisplayName} (@{member.Username})" : member.DisplayName;
        var speaker = new DiscordVoiceSpeaker(key, name, member.Username,
            member.GetDisplayAvatarUrl(size: 64) ?? member.GetDefaultAvatarUrl());
        speakers.Add(id, speaker);
        accounts[key] = id;
        return speaker;
    }

    // Count members, including silent or muted listeners. Active audio streams are insufficient.
    public CancellationToken? SoloSpeaker(string speakerKey) => audience.ForSpeaker(Account(speakerKey),
        () => channel.ConnectedUsers.Where(user => !user.IsBot).Select(user => user.Id));

    // Account ids never travel with the PCM.
    public ulong Account(string speakerKey) => accounts[speakerKey];

    // A DAVE rekey can replace AudioInStream without changing the member. Use the live
    // stream map on each tick, including streams created before ConnectAsync returned.
    public async IAsyncEnumerable<DiscordVoiceInput> ReadAsync(
        Func<bool> paused, [EnumeratorCancellation] CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var active = new Dictionary<ulong, (DiscordVoiceSpeaker Speaker, long Last)>();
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
            var silent = paused();
            var streams = audio.GetStreams();
            var decoded = false;
            foreach (var (id, stream) in streams)
            {
                // Keep only a small jitter buffer. Always drain unknown users and bots.
                var member = silent ? null : Resolve(id);
                var discard = member == null ? stream.AvailableFrames : stream.AvailableFrames - 4;
                while (discard-- > 0 && stream.TryReadFrame(ct, out _)) { }
                if (member == null || !stream.TryReadFrame(ct, out var frame) || frame.Missed
                    || frame.Payload is not { Length: DiscordVoicePcm.StereoBytes }) continue;
                decoded = true;
                active[id] = (member, tick);
                yield return new(member, tick, now, DiscordVoicePcm.Downmix(frame.Payload));
            }
            Reception.Check(now, silent || decoded);
            foreach (var (id, state) in active.ToArray())
            {
                if (silent || tick - state.Last > 75) active.Remove(id);
                else if (state.Last != tick)
                    yield return new(state.Speaker, tick, now, new short[320]);
            }
        }
    }

    public async Task PlayAsync(IAsyncEnumerable<short[]> monoFrames, CancellationToken ct)
    {
        CheckRoom();
        using var output = audio.CreatePCMStream(AudioApplication.Voice, bufferMillis: 100);
        await audio.SetSpeakingAsync(true);
        try
        {
            var bytes = new byte[DiscordVoicePcm.StereoBytes];
            await foreach (var frame in monoFrames.WithCancellation(ct))
            {
                ct.ThrowIfCancellationRequested();
                CheckRoom();
                DiscordVoicePcm.Stereo(frame, bytes);
                await output.WriteAsync(bytes, 0, bytes.Length, ct);
            }
            await output.FlushAsync(ct);
        }
        finally { await audio.SetSpeakingAsync(false); }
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
