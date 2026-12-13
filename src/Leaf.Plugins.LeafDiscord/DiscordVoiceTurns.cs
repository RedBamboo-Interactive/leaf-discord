using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Leaf.Plugins.LeafDiscord;

internal sealed record DiscordVoiceUtterance(string Id, DiscordVoiceSpeaker Speaker, byte[] Audio, bool Final,
    int Version = 0, CancellationToken? Solo = null);

internal sealed class DiscordVoiceTurns(Func<string, CancellationToken?>? soloSpeaker = null)
{
    private sealed class Segment(CancellationToken? solo)
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly CancellationToken? Solo = solo;
        public readonly MemoryStream Audio = new();
        public int Voiced;
        public int Quiet;
        public int Frames;
    }

    private readonly Dictionary<string, Segment> segments = new(StringComparer.Ordinal);

    internal static bool Addressed(string text, string agent)
        => !string.IsNullOrWhiteSpace(agent) && Regex.IsMatch(text,
            @"^\s*(?:(?:hey|hi|hello|salut|bonjour|dis|coucou|ok)[\s,!.]+)?" + Regex.Escape(agent.Trim()) + @"(?=\W|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    // Discord already suppresses idle streams. Measure the remaining PCM separately
    // for each speaker and finish against the silent ticks supplied by the receiver.
    internal static bool Voiced(ReadOnlySpan<short> samples)
    {
        long energy = 0;
        foreach (var sample in samples) energy += (long)sample * sample;
        return samples.Length > 0 && energy >= 180L * 180 * samples.Length;
    }

    internal DiscordVoiceUtterance? Feed(DiscordVoiceInput input)
    {
        var key = input.Speaker.Key;
        var voiced = Voiced(input.Samples);
        if (!segments.TryGetValue(key, out var part))
        {
            if (!voiced || segments.Count >= 12) return null;
            segments[key] = part = new(soloSpeaker?.Invoke(key));
        }
        part.Audio.Write(MemoryMarshal.AsBytes(input.Samples.AsSpan()));
        part.Frames++;
        if (voiced) { part.Voiced++; part.Quiet = 0; }
        else part.Quiet++;
        var final = part.Quiet >= 25 || part.Frames >= 1250;
        if (final) segments.Remove(key);
        if (part.Voiced < 12 || !final && part.Frames % 100 != 0) return null;
        return new(part.Id, input.Speaker, part.Audio.ToArray(), final, Solo: part.Solo);
    }
}
