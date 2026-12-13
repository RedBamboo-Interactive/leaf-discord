using Discord;

namespace Leaf.Plugins.LeafDiscord;

internal sealed class DiscordVoiceDecryptionException : Exception;

/// <summary>Detect a failed key exchange without treating a silent room or a brief rekey as an error.</summary>
internal sealed class DiscordVoiceReceiveHealth
{
    private int pending;
    private int failures;
    private TimeSpan? first;

    internal static ulong? MissingKeySpeaker(LogMessage message)
    {
        const string prefix = "Dave decrypt stream ";
        return message.Severity == LogSeverity.Warning
            && message.Source?.StartsWith(prefix, StringComparison.Ordinal) == true
            && message.Message?.EndsWith(": MissingKeyRatchet", StringComparison.Ordinal) == true
            && ulong.TryParse(message.Source.AsSpan(prefix.Length), out var id) ? id : null;
    }

    // Discord.Net's log handler runs independently of the frame reader.
    internal void MissingKey() => Interlocked.Increment(ref pending);

    internal void Check(TimeSpan now, bool pausedOrDecoded)
    {
        var lost = Interlocked.Exchange(ref pending, 0);
        if (!pausedOrDecoded)
        {
            if (lost > 0) first ??= now;
            failures += lost;
            // Allow a key transition to settle. Forty lost 20 ms packets with
            // no recovered audio over three seconds warrants a visible failure.
            if (first is null || now - first.Value < TimeSpan.FromSeconds(3)) return;
            if (failures >= 40) throw new DiscordVoiceDecryptionException();
        }
        failures = 0;
        first = null;
    }
}
