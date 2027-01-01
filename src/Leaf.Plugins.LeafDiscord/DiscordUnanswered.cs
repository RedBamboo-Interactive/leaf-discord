using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Leaf.Sdk.Services;

namespace Leaf.Plugins.LeafDiscord;

/// <summary>
/// The newest message of a binding whose author is waiting for an answer, kept on the binding from
/// its admission until the session has answered, or chosen not to. Chatter nobody addressed to the
/// Agent is never recorded: a failure there leaves no one waiting.
/// </summary>
/// <remarks>
/// On 2026-12-31 a retired model failed every turn of 25 conversations. The bridge only ever posts
/// what the session wrote, so the people writing saw silence and the owner heard nothing.
/// </remarks>
internal sealed record DiscordUnanswered(
    string MessageId, string MessageUid, string Person, DateTimeOffset AskedAt)
{
    /// <summary>A message older than this is no longer followed.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>The open outage of this conversation. It outlives the message that met it: later
    /// messages that fail too belong to it, until one is answered.</summary>
    public DiscordAnswerFailure? Failure { get; init; }

    /// <summary>
    /// Whether the author of a message expects an answer from this Agent: a direct message, a
    /// mention, a reply to it or an open invitation, written by a person. Another Agent's envoy
    /// is told nothing.
    /// </summary>
    public static bool Expected(string bindingKind, JsonObject? addressing, JsonObject? relayContext)
        => relayContext is null
           && (bindingKind == "dm"
               || addressing is not null
               && (JsonRead.Bool(addressing, "mentioned") || JsonRead.Bool(addressing, "replies_to_bot")
                   || JsonRead.Bool(addressing, "open_invitation")));

    public JsonObject ToJson() => new()
    {
        ["message_id"] = MessageId,
        ["message_uid"] = MessageUid,
        ["person"] = Person,
        ["asked_at"] = AskedAt.ToString("O"),
        ["failure"] = Failure?.ToJson(),
    };

    public static DiscordUnanswered? FromJson(JsonNode? node)
        => node is JsonObject data
           && JsonRead.String(data, "message_id") is { } messageId
           && Time(data, "asked_at") is { } askedAt
            ? new DiscordUnanswered(messageId, JsonRead.String(data, "message_uid") ?? "",
                JsonRead.String(data, "person") ?? "Someone", askedAt)
            {
                Failure = DiscordAnswerFailure.FromJson(data["failure"]),
            }
            : null;

    internal static DateTimeOffset? Time(JsonObject data, string key)
        => DateTimeOffset.TryParse(JsonRead.String(data, key), CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind, out var value) ? value : null;
}

/// <summary>Why a conversation has had no answer, since when, and who is waiting.</summary>
/// <param name="TurnId">The newest turn that failed, or <see cref="AdmissionTurn"/>.</param>
/// <param name="Kind">RedCompute's error kind, or one of this type's own.</param>
/// <param name="Error">The provider's own words. Only ever shown to the owner.</param>
internal sealed record DiscordAnswerFailure(
    string TurnId, string Kind, string? Error, DateTimeOffset Since, IReadOnlyList<string> Waiting)
{
    /// <summary>The message never reached the session; its delivery keeps being retried.</summary>
    public const string AdmissionTurn = "admission";
    public const string AdmissionKind = "admission";
    public const string RestartKind = "restart";
    public const string StoppedKind = "stopped";
    private const string OtherKind = "other";
    private const int MaxWaiting = 10;

    /// <summary>The person and the owner have been told about this outage.</summary>
    public bool Told { get; init; }

    /// <summary>How many times the session was asked again for the answer it owes.</summary>
    public int Retries { get; init; }

    /// <summary>When to ask again. Null while an attempt runs, and when no more are due.</summary>
    public DateTimeOffset? RetryAt { get; init; }

    /// <summary>An attempt was admitted and its turn has not ended yet.</summary>
    public bool RetrySent { get; init; }

    /// <summary>When an attempt could not be handed to the session, the wait before the same one again.</summary>
    public static readonly TimeSpan HandoverRetry = TimeSpan.FromMinutes(5);

    private static readonly int[] Delays = [2, 5, 15, 30, 60, 120, 240, 480];

    /// <summary>
    /// A cut or a passing provider error usually heals within a minute: the first attempt then comes
    /// before anyone is told. An unknown error (a refused request, say) would most likely repeat, so
    /// it gets two attempts, and a message that never reached the session has its own durable retry.
    /// </summary>
    public bool HealsQuickly => Kind is RestartKind or "transient";

    public DiscordAnswerFailure Scheduled(DateTimeOffset now)
    {
        TimeSpan? delay = Kind switch
        {
            AdmissionKind => null,
            OtherKind when Retries < 2 => TimeSpan.FromMinutes(Retries == 0 ? 5 : 60),
            OtherKind => null,
            _ when Retries == 0 && HealsQuickly => TimeSpan.FromMinutes(1),
            _ when Retries < Delays.Length => TimeSpan.FromMinutes(Delays[Retries]),
            _ => null,
        };
        return this with { RetrySent = false, RetryAt = now + delay };
    }

    public DiscordAnswerFailure With(string person)
        => Waiting.Contains(person, StringComparer.Ordinal) || Waiting.Count >= MaxWaiting
            ? this
            : this with { Waiting = [.. Waiting, person] };

    /// <summary>The same outage met by a newer message, which is asked about from the start.</summary>
    public DiscordAnswerFailure MetBy(string person)
        => With(person) with { Retries = 0, RetryAt = null, RetrySent = false };

    /// <summary>The same for every conversation that fails for the same reason.</summary>
    public string Cause
        => Kind != OtherKind
            ? Kind
            : $"{OtherKind}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                DiscordTurnFailures.WithoutIdentifiers(Reason))))[..16]}";

    /// <summary>One bounded sentence for the owner.</summary>
    public string Reason => Kind switch
    {
        RestartKind => "a restart cut the turn off",
        _ when DiscordTurnFailures.Statement(Error) is { } statement => statement,
        AdmissionKind => "the message could not reach the session",
        _ => "the session stopped without giving a reason",
    };

    public JsonObject ToJson() => new()
    {
        ["turn_id"] = TurnId,
        ["kind"] = Kind,
        ["error"] = Error,
        ["since"] = Since.ToString("O"),
        ["waiting"] = new JsonArray(Waiting.Select(name => (JsonNode?)name).ToArray()),
        ["told"] = Told,
        ["retries"] = Retries,
        ["retry_at"] = RetryAt?.ToString("O"),
        ["retry_sent"] = RetrySent,
    };

    public static DiscordAnswerFailure? FromJson(JsonNode? node)
        => node is JsonObject data
           && JsonRead.String(data, "turn_id") is { } turnId
           && DiscordUnanswered.Time(data, "since") is { } since
            ? new DiscordAnswerFailure(turnId, JsonRead.String(data, "kind") ?? OtherKind,
                JsonRead.String(data, "error"), since,
                (data["waiting"] as JsonArray)?.OfType<JsonValue>()
                    .Select(item => item.TryGetValue<string>(out var name) ? name : null)
                    .OfType<string>().ToArray() ?? [])
            {
                Told = JsonRead.Bool(data, "told"),
                Retries = data["retries"] is JsonValue retries && retries.TryGetValue<int>(out var count) ? count : 0,
                RetryAt = DiscordUnanswered.Time(data, "retry_at"),
                RetrySent = JsonRead.Bool(data, "retry_sent"),
            }
            : null;
}

/// <summary>A session's most recent turn as RedCompute recorded it.</summary>
internal sealed record DiscordSessionTurn(
    string TurnId, string? Outcome, DateTimeOffset? EndedAt, string? Error, string? ErrorKind,
    string? StopReason);

internal static partial class DiscordTurnFailures
{
    public static DiscordSessionTurn? Read(JsonNode? sessionDetail)
    {
        if (sessionDetail?["session"] is not JsonObject session
            || session["lastTurn"] is not JsonObject turn
            || JsonRead.String(turn, "turnId") is not { } turnId)
            return null;
        return new DiscordSessionTurn(turnId, JsonRead.String(turn, "outcome"),
            DiscordUnanswered.Time(turn, "endedAt"), JsonRead.String(turn, "error"),
            JsonRead.String(turn, "errorKind"), JsonRead.String(session, "stopReason"));
    }

    /// <summary>
    /// What kind of failure ended a turn, or null when it did not fail. RedCompute records a turn
    /// someone stopped as interrupted or stopped, which is not a failure. A turn that a restart or
    /// a dead provider process cut off has no such outcome, only the session's stop reason.
    /// </summary>
    public static string? Kind(DiscordSessionTurn turn) => turn.Outcome switch
    {
        "failed" => turn.ErrorKind ?? "other",
        null or "stopped" => turn.StopReason switch
        {
            "maintenance_restart" or "orphaned_on_restart" => DiscordAnswerFailure.RestartKind,
            "usage_limit" => "usage_limit",
            "authentication_failed" => "authentication",
            { } reason when reason.StartsWith("process_exited", StringComparison.Ordinal)
                || reason.StartsWith("resume_failed", StringComparison.Ordinal)
                || reason == "provider_session_missing" => DiscordAnswerFailure.StoppedKind,
            _ => null,
        },
        _ => null,
    };

    /// <summary>The provider's first sentence, on one bounded line.</summary>
    public static string? Statement(string? error)
    {
        var flat = Whitespace().Replace(error ?? "", " ").Trim();
        if (flat.Length == 0) return null;
        var first = FirstSentence().Match(flat);
        var statement = first.Success && first.Length >= 16 ? first.Value : flat;
        return statement.Length <= 200 ? statement : statement[..199] + "…";
    }

    /// <summary>Request and trace IDs differ per failure and would split one cause into many.</summary>
    public static string WithoutIdentifiers(string statement)
        => Identifier().Replace(statement.ToLowerInvariant(), "#");

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^.*?[.!?](?=\s|$)")]
    private static partial Regex FirstSentence();

    [GeneratedRegex(@"\b(?=[a-z0-9_-]*\d)[a-z0-9_-]{12,}\b")]
    private static partial Regex Identifier();
}

/// <summary>
/// The one line a person reads when their message got no answer. It is fixed text, so it can be
/// written while every model is down, and it says nothing about the cause.
/// </summary>
internal static class DiscordUnansweredNotices
{
    private static readonly IReadOnlyDictionary<string, string> Texts = new Dictionary<string, string>
    {
        ["en"] = "Sorry, I couldn't answer. The problem is on my side, not with your message.",
        ["fr"] = "Pardon, je n'ai pas réussi à répondre. Le problème vient de mon côté, pas de ton message.",
        ["de"] = "Ich konnte leider nicht antworten. Das Problem liegt bei mir, nicht an deiner Nachricht.",
    };

    // Common words that belong to one of the three languages only.
    private static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> Words =
        new Dictionary<string, IReadOnlySet<string>>
        {
            ["en"] = Set("the is are you and to of it this that what can i not with for have do does hello hi hey thanks please how my your but from would could should there when where why just yes"),
            ["fr"] = Set("je tu il elle est pas les une que qui pour dans avec ça mais où oui non bonjour bonsoir salut merci peux fait sur et le la au j c n qu quoi comment ton ta mon ma tes mes nous vous suis sont plus bien quand pourquoi quel quelle"),
            ["de"] = Set("der das ich ist nicht und ein eine einen mit für auf wie kannst hallo danke bitte mir dich mich wir ihr sie auch noch aber oder wenn warum wo ja nein von zu im den dem sind haben"),
        };

    /// <summary>The notice in the conversation's language.</summary>
    public static string Text(IEnumerable<string> newestFirst) => Texts[Language(newestFirst)];

    /// <summary>
    /// The language people write here, read from the newest messages back until one language is
    /// clearly ahead. English when nothing settles it.
    /// </summary>
    public static string Language(IEnumerable<string> newestFirst)
    {
        var scores = Words.Keys.ToDictionary(language => language, _ => 0, StringComparer.Ordinal);
        foreach (var text in newestFirst.Take(20))
        {
            foreach (var word in Split(text))
                foreach (var (language, words) in Words)
                    if (words.Contains(word)) scores[language]++;
            var ranked = scores.Values.OrderDescending().ToArray();
            if (ranked[0] - ranked[1] >= 2) break;
        }
        var best = scores.MaxBy(item => item.Value);
        return best.Value == 0 || scores.Count(item => item.Value == best.Value) > 1 ? "en" : best.Key;
    }

    private static IEnumerable<string> Split(string text)
    {
        var word = new StringBuilder();
        foreach (var c in text.Length <= 2_000 ? text : text[..2_000])
        {
            if (char.IsLetter(c))
            {
                word.Append(char.ToLowerInvariant(c));
                continue;
            }
            if (word.Length > 0) yield return word.ToString();
            word.Clear();
        }
        if (word.Length > 0) yield return word.ToString();
    }

    private static IReadOnlySet<string> Set(string words)
        => words.Split(' ').ToHashSet(StringComparer.Ordinal);
}
