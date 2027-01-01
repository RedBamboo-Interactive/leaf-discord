using System.Net;
using System.Text.Json.Nodes;
using Leaf.Plugins.LeafDiscord;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

/// <summary>
/// On 2026-12-31 a retired model failed every turn of 25 conversations. Nobody who wrote got a
/// word back, and nobody told the owner.
/// </summary>
public sealed class DiscordUnansweredTests
{
    private const string ApplicationId = "100000000000000001";
    private const string Owner = "28a07bf5-3a37-47d4-a9ab-bdc09221d547";
    private const string RefusedModel =
        "Error running remote compact task: The 'gpt-5.6-sol' model is not supported when using Codex with a ChatGPT account.";
    private const string French =
        "Pardon, je n'ai pas réussi à répondre. Le problème vient de mon côté, pas de ton message.";
    private const string English =
        "Sorry, I couldn't answer. The problem is on my side, not with your message.";

    [Fact]
    public async Task A_failed_turn_tells_the_person_once_and_the_owner_who_waits_and_why()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Merendar");

        await h.AskAsync(dm, "1001", "Merendar", "Salut, tu peux regarder le portail avec moi ?");
        h.Fail(dm, RefusedModel);
        Assert.True(await h.ReconcileAsync(dm));

        Assert.Equal([French], await h.PostedAsync(dm));
        var line = Assert.Single(h.OwnerLines);
        Assert.Contains("Merendar (direct message)", line);
        Assert.Contains("The 'gpt-5.6-sol' model is not supported", line);

        // The outage lasts: a second message fails too, and every later sweep reads it again.
        h.Clock.Advance(TimeSpan.FromMinutes(20));
        await h.AskAsync(dm, "1002", "Merendar", "Tu es là ?");
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);
        await h.ReconcileAsync(dm);

        Assert.Equal([French], await h.PostedAsync(dm));
        Assert.Single(h.OwnerLines);
    }

    [Fact]
    public async Task The_notice_carries_nothing_about_the_cause()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");

        await h.AskAsync(dm, "1001", "Juju", "hello, can you help me with this?");
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        Assert.Equal(English, Assert.Single(await h.PostedAsync(dm)));
    }

    [Fact]
    public async Task An_answer_ends_the_outage_and_the_next_one_is_said_again()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");
        await h.AskAsync(dm, "1001", "Juju", "hello, what is this?");
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        await h.AskAsync(dm, "1002", "Juju", "and now?");
        h.Answer(dm, "Now it works.");
        await h.ReconcileAsync(dm);
        Assert.Null((await h.ReadAsync(dm)).Unanswered);

        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.AskAsync(dm, "1003", "Juju", "what about that?");
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        Assert.Equal(2, (await h.PostedAsync(dm)).Count(text => text == English));
        Assert.Equal(2, h.OwnerLines.Count);
    }

    [Theory]
    [InlineData("completed", null)]
    [InlineData("interrupted", null)]
    [InlineData("stopped", "user_stopped")]
    [InlineData("stopped", "idle_timeout")]
    public async Task A_turn_that_did_not_fail_stays_quiet(string outcome, string? stopReason)
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");

        await h.AskAsync(dm, "1001", "Juju", "hello");
        h.End(dm, outcome, stopReason: stopReason);
        Assert.True(await h.ReconcileAsync(dm));

        Assert.Empty(await h.PostedAsync(dm));
        Assert.Empty(h.OwnerLines);
        Assert.Null((await h.ReadAsync(dm)).Unanswered);
    }

    [Fact]
    public async Task A_deliberate_no_reply_stays_quiet_even_if_a_later_turn_fails()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");

        await h.AskAsync(dm, "1001", "Juju", "never mind");
        h.Write(dm, "<discord-no-reply/>");
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        Assert.Empty(await h.PostedAsync(dm));
        Assert.Empty(h.OwnerLines);
    }

    [Fact]
    public async Task A_reply_held_for_review_stays_quiet_when_its_rewrite_fails()
    {
        var h = await Harness.CreateAsync(_ => new UntrustedContentVerdict("high", ["private_data"], "Withhold.", true, UntrustedContentIsolation.Unknown));
        var dm = await h.BindingAsync("dm", "Juju");

        await h.AskAsync(dm, "1001", "Juju", "where does he live?");
        h.Write(dm, "He lives at 14 rue des Lilas.");
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        Assert.DoesNotContain(English, await h.PostedAsync(dm));
        Assert.Empty(h.OwnerLines);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_turn_a_private_discussion_leads_stays_quiet(bool ledBeforeTheMessage)
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Merendar");
        Task LeadAsync() => h.Coordinator.Leads.ClaimAsync(dm, "2cc00179", Owner, "nova",
            TimeSpan.FromHours(1), h.Clock.GetUtcNow());

        if (ledBeforeTheMessage) await LeadAsync();
        await h.AskAsync(dm, "1001", "Merendar", "hello");
        if (!ledBeforeTheMessage) await LeadAsync();
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        Assert.Empty(await h.PostedAsync(dm));
        Assert.Empty(h.OwnerLines);
    }

    [Fact]
    public async Task A_turn_taken_under_a_lead_stays_quiet_after_the_lead_ended()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Merendar");
        await h.Coordinator.Leads.ClaimAsync(dm, "2cc00179", Owner, "nova",
            TimeSpan.FromHours(1), h.Clock.GetUtcNow());
        await h.AskAsync(dm, "1001", "Merendar", "hello");

        h.Clock.Advance(TimeSpan.FromHours(2));
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        Assert.Empty(await h.PostedAsync(dm));
        Assert.Empty(h.OwnerLines);
    }

    [Theory]
    [InlineData(false, false, false, 0)]
    [InlineData(true, false, false, 1)]
    [InlineData(false, true, false, 1)]
    [InlineData(false, false, true, 1)]
    public async Task In_a_channel_only_someone_who_spoke_to_the_Agent_is_told(
        bool mentioned, bool repliesToBot, bool openInvitation, int notices)
    {
        var h = await Harness.CreateAsync();
        var channel = await h.BindingAsync("guild_channel", "general");

        await h.AskAsync(channel, "1001", "Juju", "what do you think of this?",
            new DiscordAddressing(mentioned, repliesToBot, openInvitation, null));
        h.Fail(channel, RefusedModel);
        await h.ReconcileAsync(channel);

        Assert.Equal(notices, (await h.PostedAsync(channel)).Count);
        Assert.Equal(notices, h.OwnerLines.Count);
    }

    [Fact]
    public async Task Another_Agents_envoy_is_told_nothing()
    {
        var h = await Harness.CreateAsync();
        var channel = await h.BindingAsync("guild_channel", "agents");

        await h.AskAsync(channel, "1001", "Sibylle", "what do you think of this?",
            new DiscordAddressing(true, false, false, null), new JsonObject { ["envoy_id"] = "sibylle" });
        h.Fail(channel, RefusedModel);
        await h.ReconcileAsync(channel);

        Assert.Empty(await h.PostedAsync(channel));
    }

    [Fact]
    public async Task A_failure_from_before_the_message_was_followed_is_never_said()
    {
        // What the first start of this build finds: yesterday's failed turns, and nothing recorded.
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Merendar");
        h.Fail(dm, RefusedModel);

        Assert.True(await h.ReconcileAsync(dm));

        Assert.Empty(await h.PostedAsync(dm));
        Assert.Empty(h.OwnerLines);
    }

    [Fact]
    public async Task A_turn_RedCompute_has_not_closed_yet_is_asked_about_again()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");
        h.Fail(dm, RefusedModel);
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        await h.AskAsync(dm, "1001", "Juju", "hello, are you there?");

        // The last recorded turn is still the one before this message.
        Assert.False(await h.ReconcileAsync(dm));
        Assert.Empty(await h.PostedAsync(dm));

        h.Fail(dm, RefusedModel);
        Assert.True(await h.ReconcileAsync(dm));
        Assert.Single(await h.PostedAsync(dm));
    }

    [Fact]
    public async Task A_RedCompute_that_cannot_say_leaves_the_message_followed()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");
        await h.AskAsync(dm, "1001", "Juju", "hello");

        h.Compute.Status = HttpStatusCode.ServiceUnavailable;
        Assert.False(await h.ReconcileAsync(dm));
        h.Compute.Status = HttpStatusCode.OK;
        h.Fail(dm, RefusedModel);
        Assert.True(await h.ReconcileAsync(dm));

        Assert.Single(await h.PostedAsync(dm));
    }

    [Theory]
    [InlineData(null, "maintenance_restart")]
    [InlineData(null, "orphaned_on_restart")]
    [InlineData("stopped", "process_exited:1")]
    public async Task A_turn_nobody_stopped_but_that_was_cut_off_is_a_failure(string? outcome, string stopReason)
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");

        await h.AskAsync(dm, "1001", "Juju", "hello");
        h.End(dm, outcome, stopReason: stopReason);
        await h.ReconcileAsync(dm);

        Assert.Equal(English, Assert.Single(await h.PostedAsync(dm)));
        Assert.Single(h.OwnerLines);
    }

    [Fact]
    public async Task Many_conversations_with_one_cause_are_a_few_lines_for_the_owner()
    {
        var h = await Harness.CreateAsync();
        for (var i = 0; i < 12; i++)
        {
            var dm = await h.BindingAsync("dm", $"Person{i}");
            await h.AskAsync(dm, $"10{i:00}", $"Person{i}", "hello");
            h.Fail(dm, $"Request req_011CiQoFxUqYJHem6TZtLy{i:00} failed: the model is gone.");
            await h.ReconcileAsync(dm);
            Assert.Single(await h.PostedAsync(dm));
            h.Clock.Advance(TimeSpan.FromSeconds(30));
        }

        Assert.Equal(3, h.OwnerLines.Count);
        Assert.Contains("3 conversations", h.OwnerLines[1]);
        Assert.Contains("10 conversations", h.OwnerLines[2]);
        Assert.Contains("and 5 more", h.OwnerLines[2]);

        var other = await h.BindingAsync("dm", "Other");
        await h.AskAsync(other, "1099", "Other", "hello");
        h.Fail(other, "This content was flagged for possible cybersecurity risk.");
        await h.ReconcileAsync(other);
        Assert.Equal(4, h.OwnerLines.Count);
        Assert.Contains("Other (direct message)", h.OwnerLines[3]);
    }

    [Fact]
    public async Task A_stop_before_the_outage_is_marked_told_doubles_nothing()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");
        await h.AskAsync(dm, "1001", "Juju", "hello");
        h.Fail(dm, RefusedModel);
        await h.ReconcileAsync(dm);

        var told = (await h.ReadAsync(dm)).Unanswered!;
        await h.Bindings.SetUnansweredAsync(dm, told with { Failure = told.Failure! with { Told = false } });
        await h.ReconcileAsync(dm);

        Assert.Single(await h.PostedAsync(dm));
        Assert.Single(h.OwnerLines);
    }

    [Fact]
    public async Task A_message_that_cannot_reach_the_session_is_said_once_and_answered_later()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Merendar");

        await h.Coordinator.ReportFailedAdmissionAsync(dm, "1001", "Merendar",
            "tu es là ? je peux te montrer le portail", "RedCompute refused (503)");
        await h.Coordinator.ReportFailedAdmissionAsync(dm, "1002", "Merendar", "allo ?", "RedCompute refused (503)");
        Assert.Equal([French], await h.PostedAsync(dm));
        Assert.Contains("RedCompute refused (503)", Assert.Single(h.OwnerLines));

        await h.AskAsync(dm, "1001", "Merendar", "tu es là ?");
        h.Answer(dm, "Oui !");
        await h.ReconcileAsync(dm);
        Assert.Null((await h.ReadAsync(dm)).Unanswered);
    }

    [Fact]
    public async Task A_clear_forgets_who_was_waiting()
    {
        var h = await Harness.CreateAsync();
        var dm = await h.BindingAsync("dm", "Juju");
        await h.AskAsync(dm, "1001", "Juju", "hello");

        var cleared = await h.Coordinator.ClearAsync(dm, "clear-1");

        Assert.Null(cleared.Unanswered);
    }

    [Theory]
    [InlineData("fr", "ok", "tu peux regarder ça ?")]
    [InlineData("en", "ok", "can you look at this?")]
    [InlineData("de", "ok", "kannst du mir bitte helfen?")]
    [InlineData("en", "👍", "Grimvalor")]
    [InlineData("fr", "Merci, c'est bon pour moi", "can you look at this? and what is that?")]
    public void The_notice_follows_the_language_people_write(string language, params string[] newestFirst)
        => Assert.Equal(language, DiscordUnansweredNotices.Language(newestFirst));

    private sealed class Harness
    {
        private long sequence;
        private int turns;
        private int conversations;

        public required MemoryEntityStore Entities { get; init; }
        public required DiscordBindingStore Bindings { get; init; }
        public required DiscordDeliveryStore Deliveries { get; init; }
        public required DiscordConversationCoordinator Coordinator { get; init; }
        public required Provider Sessions { get; init; }
        public required TurnGateway Compute { get; init; }
        public required ManualClock Clock { get; init; }
        public required LiveBus Live { get; init; }
        public IReadOnlyList<string> OwnerLines => Live.Lines;

        public static async Task<Harness> CreateAsync(
            Func<UntrustedContentReviewRequest, UntrustedContentVerdict>? decide = null)
        {
            var entities = new MemoryEntityStore();
            await entities.UpsertBySlugAsync("quality-mode", "deep-codex", "Deep (Codex)", new JsonObject
            {
                ["provider"] = "codex-default", ["quality_tier"] = "deep",
                ["model"] = "gpt-6.2-sol", ["effort"] = "high",
            });
            await entities.UpsertBySlugAsync("agent", "nova", "Nova", new JsonObject());
            var configurations = new DiscordBotConfigurationStore(new LeafDiscordConfigStore(entities));
            await configurations.CreateAsync(new LeafDiscordConfigUpdate(ApplicationId, new string('a', 64),
                null, false, false, [], [], 10 * 1024 * 1024, "nova", "deep-codex"), ownerUserId: Owner);
            var bindings = new DiscordBindingStore(entities);
            var deliveries = new DiscordDeliveryStore(entities);
            var clock = new ManualClock();
            var provider = new Provider();
            var compute = new TurnGateway();
            var live = new LiveBus();
            var notifier = new DiscordUnansweredNotifier(live, bindings, new DiscordAgentResolver(entities),
                NullLogger<DiscordUnansweredNotifier>.Instance);
            live.Project = notifier.ProjectAsync;
            return new Harness
            {
                Entities = entities, Bindings = bindings, Deliveries = deliveries, Sessions = provider,
                Compute = compute, Clock = clock, Live = live,
                Coordinator = new DiscordConversationCoordinator(
                    bindings, deliveries, configurations, new DiscordBehaviorStore(entities),
                    new DiscordRuntimeOptionsResolver(entities),
                    new DiscordUserIdentityResolver(entities, NullLogger<DiscordUserIdentityResolver>.Instance),
                    compute, [provider], new PromptInjectionDetector(), new DiscordEgressGuard(),
                    new DiscordTypingLeases(), NullLogger<DiscordConversationCoordinator>.Instance,
                    new Sentinel(decide ?? (_ => new("low", [], "", true, UntrustedContentIsolation.Unknown))), clock,
                    unansweredNotifier: notifier),
            };
        }

        public async Task<DiscordBinding> BindingAsync(string kind, string name)
            => await Coordinator.EnsureReadyAsync(await Bindings.CreateAsync(new CreateDiscordBinding(
                ApplicationId, $"3234567890123{++conversations:00000}", kind,
                kind == "dm" ? null : "223456789012345678", null, "nova", Owner,
                "nova-discord-external", "participate", name)));

        public async Task<DiscordBinding> ReadAsync(DiscordBinding binding)
            => await Bindings.GetAsync(binding.EntityId) ?? throw new InvalidOperationException();

        public async Task AskAsync(DiscordBinding binding, string messageId, string person, string content,
            DiscordAddressing? addressing = null, JsonObject? relayContext = null)
        {
            Assert.NotNull(await Coordinator.SubmitAsync(await ReadAsync(binding), messageId,
                new ExternalRequestor($"7{messageId}", person), content,
                relayContext: relayContext, addressing: addressing));
            Add(binding, "user", content, $"uid-{messageId}");
        }

        public void Write(DiscordBinding binding, string text)
            => Add(binding, "assistant", text, $"reply-{sequence + 1}");

        public void Answer(DiscordBinding binding, string text)
        {
            Write(binding, text);
            End(binding, "completed");
        }

        public void Fail(DiscordBinding binding, string error)
        {
            Sessions.Messages(binding.SessionId!).Add(new ExternalConversationMessage(
                new ExternalConversationCursor("epoch-1", ++sequence), $"error-{sequence}",
                "assistant", "error", error, Clock.GetUtcNow()));
            End(binding, "failed", error);
        }

        /// <summary>The shape GET /ai-session/sessions/{id} answers with.</summary>
        public void End(DiscordBinding binding, string? outcome, string? error = null, string? stopReason = null)
            => Compute.Sessions[binding.SessionId!] = new JsonObject
            {
                ["session"] = new JsonObject
                {
                    ["status"] = "Idle",
                    ["stopReason"] = stopReason,
                    ["lastTurn"] = new JsonObject
                    {
                        ["turnId"] = $"turn-{++turns}",
                        ["outcome"] = outcome,
                        ["endedAt"] = Clock.GetUtcNow().ToString("O"),
                        ["error"] = error,
                        ["transient"] = false,
                        ["errorKind"] = error is null ? null : "other",
                    },
                },
            };

        public async Task<bool> ReconcileAsync(DiscordBinding binding)
            => await Coordinator.ReconcileAsync(await ReadAsync(binding));

        /// <summary>The bridge's own lines waiting to be posted in this conversation.</summary>
        public async Task<IReadOnlyList<string>> PostedAsync(DiscordBinding binding)
            => (await Deliveries.PendingOutboundAsync(binding.BindingId))
                .Where(row => row.ReviewExempt == DiscordDeliveryStore.BridgeNoticeExemption)
                .Select(row => row.Payload!["content"]!.GetValue<string>()).ToArray();

        private void Add(DiscordBinding binding, string role, string content, string uid)
            => Sessions.Messages(binding.SessionId!).Add(new ExternalConversationMessage(
                new ExternalConversationCursor("epoch-1", ++sequence), uid, role, "text", content,
                Clock.GetUtcNow()));
    }

    private sealed class Provider : IExternalAgentConversationProvider
    {
        private readonly Dictionary<string, List<ExternalConversationMessage>> sessions = [];
        public string ProviderId => "test";
        public bool CanHandle(string agentSlugOrId) => agentSlugOrId == "nova";

        public List<ExternalConversationMessage> Messages(string sessionId)
            => sessions.TryGetValue(sessionId, out var messages) ? messages : sessions[sessionId] = [];

        public Task<ExternalConversationHandle> OpenAsync(
            ExternalConversationOpenRequest request, CancellationToken ct = default)
            => Task.FromResult(new ExternalConversationHandle(ProviderId, request.BindingId, request.Generation,
                $"conversation-{request.BindingId}-{request.Generation}",
                $"session-{request.Scope.ConversationId}-{request.Generation}"));

        public Task<ExternalConversationAdmission> SendAsync(
            ExternalConversationHandle handle, ExternalConversationInput input, CancellationToken ct = default)
            => Task.FromResult(new ExternalConversationAdmission($"uid-{input.RequestId}", "delivered"));

        public Task<ExternalConversationPage> ReadSettledAsync(
            ExternalConversationHandle handle, ExternalConversationCursor? after = null,
            int limit = 100, CancellationToken ct = default)
        {
            var messages = Messages(handle.SessionId)
                .Where(message => after is null || message.Cursor.Sequence > after.Sequence).ToList();
            return Task.FromResult(new ExternalConversationPage(
                messages, messages.Count == 0 ? after : messages[^1].Cursor, IsQuiescent: true));
        }

        public IDisposable SubscribeSettled(Func<ExternalConversationSettled, CancellationToken, Task> handler)
            => new Nothing();
    }

    private sealed class TurnGateway : IComputeGateway
    {
        public Dictionary<string, JsonObject> Sessions { get; } = [];
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, ComputeProvenance? provenance = null, CancellationToken ct = default)
        {
            var path = request.RequestUri!.OriginalString;
            if (request.Method != HttpMethod.Get)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            Assert.NotNull(provenance);
            var id = path["/ai-session/sessions/".Length..path.IndexOf('?')];
            var body = Sessions.GetValueOrDefault(id)
                ?? new JsonObject { ["session"] = new JsonObject { ["status"] = "Idle" } };
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(body.ToJsonString()) });
        }
    }

    /// <summary>The kernel bus with Nova's LIVE behind it: one row per idempotency key.</summary>
    private sealed class LiveBus : IPluginEvents
    {
        private readonly HashSet<string> keys = [];
        public List<string> Lines { get; } = [];
        public Func<PluginEvent, CancellationToken, Task<PluginLiveEventProjection?>>? Project { get; set; }

        public async Task PublishAsync(string eventType, JsonObject payload, CancellationToken ct = default)
        {
            Assert.Equal("leaf-discord.unanswered", eventType);
            Assert.Equal(["binding_entity_id"], payload.Select(item => item.Key));
            var line = await Project!(new PluginEvent(eventType, "leaf-discord", payload, DateTimeOffset.UtcNow), ct);
            if (line is null) return;
            Assert.Equal(Owner, line.Recipient?.OwnerUserId);
            Assert.InRange(line.Content.Length, 1, 2048);
            Assert.InRange(line.IdempotencyKey!.Length, 1, 200);
            if (keys.Add(line.IdempotencyKey!)) Lines.Add(line.Content);
        }

        public IDisposable Subscribe(string eventType, Func<PluginEvent, Task> handler) => new Nothing();
    }

    private sealed class Sentinel(Func<UntrustedContentReviewRequest, UntrustedContentVerdict> decide)
        : IUntrustedContentReview
    {
        public Task<UntrustedContentReviewResult> ReviewAsync(
            UntrustedContentReviewRequest request, CancellationToken ct = default)
            => Task.FromResult(new UntrustedContentReviewResult(decide(request), null, [],
                new UntrustedContentScreening(0, [], [], request.Content, []), "job-1", "trace-1")
            {
                Direction = request.Direction,
            });

        public UntrustedContentScreening Screen(string content,
            UntrustedContentFormat format = UntrustedContentFormat.Text, string? ownerDisplayName = null)
            => new(0, [], [], content, []);
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private sealed class Nothing : IDisposable { public void Dispose() { } }
}
