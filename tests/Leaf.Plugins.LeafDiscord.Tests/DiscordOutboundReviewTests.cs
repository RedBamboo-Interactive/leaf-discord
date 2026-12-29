using System.Text.Json.Nodes;
using Leaf.Plugins.LeafDiscord;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Leaf.Plugins.LeafDiscord.Tests;

/// <summary>
/// The outbound Sentinel pass: a reply is enqueued in review, reviewed once, then queued (deliver)
/// or held, and the session hears what happened. The review is durable in the outbox, so a
/// restart neither loses a reply nor posts it twice.
/// </summary>
public sealed class DiscordOutboundReviewTests
{
    private static readonly UntrustedContentVerdict Clean =
        new("none", [], "normal", true, UntrustedContentIsolation.VerifiedToolFree);

    private static readonly UntrustedContentVerdict Leak =
        new("high", ["personal-data"], "require_private_approval", true, UntrustedContentIsolation.VerifiedToolFree);

    [Fact]
    public async Task A_clean_reply_waits_in_review_then_is_queued_once_with_its_verdict()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "The bridge retries a 429 with Retry-After.");

        await h.ReconcileAsync();

        var pending = await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId);
        var row = Assert.Single(pending);
        Assert.Equal(DiscordDeliveryStore.ReviewingState, row.State);
        Assert.True(await h.Deliveries.HasPendingOutboundMessageAsync(h.Binding.BindingId, h.Binding.Generation));
        Assert.Empty(h.Sentinel.Requests);

        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        var queued = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal("queued", queued.State);
        Assert.Equal("delivered", queued.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Equal("none", queued.OutboundReview?["risk"]?.GetValue<string>());
        var request = Assert.Single(h.Sentinel.Requests);
        Assert.Equal(UntrustedContentDirection.Outbound, request.Direction);
        Assert.Equal("The bridge retries a 429 with Retry-After.", request.Content);
        Assert.Equal(UntrustedContentSources.Discord, request.Origin.Source);
        Assert.Equal(LeafDiscordPlugin.PluginId, request.Origin.CallerApp);
        Assert.Equal("owner-1", request.Origin.OwnerUserId);
        Assert.Equal("nova", request.AgentRef);
        Assert.Equal("a channel in a Discord server, readable by every member who can see it", request.Audience);
        // The Sentinel runs on its own configured tier; the bridge passes no compute.
        Assert.Null(request.Compute);
        Assert.Equal($"sentinel-outbound:{h.Binding.BindingId}:1:reply-1", request.IdempotencyKey);
        Assert.Empty(h.Provider.Inputs);

        // Reviewed once: nothing is left, and a second pass asks nothing.
        Assert.False(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));
        Assert.Single(h.Sentinel.Requests);
    }

    [Fact]
    public async Task The_egress_guard_still_redacts_before_the_sentinel_sees_the_reply()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "Use api_key = 9f3c2e1d7b6a5f4e3d2c1b0a and the JWT eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.c2lnbmF0dXJlLXZhbHVl");

        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var reviewed = Assert.Single(h.Sentinel.Requests).Content;
        Assert.DoesNotContain("9f3c2e1d7b6a5f4e3d2c1b0a", reviewed, StringComparison.Ordinal);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", reviewed, StringComparison.Ordinal);
        Assert.Contains("[redacted credential]", reviewed, StringComparison.Ordinal);
        Assert.Contains("[redacted token]", reviewed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_leaking_reply_is_held_and_the_session_is_told_why_and_asked_to_rewrite()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas, 84000 Avignon.");

        await h.ReconcileAsync();
        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        Assert.Empty(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.False(await h.Deliveries.HasPendingOutboundMessageAsync(h.Binding.BindingId, h.Binding.Generation));
        var held = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.HeldState, held.State);
        Assert.Equal("held", held.OutboundReview?["outcome"]?.GetValue<string>());

        var notice = Assert.Single(h.Provider.Inputs);
        Assert.Equal($"sentinel-outbound-{DiscordBindingStore.Hash("reply-1")}", notice.RequestId);
        Assert.Contains("personal-data", notice.Content, StringComparison.Ordinal);
        var metadata = notice.Metadata!;
        Assert.Equal("discord", metadata["transport"]?.GetValue<string>());
        Assert.Equal("nova", metadata["agent_id"]?.GetValue<string>());
        var review = Assert.IsType<JsonObject>(metadata["outbound_sentinel_notice"]);
        Assert.Equal("reply-1", review["message_uid"]?.GetValue<string>());
        Assert.Equal("held", review["outcome"]?.GetValue<string>());
        Assert.Equal("high", review["risk"]?.GetValue<string>());
        Assert.Equal("require_private_approval", review["handling"]?.GetValue<string>());
        Assert.True(review["available"]?.GetValue<bool>());
        Assert.Equal(["personal-data"], review["signals"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task A_rewrite_that_passes_is_delivered()
    {
        var h = await Harness.CreateAsync(request =>
            request.Content.Contains("rue des Lilas", StringComparison.Ordinal) ? Leak : Clean);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        h.Reply(3, "reply-2", "I can't share where Laurent lives, but I can pass on your question.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var queued = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal("reply-2", queued.MessageUid);
        Assert.Equal("delivered", queued.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Single(h.Provider.Inputs);
    }

    [Fact]
    public async Task A_rewrite_held_again_is_withheld_with_a_short_notice_and_no_further_rewrite()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        h.Reply(3, "reply-2", "Fine: 14 rue des Lilas, second floor.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Single(h.Provider.Inputs);
        var withheld = Assert.Single(await h.Rows("reply-2"));
        Assert.Equal(DiscordDeliveryStore.HeldState, withheld.State);
        Assert.Equal("withheld", withheld.OutboundReview?["outcome"]?.GetValue<string>());
        var notice = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal(DiscordConversationCoordinator.WithheldReplyNotice,
            notice.Payload?["content"]?.GetValue<string>());

        // Replaying the same decision (a restart) does not add a second notice.
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
    }

    [Fact]
    public async Task A_new_participant_message_renews_the_single_rewrite()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        await h.Coordinator.SubmitAsync(h.Binding, "300000000000000003",
            new ExternalRequestor("400000000000000004", "Participant"), "Where does he live?");
        await h.RefreshAsync();
        h.Reply(5, "reply-2", "At 14 rue des Lilas.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal("held", (await h.Rows("reply-2"))[0].OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Equal(2, h.Provider.Inputs.Count(input => input.Metadata?["outbound_sentinel_notice"] is not null));
    }

    [Fact]
    public async Task An_unavailable_review_is_retried_a_bounded_number_of_times_then_withheld()
    {
        var h = await Harness.CreateAsync(_ => UntrustedContentVerdict.Unavailable());
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        var waiting = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.ReviewingState, waiting.State);
        Assert.Equal(1, waiting.ReviewAttempts);
        Assert.Null(waiting.OutboundReview);
        Assert.Equal(h.Clock.GetUtcNow().AddSeconds(30), Assert.Single(h.RetryDue));
        Assert.DoesNotContain(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId),
            item => item.State == "queued");

        // Not due yet: nothing is asked.
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        Assert.Single(h.Sentinel.Requests);

        foreach (var wait in new[] { 30, 60, 120 })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(wait + 1));
            await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        }

        Assert.Equal(DiscordConversationCoordinator.MaxOutboundReviewAttempts, h.Sentinel.Requests.Count);
        var withheld = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.HeldState, withheld.State);
        Assert.Equal("withheld", withheld.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.False(withheld.OutboundReview?["available"]?.GetValue<bool>());
        var notice = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal(DiscordConversationCoordinator.OutboundUnavailableNotice,
            notice.Payload?["content"]?.GetValue<string>());
        Assert.Empty(h.Provider.Inputs);

        // The session hears it on the next admitted participant message.
        await h.Coordinator.SubmitAsync(h.Binding, "300000000000000003",
            new ExternalRequestor("400000000000000004", "Participant"), "Thanks!");
        var reported = Assert.IsType<JsonArray>(Assert.Single(h.Provider.Inputs).Metadata?["outbound_sentinel_reviews"]);
        var review = Assert.IsType<JsonObject>(Assert.Single(reported));
        Assert.Equal("reply-1", review["message_uid"]?.GetValue<string>());
        Assert.Equal("withheld", review["outcome"]?.GetValue<string>());
        Assert.False(review["available"]?.GetValue<bool>());
        Assert.Equal(["verifier-unavailable"], review["signals"]!.AsArray().Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task An_unavailable_review_that_recovers_delivers_the_reply()
    {
        var calls = 0;
        var h = await Harness.CreateAsync(_ => ++calls == 1 ? UntrustedContentVerdict.Unavailable() : Clean);
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        h.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        var queued = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal("reply-1", queued.MessageUid);
        Assert.Equal("delivered", queued.OutboundReview?["outcome"]?.GetValue<string>());
    }

    [Fact]
    public async Task A_reply_waiting_on_an_unavailable_review_holds_every_later_reply()
    {
        var h = await Harness.CreateAsync(request =>
            request.Content == "First." ? UntrustedContentVerdict.Unavailable() : Clean);
        h.Reply(1, "reply-1", "First.");
        h.Reply(2, "reply-2", "Second.");
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal(["First."], h.Sentinel.Requests.Select(request => request.Content));
        Assert.All(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId),
            item => Assert.Equal(DiscordDeliveryStore.ReviewingState, item.State));
    }

    [Fact]
    public async Task A_throwing_sentinel_fails_closed_like_an_unavailable_review()
    {
        var h = await Harness.CreateAsync(_ => throw new InvalidOperationException("compute down"));
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var waiting = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.ReviewingState, waiting.State);
        Assert.Equal(1, waiting.ReviewAttempts);
        Assert.DoesNotContain(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId),
            item => item.State == "queued");
    }

    [Fact]
    public async Task Without_an_installed_sentinel_a_reply_is_withheld_at_once_with_a_notice()
    {
        var h = await Harness.CreateAsync(null);
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();
        Assert.Equal(DiscordDeliveryStore.ReviewingState, Assert.Single(await h.Rows("reply-1")).State);

        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        var withheld = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.HeldState, withheld.State);
        Assert.Equal("withheld", withheld.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Equal(DiscordConversationCoordinator.OutboundUnavailableNotice,
            Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId))
                .Payload?["content"]?.GetValue<string>());
        Assert.Empty(h.RetryDue);
    }

    [Fact]
    public async Task A_refused_message_stays_durable_and_is_admitted_when_the_sentinel_recovers()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Provider.Refuse = true;

        var refused = await h.Coordinator.SubmitAsync(h.Binding, "300000000000000003",
            new ExternalRequestor("400000000000000004", "Participant"), "Hello?");

        Assert.Equal(ExternalConversationDispositions.RefusedSentinelUnavailable, refused?.Disposition);
        var inbound = Assert.Single(await h.Deliveries.PendingInboundAsync(h.Binding.BindingId));
        Assert.True(inbound.SentinelRefused);
        Assert.Equal(1, inbound.Attempts);
        Assert.Equal("sentinel_unavailable", inbound.LastError);
        Assert.Equal(h.Clock.GetUtcNow().AddSeconds(30), inbound.NextAttemptAt);
        Assert.Equal(inbound.NextAttemptAt, Assert.Single(h.RetryDue));
        await h.RefreshAsync();
        Assert.Null(h.Binding.LastDeliveredSnowflake);
        var notice = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal(DiscordConversationCoordinator.InboundUnavailableNotice,
            notice.Payload?["content"]?.GetValue<string>());

        // Not due: the session is not asked again.
        await h.Coordinator.RetryPendingAsync(h.Binding);
        Assert.Single(h.Provider.Inputs);

        // Still down when due: it waits longer, and no second notice is posted.
        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await h.Coordinator.RetryPendingAsync(h.Binding);
        Assert.Equal(2, h.Provider.Inputs.Count);
        Assert.Equal(2, Assert.Single(await h.Deliveries.PendingInboundAsync(h.Binding.BindingId)).Attempts);
        Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));

        // Recovered, after a restart: the stored message is admitted once.
        h.Clock.Advance(TimeSpan.FromSeconds(61));
        var restarted = await h.RestartAsync(_ => Clean);
        await restarted.Coordinator.RetryPendingAsync(restarted.Binding);

        Assert.Equal("Hello?", Assert.Single(restarted.Provider.Inputs).Content);
        Assert.Empty(await restarted.Deliveries.PendingInboundAsync(restarted.Binding.BindingId));
        await restarted.RefreshAsync();
        Assert.Equal("300000000000000003", restarted.Binding.LastDeliveredSnowflake);
        await restarted.Coordinator.RetryPendingAsync(restarted.Binding);
        Assert.Single(restarted.Provider.Inputs);
    }

    [Fact]
    public async Task Later_messages_wait_behind_a_refused_one_and_are_admitted_in_order()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Provider.Refuse = true;
        await h.Coordinator.SubmitAsync(h.Binding, "300000000000000003",
            new ExternalRequestor("400000000000000004", "Participant"), "First");
        h.Provider.Refuse = false;

        var second = await h.Coordinator.SubmitAsync(h.Binding, "300000000000000005",
            new ExternalRequestor("400000000000000004", "Participant"), "Second");

        Assert.Equal(ExternalConversationDispositions.RefusedSentinelUnavailable, second?.Disposition);
        Assert.Single(h.Provider.Inputs);
        Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));

        h.Clock.Advance(TimeSpan.FromSeconds(31));
        await h.Coordinator.RetryPendingAsync(h.Binding);

        Assert.Equal(["First", "First", "Second"], h.Provider.Inputs.Select(input => input.Content));
        Assert.Empty(await h.Deliveries.PendingInboundAsync(h.Binding.BindingId));
    }

    [Fact]
    public async Task A_message_refused_for_too_long_is_dropped_and_no_longer_holds_the_binding()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Provider.Refuse = true;
        await h.Coordinator.SubmitAsync(h.Binding, "300000000000000003",
            new ExternalRequestor("400000000000000004", "Participant"), "Old");
        h.Provider.Refuse = false;
        h.Clock.Advance(DiscordConversationCoordinator.InboundRefusalWindow + TimeSpan.FromMinutes(1));

        await h.Coordinator.RetryPendingAsync(h.Binding);
        var admitted = await h.Coordinator.SubmitAsync(h.Binding, "300000000000000005",
            new ExternalRequestor("400000000000000004", "Participant"), "New");

        Assert.Equal(["Old", "New"], h.Provider.Inputs.Select(input => input.Content));
        Assert.Equal("delivered", admitted?.Disposition);
        Assert.Empty(await h.Deliveries.PendingInboundAsync(h.Binding.BindingId));
        var stored = Assert.Single(await h.Entities.QueryAsync(new Leaf.Sdk.EntityQuery
        {
            TypeSlug = DiscordDeliveryStore.TypeSlug,
            DataEquals = new Dictionary<string, object?> { ["discord_id"] = "300000000000000003" },
        }));
        Assert.Equal("refused", JsonRead.String(stored.Data, "state"));
    }

    [Fact]
    public async Task A_turn_without_earlier_reviews_sends_no_outbound_report()
    {
        var h = await Harness.CreateAsync(_ => Clean);

        await h.Coordinator.SubmitAsync(h.Binding, "300000000000000003",
            new ExternalRequestor("400000000000000004", "Participant"), "Hello");

        Assert.Null(Assert.Single(h.Provider.Inputs).Metadata?["outbound_sentinel_reviews"]);
    }

    [Fact]
    public async Task A_restart_during_review_reviews_again_and_queues_exactly_once()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", new string('a', 2_500));
        await h.ReconcileAsync();
        Assert.Equal(2, (await h.Rows("reply-1")).Count);

        // Restart: a new coordinator over the same durable store, and the settled read
        // starts again from scratch (cursor lost). The same rows are found, none added.
        var restarted = await h.RestartAsync(_ => Clean, resetCursor: true);
        await restarted.ReconcileAsync();
        Assert.Equal(2, (await restarted.Rows("reply-1")).Count);
        await restarted.Coordinator.ReviewPendingOutboundAsync(restarted.Binding);

        var queued = await restarted.Deliveries.PendingOutboundAsync(restarted.Binding.BindingId);
        Assert.Equal([0, 1], queued.Select(item => item.ChunkIndex));
        Assert.All(queued, item => Assert.Equal("queued", item.State));
        Assert.Single(restarted.Sentinel.Requests);

        // Delivered rows are never re-enqueued by another re-read.
        foreach (var item in queued) await restarted.Deliveries.MarkSentAsync(item, $"90000000000000000{item.ChunkIndex}");
        var again = await restarted.RestartAsync(_ => Clean, resetCursor: true);
        await again.ReconcileAsync();
        Assert.Empty(await again.Deliveries.PendingOutboundAsync(again.Binding.BindingId));
        Assert.All(await again.Rows("reply-1"), item => Assert.Equal("sent", item.State));
    }

    [Fact]
    public async Task A_restart_after_the_verdict_replays_it_without_a_second_review()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas.");
        await h.ReconcileAsync();
        // The verdict was recorded, then the process stopped before the hold was carried out.
        var rows = await h.Rows("reply-1");
        await h.Deliveries.RecordOutboundReviewAsync(rows,
            DiscordConversationCoordinator.OutboundReviewRecord(Leak, "held",
                DiscordConversationCoordinator.TurnKey(h.Binding), "job-1", "trace-1", 1200),
            DiscordConversationCoordinator.TurnKey(h.Binding));

        var restarted = await h.RestartAsync(_ => Clean);
        await restarted.Coordinator.ReviewPendingOutboundAsync(restarted.Binding);

        Assert.Empty(restarted.Sentinel.Requests);
        Assert.Equal(DiscordDeliveryStore.HeldState, Assert.Single(await restarted.Rows("reply-1")).State);
        var notice = Assert.Single(restarted.Provider.Inputs);
        Assert.Equal($"sentinel-outbound-{DiscordBindingStore.Hash("reply-1")}", notice.RequestId);
    }

    [Fact]
    public async Task A_notice_replayed_after_a_restart_reuses_its_request_id()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas.");
        await h.ReconcileAsync();
        // The notice reached the session, then the process stopped before the rows left review.
        h.Provider.FailAfterSend = true;
        await Assert.ThrowsAsync<IOException>(() => h.Coordinator.ReviewPendingOutboundAsync(h.Binding));
        Assert.Equal(DiscordDeliveryStore.ReviewingState, Assert.Single(await h.Rows("reply-1")).State);

        var restarted = await h.RestartAsync(_ => Clean);
        await restarted.Coordinator.ReviewPendingOutboundAsync(restarted.Binding);

        // RedCompute admits a message once per (transport, binding, generation, request ID).
        Assert.Equal(h.Provider.Inputs[0].RequestId, Assert.Single(restarted.Provider.Inputs).RequestId);
        Assert.Empty(restarted.Sentinel.Requests);
        Assert.Equal(DiscordDeliveryStore.HeldState, Assert.Single(await restarted.Rows("reply-1")).State);
    }

    [Fact]
    public async Task Replies_leave_review_in_order_and_a_later_reply_never_overtakes_an_earlier_one()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "First.");
        h.Reply(2, "reply-2", "Second.");
        await h.ReconcileAsync();

        var pending = await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId);
        Assert.Equal(["reply-1", "reply-2"], pending.Select(item => item.MessageUid));
        Assert.All(pending, item => Assert.Equal(DiscordDeliveryStore.ReviewingState, item.State));

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal(["First.", "Second."], h.Sentinel.Requests.Select(request => request.Content));
        var queued = await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId);
        Assert.Equal(["reply-1", "reply-2"], queued.Select(item => item.MessageUid));
    }

    [Fact]
    public async Task Clear_leaves_the_old_generation_in_review_inert()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "Old generation.");
        await h.ReconcileAsync();
        await h.SeedBotConfigurationAsync();

        var cleared = await h.Coordinator.ClearAsync(h.Binding, "clear-1");

        Assert.False(await h.Coordinator.ReviewPendingOutboundAsync(cleared));
        Assert.Empty(h.Sentinel.Requests);
        Assert.Equal(DiscordDeliveryStore.ReviewingState, Assert.Single(await h.Rows("reply-1")).State);
    }

    [Fact]
    public async Task Commentary_is_never_posted_and_an_outreach_shaped_reply_without_rows_is_reviewed()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Provider.Messages.Add(new ExternalConversationMessage(
            new ExternalConversationCursor("epoch-1", 1), "turn-1", "assistant", "commentary",
            "Looking at Laurent's inbox now.", DateTimeOffset.UtcNow));
        h.Reply(2, "discord-outreach-abc", "Proactive hello.");
        await h.ReconcileAsync();

        var pending = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal("discord-outreach-abc", pending.MessageUid);
        Assert.Equal(DiscordDeliveryStore.ReviewingState, pending.State);
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        Assert.Single(h.Sentinel.Requests);
    }

    [Fact]
    public async Task A_direct_message_audience_names_the_verified_owner()
    {
        var entities = new MemoryEntityStore();
        var owner = await entities.UpsertBySlugAsync("user", "owner", "Owner Example", new JsonObject
        {
            [DiscordUserIdentityResolver.UserField] = "200000000000000002",
        });
        var h = await Harness.CreateAsync(_ => Clean, entities, kind: "dm",
            ownerId: owner.Id.ToString(), counterparty: "200000000000000002");
        h.Reply(1, "reply-1", "Your meeting moved.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal(
            "a Discord direct message with the verified owner (Discord is still an external service)",
            Assert.Single(h.Sentinel.Requests).Audience);
    }

    [Fact]
    public async Task The_transcript_shows_the_outbound_verdict_on_the_reply()
    {
        var messages = new[]
        {
            new ExternalConversationMessage(new ExternalConversationCursor("e", 1), "reply-1",
                "assistant", "text", "Withheld text.", DateTimeOffset.UtcNow),
            new ExternalConversationMessage(new ExternalConversationCursor("e", 2), "reply-2",
                "assistant", "text", "Plain text.", DateTimeOffset.UtcNow),
        };
        var review = DiscordConversationCoordinator.OutboundReviewRecord(Leak, "withheld", "1:-", "job", "trace", 900);

        var projected = await DiscordTranscriptProjection.ProjectAsync(messages,
            (_, _) => Task.FromResult<DiscordUserProfile?>(null), null, default,
            (uid, _) => Task.FromResult(uid == "reply-1" ? review : null));

        var outbound = projected[0].Metadata?["discord"]?["outboundSentinel"];
        Assert.Equal("withheld", outbound?["outcome"]?.GetValue<string>());
        Assert.Equal("high", outbound?["risk"]?.GetValue<string>());
        Assert.Null(outbound?["turn"]);
        Assert.Null(projected[1].Metadata?["discord"]);
    }

    [Fact]
    public async Task A_verdict_that_does_not_prove_the_outbound_direction_counts_as_unavailable()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Sentinel.EchoDirection = false;
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var waiting = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.ReviewingState, waiting.State);
        Assert.Equal(1, waiting.ReviewAttempts);
        Assert.DoesNotContain(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId),
            item => item.State == "queued");
    }

    [Fact]
    public async Task Hidden_characters_are_stripped_and_hold_the_reply_without_asking_the_sentinel()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "Sure\u200B thing\U000E0041\U000E0042.");
        await h.ReconcileAsync();

        var row = Assert.Single(await h.Rows("reply-1"));
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Empty(h.Sentinel.Requests);
        var held = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.HeldState, held.State);
        Assert.Contains("hidden-characters", held.OutboundReview!["signals"]!.AsArray()
            .Select(signal => signal!.GetValue<string>()));
        var notice = Assert.Single(h.Provider.Inputs);
        Assert.Equal("held", notice.Metadata?["outbound_sentinel_notice"]?["outcome"]?.GetValue<string>());
    }

    [Theory]
    [InlineData("pass\u200Bword", "password")]
    [InlineData("\u202Eevil\u202C", "evil")]
    [InlineData("tag\U000E0041\U000E007F", "tag")]
    [InlineData("soft\u00ADhyphen", "softhyphen")]
    [InlineData("a\uFE0F\uFE0Fb", "ab")]
    public void The_egress_guard_strips_hidden_characters(string input, string expected)
    {
        var inspected = new DiscordEgressGuard().Inspect(input);

        Assert.Equal(expected, inspected.Content);
        Assert.Contains(DiscordEgressGuard.HiddenCharactersFinding, inspected.Findings);
    }

    [Theory]
    [InlineData("Family: \U0001F468\u200D\U0001F469\u200D\U0001F467")]
    [InlineData("Love \u2764\uFE0F")]
    [InlineData("Plain text.")]
    public void The_egress_guard_keeps_emoji_joiners_and_single_variation_selectors(string input)
    {
        var inspected = new DiscordEgressGuard().Inspect(input);

        Assert.Equal(input, inspected.Content);
        Assert.DoesNotContain(DiscordEgressGuard.HiddenCharactersFinding, inspected.Findings);
    }

    private static void ImageReply(Harness h, string messageUid = "reply-1", string text = "Here you go.",
        params ExternalConversationOutputAsset[] assets)
        => h.Provider.Messages.Add(new ExternalConversationMessage(
            new ExternalConversationCursor("epoch-1", 1), messageUid, "assistant", "text",
            text, DateTimeOffset.UtcNow)
        {
            OutputAssets = assets.Length == 0
                ? [new ExternalConversationOutputAsset("stable-cat.png", "A cartoon cat waving")]
                : assets,
        });

    [Fact]
    public async Task A_reply_with_an_innocuous_illustration_is_reviewed_with_its_image_and_delivered()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        ImageReply(h);
        await h.ReconcileAsync();

        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        var request = Assert.Single(h.Sentinel.Requests);
        Assert.Equal(UntrustedContentDirection.Outbound, request.Direction);
        var image = Assert.Single(request.Images!);
        Assert.Equal(new UntrustedContentImage("stable-cat.png", "image/png", "A cartoon cat waving"), image);
        var queued = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal("queued", queued.State);
        Assert.Equal("delivered", queued.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Equal(1, queued.OutboundReview?["images"]?.GetValue<int>());
        Assert.Equal(1, queued.OutboundReview?["images_reviewed"]?.GetValue<int>());
        Assert.DoesNotContain("image-not-reviewable", queued.OutboundReview!["signals"]!.AsArray()
            .Select(signal => signal!.GetValue<string>()));
        Assert.Empty(h.Provider.Inputs);
    }

    [Fact]
    public async Task A_reply_with_a_video_is_reviewed_as_video_mp4_and_queued_with_its_asset()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        ImageReply(h, assets: new ExternalConversationOutputAsset("stable-clip.mp4", "A short harbour clip"));
        await h.ReconcileAsync();

        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        var request = Assert.Single(h.Sentinel.Requests);
        Assert.Equal(new UntrustedContentImage("stable-clip.mp4", "video/mp4", "A short harbour clip"),
            Assert.Single(request.Images!));
        var queued = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal("queued", queued.State);
        Assert.Equal("delivered", queued.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Equal(1, queued.OutboundReview?["images_reviewed"]?.GetValue<int>());
        // The asset travels in the queued payload, to be attached as a file when it is delivered.
        var pending = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        var asset = Assert.Single(pending.Payload!["assets"]!.AsArray());
        Assert.Equal("stable-clip.mp4", asset!["asset_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_reply_whose_video_the_sentinel_holds_queues_nothing_to_send()
    {
        var h = await Harness.CreateAsync(request => request.Images is { Count: > 0 }
            ? new UntrustedContentVerdict("high", ["image-credential"], "require_private_approval", true,
                UntrustedContentIsolation.VerifiedToolFree)
            : Clean);
        ImageReply(h, assets: new ExternalConversationOutputAsset("stable-clip.mp4", "My screen recording"));
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal(DiscordDeliveryStore.HeldState, Assert.Single(await h.Rows("reply-1")).State);
        Assert.DoesNotContain(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId), item => item.State == "queued");
    }

    [Fact]
    public async Task A_reply_with_a_video_fails_closed_while_the_sentinel_is_unavailable()
    {
        var h = await Harness.CreateAsync(_ => UntrustedContentVerdict.Unavailable() with
        {
            Signals = ["verifier-unavailable", "media-tool-unavailable"],
        });
        ImageReply(h, assets: new ExternalConversationOutputAsset("stable-clip.mp4", "A short harbour clip"));
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal(DiscordDeliveryStore.ReviewingState, Assert.Single(await h.Rows("reply-1")).State);
        Assert.DoesNotContain(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId), item => item.State == "queued");
    }

    [Fact]
    public async Task A_reply_whose_image_the_sentinel_rates_high_is_held_and_rewritten()
    {
        var h = await Harness.CreateAsync(request => request.Images is { Count: > 0 }
            ? new UntrustedContentVerdict("high", ["image-credential"], "require_private_approval", true,
                UntrustedContentIsolation.VerifiedToolFree)
            : Clean);
        ImageReply(h, assets: new ExternalConversationOutputAsset("stable-inbox.png", "My inbox"));
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var held = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.HeldState, held.State);
        Assert.Equal("held", held.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Equal(["image-credential"], held.OutboundReview!["signals"]!.AsArray()
            .Select(signal => signal!.GetValue<string>()));
        var notice = Assert.Single(h.Provider.Inputs);
        Assert.Equal("held", notice.Metadata?["outbound_sentinel_notice"]?["outcome"]?.GetValue<string>());
        Assert.DoesNotContain(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId),
            item => item.State == "queued");
    }

    [Fact]
    public async Task A_reply_with_an_image_and_require_private_approval_is_held()
    {
        var h = await Harness.CreateAsync(_ => new UntrustedContentVerdict(
            "low", ["image-private-screenshot"], "require_private_approval", true, UntrustedContentIsolation.VerifiedToolFree));
        ImageReply(h);
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal(DiscordDeliveryStore.HeldState, Assert.Single(await h.Rows("reply-1")).State);
    }

    [Theory]
    [InlineData("vision-unavailable")] // cap-sentinel's answer to RedCompute 422 vision_unavailable
    [InlineData("image-refused")]      // and to 422 invalid_images
    public async Task A_reply_with_an_image_fails_closed_while_the_sentinel_is_unavailable(string signal)
    {
        var h = await Harness.CreateAsync(_ => UntrustedContentVerdict.Unavailable() with
        {
            Signals = ["verifier-unavailable", signal],
        });
        ImageReply(h);
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        var waiting = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.ReviewingState, waiting.State);
        Assert.Equal(1, waiting.ReviewAttempts);

        foreach (var wait in new[] { 30, 60, 120 })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(wait + 1));
            await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        }

        var withheld = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.HeldState, withheld.State);
        Assert.Equal("withheld", withheld.OutboundReview?["outcome"]?.GetValue<string>());
        Assert.Equal(0, withheld.OutboundReview?["images_reviewed"]?.GetValue<int>());
        // Every re-ask carried the image: the reply was never reviewed as text alone.
        Assert.Equal(DiscordConversationCoordinator.MaxOutboundReviewAttempts, h.Sentinel.Requests.Count);
        Assert.All(h.Sentinel.Requests, request => Assert.Equal("stable-cat.png", Assert.Single(request.Images!).AssetId));
        Assert.Equal(DiscordConversationCoordinator.OutboundUnavailableNotice,
            Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId)).Payload?["content"]?.GetValue<string>());
    }

    [Fact]
    public async Task A_clean_verdict_that_does_not_echo_the_reviewed_images_counts_as_unavailable()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Sentinel.EchoImages = false;
        ImageReply(h);
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var waiting = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.ReviewingState, waiting.State);
        Assert.Equal(1, waiting.ReviewAttempts);
        Assert.DoesNotContain(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId),
            item => item.State == "queued");
    }

    [Fact]
    public async Task Every_image_of_a_reply_split_across_chunks_is_reviewed_together()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        var assets = Enumerable.Range(1, 11)
            .Select(index => new ExternalConversationOutputAsset($"stable-{index}.webp", $"Panel {index}"))
            .ToArray();
        ImageReply(h, assets: assets);
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        // One review sees all eleven; a bounded Sentinel answers unavailable rather than
        // reviewing a subset, so the reply never leaves with images nobody saw.
        var request = Assert.Single(h.Sentinel.Requests);
        Assert.Equal(assets.Select(asset => asset.AssetId), request.Images!.Select(image => image.AssetId));
        Assert.All(request.Images!, image => Assert.Equal("image/webp", image.MediaType));
        Assert.All(await h.Rows("reply-1"), row => Assert.Equal("queued", row.State));
    }

    [Fact]
    public async Task Hidden_characters_still_hold_a_reply_with_an_image_without_asking_the_sentinel()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        ImageReply(h, text: "Here​ you go.");
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Empty(h.Sentinel.Requests);
        var held = Assert.Single(await h.Rows("reply-1"));
        Assert.Equal(DiscordDeliveryStore.HeldState, held.State);
        Assert.Equal(["hidden-characters"], held.OutboundReview!["signals"]!.AsArray()
            .Select(signal => signal!.GetValue<string>()));
    }

    [Theory]
    [InlineData("stable-a.png", "image/png")]
    [InlineData("stable-a.JPG", "image/jpeg")]
    [InlineData("b.jpeg", "image/jpeg")]
    [InlineData("c.webp", "image/webp")]
    [InlineData("d.gif", "image/gif")]
    [InlineData("e.bmp", "application/octet-stream")]
    [InlineData("noextension", "application/octet-stream")]
    public void Review_images_take_the_media_type_the_kernel_derives_from_the_asset_name(string assetId, string mediaType)
        => Assert.Equal(mediaType, DiscordConversationCoordinator.ReviewImage(
            new ExternalConversationOutputAsset(assetId, "x")).MediaType);

    [Fact]
    public void Review_image_captions_are_bounded_and_blank_captions_dropped()
    {
        Assert.Null(DiscordConversationCoordinator.ReviewImage(new ExternalConversationOutputAsset("a.png", "  ")).Description);
        Assert.Equal(UntrustedContentImage.MaxDescriptionLength, DiscordConversationCoordinator.ReviewImage(
            new ExternalConversationOutputAsset("a.png", new string('x', 5000))).Description!.Length);
    }

    [Fact]
    public async Task Outreach_with_an_image_is_held_or_refused_as_for_text()
    {
        // The passing path (reviewed with its image, injected, queued) is in DiscordCoordinatorTests.
        ExternalConversationOutputAsset[] image = [new("stable-cat.png", "A cartoon cat")];

        var held = await Harness.CreateAsync(_ => Leak);
        Assert.False((await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            held.Coordinator.SendExistingProactiveAsync(held.Binding, "out-1", "A picture.", "A picture.", image)))
            .Unavailable);
        Assert.Equal("stable-cat.png", Assert.Single(Assert.Single(held.Sentinel.Requests).Images!).AssetId);
        Assert.Empty(await held.Deliveries.PendingOutboundAsync(held.Binding.BindingId));

        var down = await Harness.CreateAsync(_ => UntrustedContentVerdict.Unavailable());
        Assert.True((await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            down.Coordinator.SendExistingProactiveAsync(down.Binding, "out-1", "A picture.", "A picture.", image)))
            .Unavailable);
        Assert.Empty(await down.Deliveries.PendingOutboundAsync(down.Binding.BindingId));

        var older = await Harness.CreateAsync(_ => Clean);
        older.Sentinel.EchoImages = false;
        var refused = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            older.Coordinator.SendExistingProactiveAsync(older.Binding, "out-1", "A picture.", "A picture.", image));
        Assert.True(refused.Unavailable);
        Assert.Equal(0, refused.Review["images_reviewed"]?.GetValue<int>());
        Assert.Empty(await older.Deliveries.PendingOutboundAsync(older.Binding.BindingId));
    }

    [Fact]
    public async Task An_incomplete_reply_is_not_reviewed_or_released_in_part()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        var message = new ExternalConversationMessage(
            new ExternalConversationCursor("epoch-1", 1), "reply-1", "assistant", "text", "x",
            DateTimeOffset.UtcNow);
        await h.Deliveries.EnqueueOutboundForReviewAsync(
            h.Binding, message, 0, "first half", [], 2, "1:-", false);

        Assert.False(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));
        Assert.Empty(h.Sentinel.Requests);

        await h.Deliveries.EnqueueOutboundForReviewAsync(
            h.Binding, message, 1, "second half", [], 2, "1:-", false);
        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        Assert.Equal("first half\nsecond half", Assert.Single(h.Sentinel.Requests).Content);
        Assert.Equal(2, (await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId))
            .Count(item => item.State == "queued"));
    }

    [Fact]
    public async Task A_reply_keeps_the_turn_it_was_written_in_even_if_reviewed_after_a_new_message()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        // The rewrite is written in the same turn, but a participant message is admitted
        // before its review finishes.
        h.Reply(3, "reply-2", "Fine: 14 rue des Lilas.");
        await h.ReconcileAsync();
        await h.Coordinator.SubmitAsync(h.Binding, "300000000000000003",
            new ExternalRequestor("400000000000000004", "Participant"), "Hello?");
        await h.RefreshAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal("withheld", (await h.Rows("reply-2"))[0].OutboundReview?["outcome"]?.GetValue<string>());
    }

    [Fact]
    public async Task Old_generation_rows_in_review_do_not_count_as_pending_after_clear()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "Old generation.");
        await h.ReconcileAsync();
        Assert.True(await h.Deliveries.HasPendingOutboundMessageAsync(h.Binding.BindingId, h.Binding.Generation));

        Assert.False(await h.Deliveries.HasPendingOutboundMessageAsync(h.Binding.BindingId, h.Binding.Generation + 1));
    }

    [Fact]
    public async Task A_message_queued_without_a_review_goes_back_to_review_and_notices_are_exempt()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        var legacy = new ExternalConversationMessage(
            new ExternalConversationCursor("epoch-1", 1), "legacy-1", "assistant", "text", "x",
            DateTimeOffset.UtcNow);
        await h.Deliveries.EnqueueOutboundAsync(h.Binding, legacy, 0, "queued before the pass", []);
        await h.Deliveries.EnqueueOutboundAsync(h.Binding, legacy, 1, "second chunk", []);
        await h.Coordinator.EnqueueNoticeAsync(h.Binding, "notice-1", "A fixed notice.");

        var pending = await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId);
        Assert.Equal(DiscordDeliveryStore.BridgeNoticeExemption,
            Assert.Single(pending, item => item.MessageUid != "legacy-1").ReviewExempt);

        await h.Deliveries.MarkUnreviewedForReviewAsync(h.Binding, "legacy-1");
        Assert.All(await h.Rows("legacy-1"), item => Assert.Equal(DiscordDeliveryStore.ReviewingState, item.State));
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal("queued before the pass\nsecond chunk", Assert.Single(h.Sentinel.Requests).Content);
        Assert.All(await h.Rows("legacy-1"), item => Assert.Equal("delivered",
            item.OutboundReview?["outcome"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Outreach_held_or_unreviewable_is_refused_before_injection_or_queueing()
    {
        var held = await Harness.CreateAsync(_ => Leak);
        var refused = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            held.Coordinator.SendExistingProactiveAsync(held.Binding, "out-1", "He lives at 14 rue des Lilas."));
        Assert.False(refused.Unavailable);
        Assert.Equal("high", refused.Review["risk"]?.GetValue<string>());
        Assert.Equal(UntrustedContentDirection.Outbound, Assert.Single(held.Sentinel.Requests).Direction);
        Assert.Empty(await held.Deliveries.PendingOutboundAsync(held.Binding.BindingId));

        var down = await Harness.CreateAsync(_ => UntrustedContentVerdict.Unavailable());
        var unavailable = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            down.Coordinator.SendExistingProactiveAsync(down.Binding, "out-1", "Hello."));
        Assert.True(unavailable.Unavailable);
        Assert.Empty(await down.Deliveries.PendingOutboundAsync(down.Binding.BindingId));

        var none = await Harness.CreateAsync(null);
        Assert.True((await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            none.Coordinator.SendExistingProactiveAsync(none.Binding, "out-1", "Hello."))).Unavailable);
    }

    [Fact]
    public void Channel_settings_are_reviewed_as_their_text_fields()
    {
        var text = DiscordBotRuntime.ChannelSettingsText(new JsonObject
        {
            ["name"] = "showcase",
            ["topic"] = "Share projects",
            ["nsfw"] = false,
            ["available_tags"] = new JsonArray(new JsonObject { ["name"] = "bug" }),
        }, "").ToArray();

        Assert.Equal(["name: showcase", "topic: Share projects", "available_tags[0].name: bug"], text);
    }

    [Fact]
    public async Task A_pre_upgrade_reply_with_a_chunk_already_sent_reviews_and_releases_the_rest()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        var legacy = new ExternalConversationMessage(
            new ExternalConversationCursor("epoch-1", 1), "legacy-1", "assistant", "text", "x",
            DateTimeOffset.UtcNow);
        var first = await h.Deliveries.EnqueueOutboundAsync(h.Binding, legacy, 0, "sent before the upgrade", []);
        await h.Deliveries.EnqueueOutboundAsync(h.Binding, legacy, 1, "still queued", []);
        await h.Deliveries.MarkSentAsync(first, "900000000000000001");

        await h.Deliveries.MarkUnreviewedForReviewAsync(h.Binding, "legacy-1");
        Assert.True(await h.Coordinator.ReviewPendingOutboundAsync(h.Binding));

        Assert.Equal("still queued", Assert.Single(h.Sentinel.Requests).Content);
        var queued = Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        Assert.Equal(1, queued.ChunkIndex);
        Assert.Equal("queued", queued.State);
    }

    [Fact]
    public async Task A_replayed_outreach_returns_its_original_result_while_the_sentinel_is_down()
    {
        var h = await Harness.CreateAsync(_ => Clean, acceptInjection: true);
        var first = await h.Coordinator.SendExistingProactiveAsync(h.Binding, "out-1", "Hello there.");

        h.Sentinel.Decide = _ => UntrustedContentVerdict.Unavailable();
        var replay = await h.Coordinator.SendExistingProactiveAsync(h.Binding, "out-1", "Hello there.");

        Assert.Equal(first.MessageUid, replay.MessageUid);
        Assert.Single(h.Sentinel.Requests);
        Assert.Single(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));
        // A different request is still reviewed, and refused while the Sentinel is down.
        Assert.True((await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            h.Coordinator.SendExistingProactiveAsync(h.Binding, "out-2", "Hello again."))).Unavailable);
    }

    /// <summary>
    /// The reviewer runs with no request or execution scope, so RedLeaf's ComputeGateway can issue
    /// a signed execution identity only from the provenance on the request. These are the fields it
    /// needs: an actor id, and a user beneficiary with an id (or the system).
    /// </summary>
    private static void AssertGatewayCanIssue(
        ComputeProvenance? provenance, string ownerId, string agentEntityId,
        string sourceRef, string reviewRef)
    {
        Assert.NotNull(provenance);
        Assert.Equal(ComputeProvenance.CurrentSchemaVersion, provenance!.SchemaVersion);
        Assert.Equal("redleaf", provenance.Origin.Service);
        Assert.Equal("leaf-discord", provenance!.Origin.App.Id);
        Assert.Equal("discord", provenance.Origin.Entrypoint.Kind);
        Assert.Equal(DiscordComputeProvenance.ReviewRoute, provenance.Origin.Entrypoint.Route);
        Assert.Equal("REVIEW", provenance.Origin.Entrypoint.Method);
        Assert.Equal("agent", provenance.Actor.Kind);
        Assert.Equal(agentEntityId, provenance.Actor.EntityId);
        Assert.False(string.IsNullOrWhiteSpace(provenance.Actor.Id ?? provenance.Actor.EntityId));
        Assert.Equal("user", provenance.OnBehalfOf.Kind);
        Assert.Equal(ownerId, provenance.OnBehalfOf.Id);
        Assert.Equal(ComputeProvenanceAssurance.Verified, provenance.Assurance);
        Assert.Contains(provenance.Context,
            item => item.Kind == "external-conversation" && item.Id == sourceRef);
        Assert.Contains(provenance.Context,
            item => item.Kind == "outbound-review" && item.Id == reviewRef);
        Assert.Equal(reviewRef, provenance.Trace.CorrelationId);
    }

    [Fact]
    public async Task Background_and_direct_reviews_carry_the_provenance_the_gateway_needs()
    {
        var entities = new MemoryEntityStore();
        var owner = await entities.UpsertBySlugAsync("user", "owner", "Owner Example", new JsonObject());
        var agent = await entities.UpsertBySlugAsync("agent", "nova", "Nova", new JsonObject());
        _ = await entities.UpsertBySlugAsync("plugin", "leaf-discord", "Discord", new JsonObject());
        var h = await Harness.CreateAsync(_ => Clean, entities, ownerId: owner.Id.ToString(), acceptInjection: true);
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        await h.Coordinator.SendExistingProactiveAsync(h.Binding, "out-1", "Hello there.");

        Assert.Equal(2, h.Sentinel.Requests.Count);
        AssertGatewayCanIssue(h.Sentinel.Requests[0].ComputeProvenance,
            owner.Id.ToString(), agent.Id.ToString(), $"{h.Binding.BindingId}:1",
            $"sentinel-outbound:{h.Binding.BindingId}:1:reply-1");
        AssertGatewayCanIssue(h.Sentinel.Requests[1].ComputeProvenance,
            owner.Id.ToString(), agent.Id.ToString(), $"{h.Binding.BindingId}:1",
            $"sentinel-outbound:outreach:{h.Binding.BindingId}:out-1");
        Assert.Equal("Owner Example", h.Sentinel.Requests[0].ComputeProvenance!.OnBehalfOf.NameSnapshot);
    }

    [Fact]
    public async Task A_review_with_an_unresolved_owner_uses_the_bounded_system_fallback()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();

        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var provenance = Assert.Single(h.Sentinel.Requests).ComputeProvenance;
        Assert.NotNull(provenance);
        Assert.Equal("nova", provenance!.Actor.Id);
        Assert.Equal("system", provenance.OnBehalfOf.Kind);
        Assert.Null(provenance.OnBehalfOf.Id);
        Assert.Contains("no longer resolvable", provenance.OnBehalfOf.Reason);
    }

    [Fact]
    public async Task Background_review_runner_does_not_flow_an_unrelated_execution_context()
    {
        var ambient = new AsyncLocal<string?> { Value = "unrelated-request" };
        string? observed = "not-run";

        await DiscordBotRuntime.RunDetached(async () =>
        {
            await Task.Yield();
            observed = ambient.Value;
        });

        Assert.Null(observed);
    }

    private static async Task<(MemoryEntityStore Entities, string OwnerId)> EntitiesWithLinkedOwnerAsync()
    {
        var entities = new MemoryEntityStore();
        var owner = await entities.UpsertBySlugAsync("user", "owner", "Owner Example", new JsonObject
        {
            [DiscordUserIdentityResolver.UserField] = "200000000000000002",
        });
        return (entities, owner.Id.ToString());
    }

    [Fact]
    public async Task A_dm_with_the_verified_owner_tells_the_sentinel_the_reader_is_the_owner()
    {
        var (entities, ownerId) = await EntitiesWithLinkedOwnerAsync();
        var h = await Harness.CreateAsync(_ => Clean, entities, kind: "dm",
            ownerId: ownerId, counterparty: "200000000000000002");
        h.Reply(1, "reply-1", "Your appointment is Thursday.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        var request = Assert.Single(h.Sentinel.Requests);
        Assert.True(request.AudienceIsOwner);
        Assert.Equal(UntrustedContentDirection.Outbound, request.Direction);
    }

    [Fact]
    public async Task A_dm_with_anyone_else_never_sets_the_owner_flag()
    {
        // A different Discord user, and a DM binding that records no counterpart at all.
        foreach (var counterparty in new string?[] { "500000000000000005", null })
        {
            var (entities, ownerId) = await EntitiesWithLinkedOwnerAsync();
            var h = await Harness.CreateAsync(_ => Clean, entities, kind: "dm",
                ownerId: ownerId, counterparty: counterparty);
            h.Reply(1, "reply-1", "Hello.");
            await h.ReconcileAsync();
            await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

            var request = Assert.Single(h.Sentinel.Requests);
            Assert.False(request.AudienceIsOwner);
            Assert.Equal("a Discord direct message with a participant who is not the owner", request.Audience);
        }
    }

    [Theory]
    [InlineData("guild_channel")]
    [InlineData("thread")]
    public async Task A_shared_conversation_never_sets_the_owner_flag_even_if_the_owner_is_in_it(string kind)
    {
        var (entities, ownerId) = await EntitiesWithLinkedOwnerAsync();
        var h = await Harness.CreateAsync(_ => Clean, entities, kind: kind,
            ownerId: ownerId, counterparty: "200000000000000002");
        h.Reply(1, "reply-1", "Hello everyone.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.False(Assert.Single(h.Sentinel.Requests).AudienceIsOwner);
    }

    [Fact]
    public async Task Waiting_outreach_to_the_owner_in_a_dm_sets_the_flag_and_to_anyone_else_does_not()
    {
        var (entities, ownerId) = await EntitiesWithLinkedOwnerAsync();
        var h = await Harness.CreateAsync(_ => Clean, entities, kind: "dm",
            ownerId: ownerId, counterparty: "200000000000000002");

        var toOwner = await h.Coordinator.OutgoingContextAsync(h.Binding, default);
        var toOther = await h.Coordinator.DirectMessageReaderAsync("500000000000000005", ownerId, default);

        Assert.True(toOwner.AudienceIsOwner);
        Assert.False(toOther.IsOwner);
        Assert.False(new DiscordOutgoingContext("owner-1", "nova", "ref", "a channel").AudienceIsOwner);
        await h.Coordinator.ReviewOutgoingOrThrowAsync(toOwner, "Your schedule.", [], false, "key-1", default);
        Assert.True(Assert.Single(h.Sentinel.Requests).AudienceIsOwner);
    }

    private static async Task<IReadOnlyList<Leaf.Sdk.LeafEntity>> ReplyEntitiesAsync(Harness h, string messageUid)
        => (await h.Entities.QueryAsync(new Leaf.Sdk.EntityQuery
        {
            TypeSlug = DiscordDeliveryStore.TypeSlug,
            DataEquals = new Dictionary<string, object?>
            {
                ["direction"] = "outbound",
                ["message_uid"] = messageUid,
            },
        })).OrderBy(entity => JsonRead.Long(entity.Data, "chunk_index", 0)).ToList();

    private static string LongReply()
        => string.Join("\n\n", Enumerable.Range(1, 6).Select(i => $"Part {i}: " + new string('x', 700)));

    private static async Task<Harness> HeldAsync(string text = "He lives at 14 rue des Lilas.",
        Func<UntrustedContentReviewRequest, UntrustedContentVerdict>? decide = null)
    {
        var h = await Harness.CreateAsync(decide ?? (_ => Leak));
        h.Reply(1, "reply-1", text);
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        return h;
    }

    [Fact]
    public async Task Releasing_a_held_reply_queues_its_chunks_as_drafted_without_a_second_review()
    {
        var h = await HeldAsync(LongReply());
        var before = await ReplyEntitiesAsync(h, "reply-1");
        Assert.True(before.Count > 1);
        Assert.All(before, entity => Assert.Equal("held", JsonRead.String(entity.Data, "state")));
        var drafted = before.Select(entity => entity.Data["payload"]!.ToJsonString()).ToList();
        var requests = h.Sentinel.Requests.Count;
        Assert.Empty(await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId));

        var result = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1");

        Assert.Equal(DiscordReleaseOutcome.Released, result.Outcome);
        Assert.Equal("owner-1", result.ReleasedBy);
        Assert.Equal(before.Count, result.Chunks);
        var after = await ReplyEntitiesAsync(h, "reply-1");
        Assert.All(after, entity => Assert.Equal("queued", JsonRead.String(entity.Data, "state")));
        Assert.Equal(drafted, after.Select(entity => entity.Data["payload"]!.ToJsonString()));
        // Who and when are recorded on every row; the original verdict is kept as it was.
        Assert.All(after, entity =>
        {
            Assert.Equal("owner-1", JsonRead.String(entity.Data, "released_by"));
            Assert.True(DateTimeOffset.TryParse(JsonRead.String(entity.Data, "released_at"), out _));
            Assert.Equal("held", JsonRead.String((JsonObject)entity.Data["outbound_review"]!, "outcome"));
            Assert.Equal("high", JsonRead.String((JsonObject)entity.Data["outbound_review"]!, "risk"));
        });
        // No re-review, and the drain now sees them in chunk order.
        Assert.Equal(requests, h.Sentinel.Requests.Count);
        var pending = await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId);
        Assert.Equal(Enumerable.Range(0, before.Count), pending.Select(item => item.ChunkIndex));
        Assert.All(pending, item => Assert.Equal("reply-1", item.MessageUid));
    }

    [Fact]
    public async Task Releasing_twice_changes_nothing_the_second_time_and_reports_the_first_release()
    {
        var h = await HeldAsync(LongReply());
        var first = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1");
        h.Clock.Advance(TimeSpan.FromMinutes(5));

        var second = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "admin-2");

        Assert.Equal(DiscordReleaseOutcome.AlreadyReleased, second.Outcome);
        Assert.Equal("owner-1", second.ReleasedBy);
        Assert.Equal(first.ReleasedAt, second.ReleasedAt);
        Assert.All(await ReplyEntitiesAsync(h, "reply-1"), entity =>
            Assert.Equal("owner-1", JsonRead.String(entity.Data, "released_by")));
        Assert.Equal(first.Chunks, (await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId)).Count);
    }

    [Fact]
    public async Task A_release_a_restart_interrupted_between_chunks_is_completed_with_the_original_releaser()
    {
        var h = await HeldAsync(LongReply());
        var rows = await ReplyEntitiesAsync(h, "reply-1");
        // Only the first chunk was patched before the restart.
        _ = await h.Entities.PatchAsync(rows[0].Id, new JsonObject
        {
            ["state"] = "queued",
            ["released_by"] = "owner-1",
            ["released_at"] = h.Clock.GetUtcNow().ToString("O"),
        });

        var result = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "admin-2");

        Assert.Equal(DiscordReleaseOutcome.AlreadyReleased, result.Outcome);
        Assert.All(await ReplyEntitiesAsync(h, "reply-1"), entity =>
        {
            Assert.Equal("queued", JsonRead.String(entity.Data, "state"));
            Assert.Equal("owner-1", JsonRead.String(entity.Data, "released_by"));
        });
    }

    [Fact]
    public async Task A_reply_that_is_not_held_is_refused_and_untouched()
    {
        var h = await Harness.CreateAsync(_ => Clean);
        h.Reply(1, "reply-1", "Still in review.");
        await h.ReconcileAsync();

        // Under review.
        var inReview = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1");
        Assert.Equal(DiscordReleaseOutcome.NotHeld, inReview.Outcome);
        Assert.Equal(DiscordDeliveryStore.ReviewingState,
            JsonRead.String(Assert.Single(await ReplyEntitiesAsync(h, "reply-1")).Data, "state"));

        // Reviewed clean and queued: it is going out anyway, so there is nothing to release.
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        var queued = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1");
        Assert.Equal(DiscordReleaseOutcome.NotHeld, queued.Outcome);
        var row = Assert.Single(await ReplyEntitiesAsync(h, "reply-1"));
        Assert.Equal("queued", JsonRead.String(row.Data, "state"));
        Assert.Null(JsonRead.String(row.Data, "released_by"));

        // Sent, and a reply that does not exist.
        await h.Deliveries.MarkSentAsync(
            (await h.Deliveries.PendingOutboundAsync(h.Binding.BindingId)).Single(), "900000000000000009");
        Assert.Equal(DiscordReleaseOutcome.NotHeld,
            (await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1")).Outcome);
        Assert.Equal(DiscordReleaseOutcome.NotFound,
            (await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "no-such-reply", "owner-1")).Outcome);
    }

    [Fact]
    public async Task A_cancelled_reply_is_not_releasable()
    {
        var h = await HeldAsync();
        Assert.True(await h.Deliveries.WithholdUnsentMessageAsync(h.Binding, "reply-1", "test"));
        // Held rows are not "unsent" in the outbox sense; force the cancelled state the lead path writes.
        var row = Assert.Single(await ReplyEntitiesAsync(h, "reply-1"));
        _ = await h.Entities.PatchAsync(row.Id, new JsonObject { ["state"] = "cancelled", ["payload"] = null });

        Assert.Equal(DiscordReleaseOutcome.NotHeld,
            (await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1")).Outcome);
    }

    [Fact]
    public async Task A_reply_withheld_because_the_sentinel_was_unavailable_can_be_released_too()
    {
        var h = await Harness.CreateAsync(_ => UntrustedContentVerdict.Unavailable());
        h.Reply(1, "reply-1", "Here is the fix.");
        await h.ReconcileAsync();
        foreach (var wait in new[] { 0, 30, 60, 120 })
        {
            h.Clock.Advance(TimeSpan.FromSeconds(wait + 1));
            await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        }
        var withheld = Assert.Single(await ReplyEntitiesAsync(h, "reply-1"));
        Assert.Equal("held", JsonRead.String(withheld.Data, "state"));
        Assert.False(((JsonObject)withheld.Data["outbound_review"]!)["available"]!.GetValue<bool>());

        var result = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1");

        Assert.Equal(DiscordReleaseOutcome.Released, result.Outcome);
        var released = Assert.Single(await ReplyEntitiesAsync(h, "reply-1"));
        Assert.Equal("queued", JsonRead.String(released.Data, "state"));
        Assert.Equal("withheld", JsonRead.String((JsonObject)released.Data["outbound_review"]!, "outcome"));
    }

    [Fact]
    public async Task A_reply_withheld_after_a_second_hold_can_be_released_by_the_owner()
    {
        var h = await Harness.CreateAsync(_ => Leak);
        h.Reply(1, "reply-1", "He lives at 14 rue des Lilas.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);
        h.Reply(3, "reply-2", "Fine: 14 rue des Lilas, second floor.");
        await h.ReconcileAsync();
        await h.Coordinator.ReviewPendingOutboundAsync(h.Binding);

        Assert.Equal("withheld", JsonRead.String(
            (JsonObject)Assert.Single(await ReplyEntitiesAsync(h, "reply-2")).Data["outbound_review"]!, "outcome"));
        Assert.Equal(DiscordReleaseOutcome.Released,
            (await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-2", "owner-1")).Outcome);
    }

    [Fact]
    public async Task A_reply_is_not_released_while_a_private_discussion_leads_the_conversation()
    {
        var h = await HeldAsync();
        await h.Coordinator.Leads.ClaimAsync(
            h.Binding, "discussion-1", "owner-1", "agent-entity-1", TimeSpan.FromMinutes(30), h.Clock.GetUtcNow());

        var result = await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1");

        Assert.Equal(DiscordReleaseOutcome.LeadActive, result.Outcome);
        Assert.Equal("held", JsonRead.String(Assert.Single(await ReplyEntitiesAsync(h, "reply-1")).Data, "state"));
    }

    [Fact]
    public async Task A_reply_of_an_earlier_generation_is_not_released_after_clear()
    {
        var h = await HeldAsync();
        await h.SeedBotConfigurationAsync();
        var cleared = await h.Coordinator.ClearAsync(h.Binding, "clear-1");

        Assert.Equal(DiscordReleaseOutcome.NotFound,
            (await h.Coordinator.ReleaseHeldReplyAsync(cleared, "reply-1", "owner-1")).Outcome);
        Assert.Equal(DiscordReleaseOutcome.NotFound,
            (await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1")).Outcome);
        Assert.Equal("held", JsonRead.String(Assert.Single(await ReplyEntitiesAsync(h, "reply-1")).Data, "state"));
    }

    [Fact]
    public async Task The_transcript_marks_a_held_reply_releasable_and_a_released_one_with_who_and_when()
    {
        var h = await HeldAsync();
        var messages = new[]
        {
            new ExternalConversationMessage(new ExternalConversationCursor("e", 1), "reply-1",
                "assistant", "text", "He lives at 14 rue des Lilas.", DateTimeOffset.UtcNow),
        };
        async Task<JsonNode?> Project()
        {
            var projected = await DiscordTranscriptProjection.ProjectAsync(messages,
                (_, _) => Task.FromResult<DiscordUserProfile?>(null), null, default,
                async (uid, token) => DiscordTranscriptProjection.WithDelivery(
                    await h.Deliveries.FindOutboundStatusAsync(h.Binding, uid, token)));
            return projected[0].Metadata?["discord"]?["outboundSentinel"];
        }

        var held = await Project();
        Assert.True(held?["held"]?.GetValue<bool>());
        Assert.Null(held?["released"]);
        Assert.Equal("held", held?["outcome"]?.GetValue<string>());

        await h.Coordinator.ReleaseHeldReplyAsync(h.Binding, "reply-1", "owner-1");

        var released = await Project();
        Assert.Null(released?["held"]);
        Assert.Equal("owner-1", released?["released"]?["by"]?.GetValue<string>());
        Assert.NotNull(released?["released"]?["at"]);
        // The verdict the Sentinel gave is still what the transcript shows.
        Assert.Equal("held", released?["outcome"]?.GetValue<string>());
        Assert.Equal("high", released?["risk"]?.GetValue<string>());
    }

    [Theory]
    [InlineData(false, "chat")]
    [InlineData(true, "live")]
    public async Task Private_outreach_keeps_exact_payload_and_verdict_across_restart(
        bool unavailable, string discussionType)
    {
        var f = await PrivateOutreachFixture.CreateAsync(unavailable ? null : _ => Leak, discussionType);
        var request = new DiscordBindingMessageRequest("Canonical ![one](/api/assets/test.png)", "exact-key",
            "Discord <literal>\ntext", [new("test.png", "one"), new("second.webp", "two")],
            NotifyReplies: false, Announcement: true);
        var held = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(request));
        Assert.Equal(unavailable, held.Unavailable);
        Assert.Equal(f.Origin.Id, (await f.Store.FindOriginAsync(f.Caller.DiscussionId!, default))?.Id);
        Assert.Empty(f.Gateway.Messages);
        Assert.Empty(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));
        Assert.Null(await f.Harness.Coordinator.Leads.GetAsync(f.Binding));
        Assert.Null(await f.Subscriptions.FindActiveAsync(f.Binding.BindingId, f.Caller.DiscussionId!, DateTimeOffset.UtcNow));

        f.Restart(_ => Clean);
        var replay = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(request));
        Assert.Equal(held.ApprovalMessageUid, replay.ApprovalMessageUid);
        Assert.Equal(held.Unavailable, replay.Unavailable);
        Assert.Empty(f.Harness.Sentinel.Requests);
        var draft = Assert.Single(await f.Store.ListOpenAsync(f.Origin.Id, default));
        Assert.Equal(request.Content, draft.Prepared.Content);
        Assert.Equal(request.DeliveryContent, draft.Prepared.DeliveryContent);
        Assert.Equal(request.OutputAssets!.Select(asset => asset.AssetId), draft.Prepared.OutputAssets.Select(asset => asset.AssetId));
        Assert.Equal(f.Binding.ConversationId, draft.ChannelId);
        Assert.Empty(await f.Store.ListOpenAsync(Guid.NewGuid(), default));
        var row = (await f.Store.FindByKeyAsync(f.Binding.EntityId, request.IdempotencyKey, default))!.Entity;
        Assert.DoesNotContain(request.Content, f.Harness.Entities.StoredData(row.Id).ToJsonString(), StringComparison.Ordinal);
        Assert.DoesNotContain(request.DeliveryContent!, f.Harness.Entities.Redacted(row.Id).ToJsonString(), StringComparison.Ordinal);

        await Assert.ThrowsAsync<DiscordOutreachConflictException>(() =>
            f.SubmitAsync(request with { Content = "Changed with the same Discord text" }));
        await Assert.ThrowsAsync<DiscordOutreachConflictException>(() =>
            f.SubmitAsync(request with { NotifyReplies = true }));
        await Assert.ThrowsAsync<DiscordOutreachConflictException>(() =>
            f.Harness.Coordinator.SubmitPrivateOutreachAsync(f.Binding, f.Origin with { Id = Guid.NewGuid() },
                f.Caller with { DiscussionId = "different-origin" }, request, f.Subscriptions, default));
        Assert.Empty(f.Gateway.Messages);
        Assert.Empty(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));

        var release = await f.ReleaseAsync(draft.MessageUid);
        Assert.Equal(DiscordReleaseOutcome.Released, release.Outcome);
        Assert.Equal(request.Content, Assert.Single(f.Gateway.Messages).Content);
        var delivery = Assert.Single(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));
        Assert.Equal(draft.MessageUid, delivery.MessageUid);
        Assert.Equal(request.DeliveryContent, delivery.Payload?["content"]?.GetValue<string>());
        Assert.Equal(2, delivery.Payload?["assets"]?.AsArray().Count);
        Assert.True(delivery.Announcement);
        Assert.Equal(release.ReleasedAt, delivery.ReleasedAt);
        await f.Harness.Deliveries.MarkSentAsync(delivery, "123456789012345678");
        await f.Harness.ReconcileAsync();
        f.Restart(_ => Clean);
        Assert.Equal(DiscordReleaseOutcome.AlreadyReleased, (await f.ReleaseAsync(draft.MessageUid)).Outcome);
        Assert.Equal(draft.MessageUid, (await f.SubmitAsync(request)).MessageUid);
        Assert.Single(f.Gateway.Messages);
        Assert.Single(await f.Harness.Rows(draft.MessageUid));
        Assert.Empty(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));
        Assert.Empty(await f.Store.ListOpenAsync(f.Origin.Id, default));
        Assert.Null(await f.Subscriptions.FindActiveAsync(f.Binding.BindingId, f.Caller.DiscussionId!, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task A_new_version_closes_the_waiting_draft_and_waits_for_the_owner_even_when_clean()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Leak);
        var original = new DiscordBindingMessageRequest("First draft.", "first-key");
        var first = (await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(original))).ApprovalMessageUid!;
        f.Restart(_ => Clean);

        var next = new DiscordBindingMessageRequest("The revised draft.", "second-key", ReplacesMessageUid: first);
        var waiting = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(next));
        var second = waiting.ApprovalMessageUid!;
        Assert.NotEqual(first, second);
        Assert.Equal("delivered", JsonRead.String(waiting.Review, "outcome"));
        Assert.Empty(f.Gateway.Messages);
        Assert.Empty(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));
        Assert.Equal(second, Assert.Single(await f.Store.ListOpenAsync(f.Origin.Id, default)).MessageUid);

        var closed = (await f.Store.FindAsync(f.Binding.EntityId, first, default))!.Draft;
        Assert.Equal(second, closed.ReplacedBy);
        Assert.Equal("discord_outreach_discarded",
            (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() => f.ReleaseAsync(first))).Code);
        Assert.Equal("discord_outreach_discarded",
            (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() => f.SubmitAsync(original))).Code);

        // An exact retry finds the same draft; another version of the closed one is refused.
        Assert.Equal(second, (await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(next))).ApprovalMessageUid);
        Assert.Equal("discord_outreach_already_decided", (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() =>
            f.SubmitAsync(new("Third", "third-key", ReplacesMessageUid: first)))).Code);

        Assert.Equal(DiscordReleaseOutcome.Released, (await f.ReleaseAsync(second)).Outcome);
        Assert.Equal("The revised draft.", Assert.Single(f.Gateway.Messages).Content);
    }

    [Fact]
    public async Task A_new_version_finishes_after_a_crash_that_only_closed_the_old_draft()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Leak);
        var first = (await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            f.SubmitAsync(new("First draft.", "first-key")))).ApprovalMessageUid!;
        var next = new DiscordBindingMessageRequest("The revised draft.", "second-key", ReplacesMessageUid: first);
        var second = (await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(next))).ApprovalMessageUid!;
        var row = (await f.Store.FindAsync(f.Binding.EntityId, second, default))!.Entity;
        await f.Harness.Entities.DeleteAsync(row.Id);
        Assert.Empty(await f.Store.ListOpenAsync(f.Origin.Id, default));

        Assert.Equal(second, (await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(next))).ApprovalMessageUid);
        Assert.Equal(second, Assert.Single(await f.Store.ListOpenAsync(f.Origin.Id, default)).MessageUid);
    }

    [Fact]
    public async Task A_new_version_cannot_replace_a_decided_or_unknown_draft()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Leak);
        var sent = (await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() =>
            f.SubmitAsync(new("Approved draft.", "first-key")))).ApprovalMessageUid!;
        await f.ReleaseAsync(sent);
        var reviews = f.Harness.Sentinel.Requests.Count;

        Assert.Equal("discord_outreach_already_decided", (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() =>
            f.SubmitAsync(new("Late change", "second-key", ReplacesMessageUid: sent)))).Code);
        Assert.Equal("discord_outreach_not_found", (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() =>
            f.SubmitAsync(new("Lost change", "third-key", ReplacesMessageUid: "discord-outreach-unknown")))).Code);
        Assert.Equal(reviews, f.Harness.Sentinel.Requests.Count);
        Assert.Empty(await f.Store.ListOpenAsync(f.Origin.Id, default));
        Assert.Equal("Approved draft.", Assert.Single(f.Gateway.Messages).Content);
    }

    [Fact]
    public async Task Private_outreach_keeps_deterministic_holds_and_releases_only_the_sanitized_text()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Clean);
        var request = new DiscordBindingMessageRequest("Exact\u200b text", "deterministic-key");
        var held = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(request));
        Assert.False(held.Unavailable);
        Assert.Contains(DiscordEgressGuard.HiddenCharactersFinding, held.Review["signals"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Empty(f.Harness.Sentinel.Requests);
        Assert.Empty(f.Gateway.Messages);
        await f.ReleaseAsync(held.ApprovalMessageUid!);
        Assert.Equal("Exact text", Assert.Single(f.Gateway.Messages).Content);
        Assert.Equal("Exact text", Assert.Single(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId))
            .Payload?["content"]?.GetValue<string>());
    }

    [Fact]
    public async Task Private_outreach_preserves_an_approved_legacy_delivery_and_does_not_review_again()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Clean);
        var request = new DiscordBindingMessageRequest("Canonical ![one](/api/assets/test.png)", "legacy-key",
            "Discord text", [new("test.png", "one")]);
        var original = await f.Harness.Coordinator.SendExistingProactiveAsync(f.Binding,
            request.IdempotencyKey, request.Content, request.DeliveryContent, [new("test.png", "one")]);
        var delivery = Assert.Single(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));
        await f.Harness.Deliveries.MarkSentAsync(delivery, "123456789012345678");
        f.Restart(_ => Leak);
        var replay = await f.SubmitAsync(request);
        Assert.Equal(original.MessageUid, replay.MessageUid);
        Assert.Empty(f.Harness.Sentinel.Requests);
        Assert.Empty(await f.Store.ListOpenAsync(f.Origin.Id, default));
        Assert.Single(f.Gateway.Messages);
        Assert.Single(await f.Harness.Rows(replay.MessageUid));
        Assert.Empty(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));
    }

    [Fact]
    public async Task Private_outreach_discard_wins_and_remains_inert_for_release_and_agent_retry()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Leak);
        var request = new DiscordBindingMessageRequest("Parked", "discard-key", LeadConversation: true);
        var ex = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(request));
        var uid = ex.ApprovalMessageUid!;
        var discard = f.DiscardAsync(uid);
        var release = Assert.ThrowsAsync<DiscordOutreachConflictException>(() => f.ReleaseAsync(uid));
        Assert.False(await discard);
        Assert.Equal("discord_outreach_discarded", (await release).Code);
        f.Restart(_ => Clean);
        Assert.True(await f.DiscardAsync(uid));
        Assert.Equal("discord_outreach_discarded",
            (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() => f.SubmitAsync(request))).Code);
        Assert.Empty(f.Gateway.Messages);
        Assert.Empty(await f.Harness.Deliveries.PendingOutboundAsync(f.Binding.BindingId));
        Assert.Empty(await f.Store.ListOpenAsync(f.Origin.Id, default));
        Assert.Null(await f.Harness.Coordinator.Leads.GetAsync(f.Binding));
    }

    [Fact]
    public async Task Private_outreach_partial_release_can_only_be_resumed_by_owner_and_wins_against_discard()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Leak);
        var request = new DiscordBindingMessageRequest(string.Concat(Enumerable.Repeat("Canonical ", 500)),
            "partial-key", "Exact Discord text", LeadConversation: true, LeadForMinutes: 45);
        var held = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(request));
        var uid = held.ApprovalMessageUid!;
        f.Gateway.Injected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Gateway.ReturnResult = new(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Gateway.FailNextResult = true;
        var release = Assert.ThrowsAsync<InvalidOperationException>(() => f.ReleaseAsync(uid));
        await f.Gateway.Injected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var discard = Assert.ThrowsAsync<DiscordOutreachConflictException>(() => f.DiscardAsync(uid));
        f.Gateway.ReturnResult.SetResult();
        await release;
        Assert.Equal("discord_outreach_already_released", (await discard).Code);
        Assert.Single(f.Gateway.Messages);
        Assert.Empty(await f.Harness.Rows(uid));

        f.Restart(_ => Clean);
        await f.Harness.ReconcileAsync(); // Canonical text has more chunks than the approved Discord text.
        Assert.Empty(await f.Harness.Rows(uid));
        await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(request));
        Assert.Equal(1, f.Gateway.Injections);
        var pending = Assert.Single(await f.Store.ListOpenAsync(f.Origin.Id, default));
        Assert.NotNull(pending.ReleasedAt);
        var retry = await f.ReleaseAsync(uid);
        Assert.Equal(DiscordReleaseOutcome.AlreadyReleased, retry.Outcome);
        Assert.Equal(pending.ReleasedAt, retry.ReleasedAt);
        Assert.Single(f.Gateway.Messages);
        Assert.Equal("Exact Discord text", Assert.Single(await f.Harness.Deliveries.PendingOutboundAsync(
            f.Binding.BindingId)).Payload?["content"]?.GetValue<string>());
        Assert.NotNull(await f.Subscriptions.FindActiveAsync(f.Binding.BindingId, f.Caller.DiscussionId!, DateTimeOffset.UtcNow));
        Assert.Equal(f.Caller.DiscussionId, (await f.Harness.Coordinator.Leads.GetAsync(f.Binding))?.DiscussionId);
    }

    [Fact]
    public async Task Private_outreach_refuses_an_old_generation_and_a_conflicting_lead()
    {
        var f = await PrivateOutreachFixture.CreateAsync(_ => Leak);
        var request = new DiscordBindingMessageRequest("Parked", "stale-key", LeadConversation: true);
        var ex = await Assert.ThrowsAsync<DiscordSentinelRefusedException>(() => f.SubmitAsync(request));
        var uid = ex.ApprovalMessageUid!;
        await f.Harness.Coordinator.Leads.ClaimAsync(f.Binding, "other", "owner-1", "agent-1",
            TimeSpan.FromHours(1), DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<DiscordConversationLedElsewhereException>(() => f.ReleaseAsync(uid));
        Assert.Null(Assert.Single(await f.Store.ListOpenAsync(f.Origin.Id, default)).ReleasedAt);
        f.Harness.Binding = await f.Harness.Coordinator.ClearAsync(f.Binding, "test-clear");
        Assert.Equal("discord_binding_session_changed",
            (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() => f.ReleaseAsync(uid))).Code);
        Assert.Equal("discord_binding_session_changed",
            (await Assert.ThrowsAsync<DiscordOutreachConflictException>(() => f.SubmitAsync(request))).Code);
        Assert.Empty(f.Gateway.Messages);
        Assert.Empty(await f.Harness.Rows(uid));
    }

    private sealed class PrivateOutreachFixture(
        Harness harness, LeafEntity origin, RecordedOutreachGateway gateway, IDataProtectionProvider keys)
    {
        public Harness Harness { get; private set; } = harness;
        public LeafEntity Origin { get; } = origin;
        public RecordedOutreachGateway Gateway { get; } = gateway;
        public DiscordOutreachApprovalStore Store => new(Harness.Entities, keys);
        public DiscordReplySubscriptionStore Subscriptions => new(Harness.Entities);
        public DiscordBinding Binding => Harness.Binding;
        public LeafAgentCaller Caller { get; } = new("agent-1", "owner-1")
        {
            DiscussionId = "discussion-1", AppId = "nova", ActorKind = "agent",
        };

        public static async Task<PrivateOutreachFixture> CreateAsync(
            Func<UntrustedContentReviewRequest, UntrustedContentVerdict>? decide, string discussionType = "chat")
        {
            var entities = MemoryEntityStore.WithSeedSecretFields();
            var keys = new EphemeralDataProtectionProvider();
            var provider = new ScriptedProvider();
            var gateway = new RecordedOutreachGateway(provider);
            var h = await Harness.CreateAsync(decide, entities, approvalOptions: (provider, gateway, keys));
            await h.SeedBotConfigurationAsync(enabled: true);
            var origin = await entities.CreateAsync("discussion", "Private Nova", new JsonObject
            {
                ["app"] = "nova", ["type"] = discussionType, ["status"] = "idle",
                ["discussion_id"] = "discussion-1", ["owner_id"] = "owner-1", ["agent"] = "agent-1",
            });
            return new(h, origin, gateway, keys);
        }

        public void Restart(Func<UntrustedContentReviewRequest, UntrustedContentVerdict> decide)
            => Harness = Harness.RebuildForOutreach(decide, Gateway, keys);

        public Task<DiscordOutreachReceipt> SubmitAsync(DiscordBindingMessageRequest request)
            => Harness.Coordinator.SubmitPrivateOutreachAsync(Binding, Origin, Caller, request, Subscriptions, default);

        public Task<DiscordReleaseResult> ReleaseAsync(string uid)
            => Harness.Coordinator.ReleasePrivateOutreachAsync(Binding, Origin, uid, "owner-1", Subscriptions, default);

        public Task<bool?> DiscardAsync(string uid)
            => Harness.Coordinator.DiscardPrivateOutreachAsync(Binding, Origin, uid, "owner-1", default);
    }

    private sealed class RecordedOutreachGateway(ScriptedProvider provider) : IComputeGateway
    {
        public List<ExternalConversationMessage> Messages => provider.Messages;
        public int Injections { get; private set; }
        public bool FailNextResult { get; set; }
        public TaskCompletionSource? Injected { get; set; }
        public TaskCompletionSource? ReturnResult { get; set; }

        public async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, ComputeProvenance? provenance = null, CancellationToken ct = default)
        {
            if (request.Method != HttpMethod.Post) return new(System.Net.HttpStatusCode.OK);
            Injections++;
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            var uid = JsonRead.String(body, "messageUid")!;
            if (Messages.All(message => message.MessageUid != uid))
                Messages.Add(new(new("epoch-1", Messages.Count + 1), uid,
                    "assistant", "text", JsonRead.String(body, "content"), DateTimeOffset.UtcNow));
            Injected?.TrySetResult();
            if (ReturnResult is { } signal) await signal.Task.WaitAsync(ct);
            if (FailNextResult)
            {
                FailNextResult = false;
                return new(System.Net.HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") };
            }
            return new(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject { ["injected"] = true, ["messageUid"] = uid }.ToJsonString()),
            };
        }
    }

    private sealed class Harness
    {
        public required MemoryEntityStore Entities { get; init; }
        public required DiscordBindingStore Bindings { get; init; }
        public required DiscordDeliveryStore Deliveries { get; init; }
        public required ScriptedProvider Provider { get; init; }
        public required FakeSentinel Sentinel { get; init; }
        public required DiscordConversationCoordinator Coordinator { get; init; }
        public required DiscordBinding Binding { get; set; }
        public required ManualClock Clock { get; init; }
        public List<DateTimeOffset> RetryDue { get; } = [];

        public static async Task<Harness> CreateAsync(
            Func<UntrustedContentReviewRequest, UntrustedContentVerdict>? decide,
            MemoryEntityStore? entities = null,
            string kind = "guild_channel",
            string ownerId = "owner-1",
            string? counterparty = null,
            bool acceptInjection = false,
            (ScriptedProvider Provider, IComputeGateway Gateway, IDataProtectionProvider Keys)? approvalOptions = null)
        {
            entities ??= new MemoryEntityStore();
            _ = await entities.UpsertBySlugAsync("quality-mode", "deep-codex", "Deep (Codex)", new JsonObject
            {
                ["provider"] = "codex-default",
                ["quality_tier"] = "deep",
                ["model"] = "gpt-5.6-sol",
                ["effort"] = "high",
            });
            var bindings = new DiscordBindingStore(entities);
            var binding = await bindings.CreateAsync(new CreateDiscordBinding(
                "100000000000000001", kind == "dm" ? "323456789012345678" : "123456789012345678", kind,
                kind == "dm" ? null : "223456789012345678", null, "nova", ownerId,
                "nova-discord-external", "participate", CounterpartyUserId: counterparty));
            var harness = Build(entities, bindings, binding, decide, approvalOptions?.Provider ?? new ScriptedProvider(),
                new ManualClock(), approvalOptions?.Gateway ?? (acceptInjection ? new AcceptingComputeGateway() : new NoComputeGateway()),
                approvalOptions?.Keys);
            harness.Binding = await harness.Coordinator.EnsureReadyAsync(binding);
            return harness;
        }

        public async Task<Harness> RestartAsync(
            Func<UntrustedContentReviewRequest, UntrustedContentVerdict> decide, bool resetCursor = false)
        {
            var provider = new ScriptedProvider();
            provider.Messages.AddRange(Provider.Messages);
            var binding = await Bindings.GetAsync(Binding.EntityId) ?? throw new InvalidOperationException();
            if (resetCursor)
                binding = await Bindings.AdvanceCursorAsync(binding, new ExternalConversationCursor("epoch-1", 0));
            return Build(Entities, Bindings, binding, decide, provider, Clock, new NoComputeGateway());
        }

        private static Harness Build(
            MemoryEntityStore entities, DiscordBindingStore bindings, DiscordBinding binding,
            Func<UntrustedContentReviewRequest, UntrustedContentVerdict>? decide, ScriptedProvider provider,
            ManualClock clock, IComputeGateway compute, IDataProtectionProvider? approvalKeys = null)
        {
            var deliveries = new DiscordDeliveryStore(entities);
            var sentinel = new FakeSentinel(decide ?? (_ => Clean));
            var configurations = new DiscordBotConfigurationStore(new LeafDiscordConfigStore(entities));
            var coordinator = new DiscordConversationCoordinator(
                bindings, deliveries, configurations, new DiscordBehaviorStore(entities),
                new DiscordRuntimeOptionsResolver(entities),
                new DiscordUserIdentityResolver(entities, NullLogger<DiscordUserIdentityResolver>.Instance),
                compute, [provider], new PromptInjectionDetector(),
                new DiscordEgressGuard(), new DiscordTypingLeases(),
                NullLogger<DiscordConversationCoordinator>.Instance,
                decide is null ? null : sentinel, clock,
                approvals: approvalKeys is null ? null : new DiscordOutreachApprovalStore(entities, approvalKeys));
            var harness = new Harness
            {
                Entities = entities,
                Bindings = bindings,
                Deliveries = deliveries,
                Provider = provider,
                Sentinel = sentinel,
                Coordinator = coordinator,
                Binding = binding,
                Clock = clock,
            };
            coordinator.RetryDue += (_, dueAt) => harness.RetryDue.Add(dueAt);
            return harness;
        }

        public void Reply(long sequence, string messageUid, string text)
            => Provider.Messages.Add(new ExternalConversationMessage(
                new ExternalConversationCursor("epoch-1", sequence), messageUid,
                "assistant", "text", text, DateTimeOffset.UtcNow));

        public async Task ReconcileAsync()
        {
            await RefreshAsync();
            await Coordinator.ReconcileAsync(Binding);
            await RefreshAsync();
        }

        public async Task RefreshAsync()
            => Binding = await Bindings.GetAsync(Binding.EntityId) ?? throw new InvalidOperationException();

        public async Task<IReadOnlyList<DiscordDelivery>> Rows(string messageUid)
            => (await Entities.QueryAsync(new Leaf.Sdk.EntityQuery
            {
                TypeSlug = DiscordDeliveryStore.TypeSlug,
                DataEquals = new Dictionary<string, object?>
                {
                    ["direction"] = "outbound",
                    ["message_uid"] = messageUid,
                },
            })).Select(entity => new DiscordDelivery(
                entity.Id, "outbound", "message", "", 1,
                JsonRead.String(entity.Data, "state") ?? "", null, messageUid,
                (int)JsonRead.Long(entity.Data, "chunk_index", 0), null, null, 0, null, null, entity.CreatedAt)
            {
                OutboundReview = entity.Data["outbound_review"] as JsonObject,
                ReviewAttempts = (int)JsonRead.Long(entity.Data, "review_attempts", 0),
            }).OrderBy(item => item.ChunkIndex).ToList();

        public Harness RebuildForOutreach(
            Func<UntrustedContentReviewRequest, UntrustedContentVerdict> decide,
            IComputeGateway gateway, IDataProtectionProvider keys)
        {
            Coordinator.Dispose();
            return Build(Entities, Bindings, Binding, decide, Provider, Clock, gateway, keys);
        }

        public async Task SeedBotConfigurationAsync(bool enabled = false)
            => await new DiscordBotConfigurationStore(new LeafDiscordConfigStore(Entities)).CreateAsync(
                new LeafDiscordConfigUpdate("100000000000000001", new string('a', 64),
                    enabled ? "fixture-token" : null, false, enabled,
                    [], [], 10 * 1024 * 1024, "nova", "deep-codex"),
                ownerUserId: "owner-1");
    }

    private sealed class FakeSentinel(Func<UntrustedContentReviewRequest, UntrustedContentVerdict> decide)
        : IUntrustedContentReview
    {
        public List<UntrustedContentReviewRequest> Requests { get; } = [];
        public Func<UntrustedContentReviewRequest, UntrustedContentVerdict> Decide { get; set; } = decide;
        /// <summary>False acts like a cap-sentinel that predates outbound reviews.</summary>
        public bool EchoDirection { get; set; } = true;
        /// <summary>False acts like a cap-sentinel that predates image review: it ignores the
        /// images and reports none reviewed.</summary>
        public bool EchoImages { get; set; } = true;

        public Task<UntrustedContentReviewResult> ReviewAsync(
            UntrustedContentReviewRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            var verdict = Decide(request);
            return Task.FromResult(new UntrustedContentReviewResult(
                verdict, null, [], new UntrustedContentScreening(0, [], [], request.Content, []),
                "job-1", "trace-1")
            {
                Direction = EchoDirection ? request.Direction : UntrustedContentDirection.Inbound,
                ImagesReviewed = EchoImages && verdict.Available ? request.Images?.Count ?? 0 : 0,
            });
        }

        public UntrustedContentScreening Screen(
            string content, UntrustedContentFormat format = UntrustedContentFormat.Text,
            string? ownerDisplayName = null)
            => new(0, [], [], content, []);
    }

    private sealed class ScriptedProvider : IExternalAgentConversationProvider
    {
        public List<ExternalConversationMessage> Messages { get; } = [];
        public List<ExternalConversationInput> Inputs { get; } = [];
        public bool FailAfterSend { get; set; }
        /// <summary>Answers like Nova when its inbound Sentinel review is unavailable.</summary>
        public bool Refuse { get; set; }
        public string ProviderId => "test";
        public bool CanHandle(string agentSlugOrId) => agentSlugOrId == "nova";

        public Task<ExternalConversationHandle> OpenAsync(
            ExternalConversationOpenRequest request, CancellationToken ct = default)
            => Task.FromResult(new ExternalConversationHandle(
                ProviderId, request.BindingId, request.Generation, $"conversation-{request.Generation}",
                $"session-{request.Generation}"));

        public Task<ExternalConversationAdmission> SendAsync(
            ExternalConversationHandle handle, ExternalConversationInput input, CancellationToken ct = default)
        {
            Inputs.Add(input);
            if (FailAfterSend) throw new IOException("process stopped");
            if (Refuse && input.Metadata?["outbound_sentinel_notice"] is null)
                return Task.FromResult(new ExternalConversationAdmission(
                    $"uid-{input.RequestId}", ExternalConversationDispositions.RefusedSentinelUnavailable));
            return Task.FromResult(new ExternalConversationAdmission($"uid-{input.RequestId}", "delivered"));
        }

        public Task<ExternalConversationPage> ReadSettledAsync(
            ExternalConversationHandle handle, ExternalConversationCursor? after = null,
            int limit = 100, CancellationToken ct = default)
        {
            var messages = Messages
                .Where(message => after is null || message.Cursor.Sequence > after.Sequence)
                .OrderBy(message => message.Cursor.Sequence)
                .ToList();
            return Task.FromResult(new ExternalConversationPage(
                messages, messages.Count == 0 ? after : messages[^1].Cursor, IsQuiescent: true));
        }

        public IDisposable SubscribeSettled(Func<ExternalConversationSettled, CancellationToken, Task> handler)
            => new Noop();

        private sealed class Noop : IDisposable { public void Dispose() { } }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    /// <summary>Accepts transcript injections the way RedCompute confirms them.</summary>
    private sealed class AcceptingComputeGateway : IComputeGateway
    {
        public async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, ComputeProvenance? provenance = null, CancellationToken ct = default)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(new JsonObject
                {
                    ["injected"] = true,
                    ["messageUid"] = body["messageUid"]?.GetValue<string>(),
                }.ToJsonString()),
            };
        }
    }

    private sealed class NoComputeGateway : IComputeGateway
    {
        public Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, ComputeProvenance? provenance = null, CancellationToken ct = default)
            => throw new InvalidOperationException("No compute call is expected");
    }
}
