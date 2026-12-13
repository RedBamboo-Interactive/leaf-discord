using System.Buffers.Binary;
using Discord;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

public sealed class DiscordVoiceTransportTests
{
    [Fact]
    public void Voice_needs_no_presence_or_member_access()
    {
        var socket = DiscordBotService.CreateSocketConfig("off", voiceEnabled: true);
        Assert.True(socket.GatewayIntents.HasFlag(GatewayIntents.GuildVoiceStates));
        Assert.False(socket.GatewayIntents.HasFlag(GatewayIntents.GuildPresences));
        Assert.False(socket.GatewayIntents.HasFlag(GatewayIntents.GuildMembers));
        Assert.False(socket.AlwaysDownloadUsers);
        Assert.True(socket.EnableVoiceDaveEncryption);
    }

    [Theory]
    [InlineData(true, true, true, 0, 3, false, false, true)]
    [InlineData(true, true, true, 3, 3, false, false, false)]
    [InlineData(true, true, true, 3, 3, true, false, true)]
    [InlineData(true, true, true, 4, 3, false, true, false)]
    [InlineData(false, true, true, 4, 0, true, false, false)]
    [InlineData(true, false, true, 4, 0, true, false, false)]
    [InlineData(true, true, false, 4, 0, true, false, false)]
    public void Check_permissions_occupancy_and_room_capacity(bool connect, bool speak, bool vad,
        int limit, int count, bool move, bool busy, bool allowed)
        => Assert.Equal(allowed,
            DiscordVoiceTransport.Unavailable(connect, speak, vad, limit, count, move, busy) == null);

    [Fact]
    public void Solo_requires_the_exact_member_and_a_brief_join_cancels_existing_playback()
    {
        using var room = new DiscordVoiceAudience();
        Assert.Null(room.ForSpeaker(7, () => []));
        Assert.Null(room.ForSpeaker(7, () => [8]));
        Assert.Null(room.ForSpeaker(7, () => [7, 8]));
        var solo = Assert.IsType<CancellationToken>(room.ForSpeaker(7, () => [7]));
        using var playback = CancellationTokenSource.CreateLinkedTokenSource(solo);
        Assert.False(playback.IsCancellationRequested);
        room.Changed();
        Assert.True(playback.IsCancellationRequested);
        var later = Assert.IsType<CancellationToken>(room.ForSpeaker(7, () => [7]));
        Assert.False(later.IsCancellationRequested);
        Assert.NotEqual(solo, later);
    }

    [Fact]
    public void Receive_only_confirmed_humans_in_the_selected_room()
    {
        Assert.True(DiscordVoiceConnection.CanReceive(7, 9, false, 2, 2));
        Assert.False(DiscordVoiceConnection.CanReceive(9, 9, false, 2, 2));
        Assert.False(DiscordVoiceConnection.CanReceive(7, 9, true, 2, 2));
        Assert.False(DiscordVoiceConnection.CanReceive(7, 9, null, 2, 2));
        Assert.False(DiscordVoiceConnection.CanReceive(7, 9, false, null, 2));
        Assert.False(DiscordVoiceConnection.CanReceive(7, 9, false, 3, 2));
    }

    [Theory]
    [InlineData(short.MaxValue)]
    [InlineData(short.MinValue)]
    [InlineData(0)]
    public void Twenty_ms_roundtrip_preserves_amplitude_and_frame_length(short amplitude)
    {
        var target = new byte[3840];
        DiscordVoicePcm.Stereo(Enumerable.Repeat(amplitude, 960).ToArray(), target);
        Assert.Equal(amplitude, BinaryPrimitives.ReadInt16LittleEndian(target.AsSpan(3836)));
        Assert.Equal(amplitude, BinaryPrimitives.ReadInt16LittleEndian(target.AsSpan(3838)));
        var mono = DiscordVoicePcm.Downmix(target);
        Assert.Equal(320, mono.Length);
        Assert.All(mono, sample => Assert.Equal(amplitude, sample));
    }

    [Fact]
    public void Downmix_averages_stereo_without_crossing_frame_boundaries()
    {
        var frame = new byte[3840];
        BinaryPrimitives.WriteInt16LittleEndian(frame, 6000);
        BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(10), 6000);
        BinaryPrimitives.WriteInt16LittleEndian(frame.AsSpan(12), -6000);
        var samples = DiscordVoicePcm.Downmix(frame);
        Assert.Equal(2000, samples[0]);
        Assert.Equal(-1000, samples[1]);
        Assert.Throws<ArgumentException>(() => DiscordVoicePcm.Downmix(new byte[2048]));
        Assert.Throws<ArgumentException>(() => DiscordVoicePcm.Stereo(new short[959], frame));
    }
}
