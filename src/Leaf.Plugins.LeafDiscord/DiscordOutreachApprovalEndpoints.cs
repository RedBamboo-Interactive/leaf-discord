using System.Security.Claims;
using Leaf.Sdk;
using Leaf.Sdk.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace Leaf.Plugins.LeafDiscord;

public static partial class DiscordEndpoints
{
    internal static void MapOutreachApprovals(RouteGroupBuilder group)
    {
        MapOwnerTurnDraftEndpoint(group);
        group.MapGet("/outreach/approvals", async (
            string discussionId, bool? includeResolved, HttpContext http, IAuthContext auth,
            DiscordOutreachApprovalStore approvals, DiscordBindingStore bindings,
            DiscordDeliveryStore deliveries, CancellationToken ct) =>
        {
            if (!CanApprovePrivateOutreach(http, auth)) return Forbidden("Sign in as the owner to review Discord outreach.");
            var origin = await approvals.FindOriginAsync(discussionId, ct);
            if (!CanManageOutreachOrigin(http, auth, origin)) return Results.NotFound();
            var items = new List<object>();
            foreach (var draft in await approvals.ListReviewableAsync(origin!.Id, ct, includeResolved == true))
            {
                if (!DiscordConversationCoordinator.OwnsOutreach(origin, draft)) continue;
                var binding = await bindings.GetAsync(draft.BindingEntityId, ct);
                items.Add(await ProjectOutreachApprovalAsync(draft, binding, deliveries, ct));
            }
            return Results.Ok(new { items });
        }).WithSummary("Lists Discord outreach approvals for one active private Nova discussion. Include resolved decisions with includeResolved=true. Human owner only.");

        group.MapPost("/bindings/{id:guid}/messages/{messageUid}/edit", async (
            Guid id, string messageUid, string discussionId, DiscordOutreachEdit input,
            HttpContext http, IAuthContext auth, DiscordOutreachApprovalStore approvals,
            DiscordBindingStore bindings, DiscordConversationCoordinator conversations,
            DiscordDeliveryStore deliveries, CancellationToken ct) =>
        {
            if (!CanApprovePrivateOutreach(http, auth)) return Forbidden("Sign in as the owner to edit held Discord outreach.");
            var origin = await approvals.FindOriginAsync(discussionId, ct);
            if (!CanManageOutreachOrigin(http, auth, origin)) return Results.NotFound();
            var binding = await bindings.GetAsync(id, ct);
            if (binding is null) return Results.NotFound();
            try
            {
                var draft = await conversations.EditPrivateOutreachAsync(binding, origin!, messageUid,
                    input.Content, input.ExpectedRevision, ct);
                return draft is null ? Results.NotFound()
                    : Results.Ok(await ProjectOutreachApprovalAsync(draft, binding, deliveries, ct));
            }
            catch (Exception ex) when (IsOutreachEndpointFailure(ex))
            {
                return OutreachEndpointFailure(ex);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(128 * 1024))
            .WithSummary("Edits and rechecks one revision of a held outreach draft. It remains private until released by its owner.");

        group.MapPost("/bindings/{id:guid}/messages/{messageUid}/discard", async (
            Guid id, string messageUid, string discussionId, int? expectedRevision,
            HttpContext http, IAuthContext auth, DiscordOutreachApprovalStore approvals,
            DiscordBindingStore bindings, DiscordConversationCoordinator conversations, CancellationToken ct) =>
        {
            if (!CanApprovePrivateOutreach(http, auth)) return Forbidden("Sign in as the owner to discard held Discord outreach.");
            var origin = await approvals.FindOriginAsync(discussionId, ct);
            if (!CanManageOutreachOrigin(http, auth, origin)) return Results.NotFound();
            var binding = await bindings.GetAsync(id, ct);
            if (binding is null) return Results.NotFound();
            try
            {
                var earlier = await conversations.DiscardPrivateOutreachAsync(
                    binding, origin!, messageUid, auth.UserId!, ct, expectedRevision);
                return earlier is null
                    ? Results.NotFound()
                    : Results.Ok(new { messageUid, discarded = true, alreadyDiscarded = earlier.Value });
            }
            catch (Exception ex) when (IsOutreachEndpointFailure(ex))
            {
                return OutreachEndpointFailure(ex);
            }
        }).WithSummary("Discards an open outreach draft from its originating private Nova discussion. Human owner only.");
    }

    private sealed record DiscordOutreachEdit(string Content, int ExpectedRevision);

    private static async Task<object> ProjectOutreachApprovalAsync(
        DiscordOutreachApproval draft, DiscordBinding? binding, DiscordDeliveryStore deliveries, CancellationToken ct)
    {
        var status = draft.DiscardedAt is not null ? "discarded"
            : draft.ReleasedAt is not null ? await deliveries.OutreachDeliveryStateAsync(draft, ct)
            : JsonRead.String(draft.Review, "outcome") == "withheld" ? "review_unavailable" : "held";
        return new
        {
            draft.BindingEntityId,
            draft.MessageUid,
            draft.ChannelId,
            draft.ChannelName,
            draft.ChannelKind,
            draft.GuildId,
            draft.GuildName,
            draft.Generation,
            draft.CreatedAt,
            draft.Revision,
            draft.Prepared.Content,
            draft.Prepared.DeliveryContent,
            deliveryChunks = DiscordMessageChunker.Split(draft.Prepared.DeliveryContent),
            draft.Prepared.OutputAssets,
            originMessageUid = draft.OwnerTurn?.MessageUid,
            originToolUseId = draft.OwnerTurn?.CallId,
            sentinel = draft.Review,
            status,
            statusAt = status == "delivered" ? (DateTimeOffset?)null : draft.DiscardedAt ?? draft.ReleasedAt ?? draft.EditedAt ?? draft.CreatedAt,
            canRelease = draft.IsOpen && binding is not null && draft.Matches(binding),
            canDiscard = draft.IsOpen && draft.ReleasedAt is null,
            releasePending = draft.ReleasedAt is not null && draft.Receipt is null,
        };
    }

    internal static void MapOwnerTurnDraftEndpoint(RouteGroupBuilder group)
    {
        group.MapPost("/outreach/owner-turn-origin", async (
            DiscordOwnerTurnOrigin input, HttpContext http, IAuthContext auth,
            DiscordOutreachApprovalStore approvals, DiscordBotConfigurationStore configs, CancellationToken ct) =>
        {
            if (!DiscordOwnerTurnPolicy.IsRedComputeService(http, auth))
                return Forbidden("An authenticated loopback RedCompute service is required.");
            if (!DiscordOwnerTurnPolicy.IsValidOrigin(input))
                return Results.BadRequest();
            var origin = await approvals.FindOriginAsync(input.DiscussionId, ct);
            if (origin is null || JsonRead.String(origin.Data, "agent") is not { } agentRef)
                return Results.NotFound();
            try
            {
                await DiscordOwnerTurnPolicy.ValidateOriginAsync(origin, input, agentRef, configs.EntityStore, ct);
                return Results.NoContent();
            }
            catch (UnauthorizedAccessException)
            {
                return Results.NotFound();
            }
        }).WithMetadata(new RequestSizeLimitAttribute(4096))
            .WithSummary("Checks the exact private Nova origin for RedCompute draft attribution without returning discussion data.");

        group.MapPost("/outreach/owner-turn-drafts", async (
            DiscordOwnerTurnAdmission input, HttpContext http, IAuthContext auth,
            DiscordConversationCoordinator conversations, CancellationToken ct) =>
        {
            if (!DiscordOwnerTurnPolicy.IsRedComputeService(http, auth))
                return Forbidden("An authenticated loopback RedCompute service is required.");
            try
            {
                var keys = http.Request.Headers["Idempotency-Key"];
                return Results.Ok(await conversations.SubmitOwnerTurnDraftAsync(
                    input, keys.Count == 1 ? keys[0] : null, ct));
            }
            catch (Exception ex) when (IsOutreachEndpointFailure(ex))
            {
                return OutreachEndpointFailure(ex);
            }
        }).WithMetadata(new RequestSizeLimitAttribute(128 * 1024))
            .WithSummary("Version 1 draft-only service admission. Authenticated loopback RedCompute only. A Sentinel hold becomes an owner-reviewable private draft. This endpoint never releases or sends.");
    }

    internal static bool CanManageOutreachOrigin(HttpContext http, IAuthContext auth, LeafEntity? origin)
        => origin is not null && CanApprovePrivateOutreach(http, auth) && SameOwner(origin, auth.UserId);

    internal static bool CanApprovePrivateOutreach(HttpContext http, IAuthContext auth)
    {
        // Like RedLeaf's person-only actions, require an authenticated user session.
        // A loopback request with no credentials can otherwise inherit the admin role.
        var user = http.User;
        var subject = user.FindFirstValue("sub") ?? user.FindFirstValue(ClaimTypes.NameIdentifier);
        return CanReleaseHeldReply(http, auth)
            && user.Identity?.IsAuthenticated == true
            && !string.Equals(user.Identity.AuthenticationType, "LocalDefault", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(user.FindFirstValue("sid"))
            && !user.HasClaim(claim => claim.Type == "token_use")
            && string.Equals(subject, auth.UserId, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(subject, "system", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(subject, "local-user", StringComparison.OrdinalIgnoreCase)
            && subject?.StartsWith("service:", StringComparison.OrdinalIgnoreCase) == false;
    }

    private static bool SameOwner(LeafEntity origin, string? userId)
        => string.Equals(JsonRead.String(origin.Data, "owner_id"), userId, StringComparison.OrdinalIgnoreCase);

    private static async Task<IResult> SubmitPrivateOutreachAsync(
        DiscordBindingMessageRequest request, LeafAgentCaller caller, string discussionId,
        DiscordBinding binding, DiscordOutreachApprovalStore approvals,
        DiscordConversationCoordinator conversations, DiscordReplySubscriptionStore subscriptions,
        DiscordBotService bot, DiscordAgentResolver agents, CancellationToken ct)
    {
        var origin = await approvals.FindOriginAsync(discussionId, ct);
        if (origin is null || !SameOwner(origin, caller.BeneficiaryId)
            || JsonRead.String(origin.Data, "agent") is not { } agentRef
            || (await agents.ResolveAsync(agentRef, ct))?.Id.ToString() is not { } agentId
            || !string.Equals(agentId, caller.ActorEntityId, StringComparison.OrdinalIgnoreCase))
            return Forbidden("This Agent cannot submit Discord outreach from that private discussion.");
        try
        {
            var result = await conversations.SubmitPrivateOutreachAsync(
                binding, origin, caller, request, subscriptions, ct, token => bot.RequireConnectedAsync(binding, token));
            await bot.DrainApprovedOutreachAsync(binding, ct);
            return Results.Ok(new
            {
                ok = true,
                result.BindingId,
                result.ConversationName,
                result.SessionId,
                result.MessageUid,
                replyCallback = result.ReplyCallback is { } callback
                    ? new { callback.DiscussionId, callback.ExpiresAt }
                    : null,
                result.ConversationLead,
            });
        }
        catch (Exception ex) when (IsOutreachEndpointFailure(ex))
        {
            return OutreachEndpointFailure(ex);
        }
    }

    private static bool IsOutreachEndpointFailure(Exception ex)
        => ex is DiscordOutreachConflictException or DiscordConversationLedElsewhereException
            or UnauthorizedAccessException or ArgumentException or InvalidOperationException;

    private static IResult OutreachEndpointFailure(Exception ex)
        => ex switch
        {
            DiscordOutreachConflictException conflict => Results.Conflict(new { error = conflict.Code, message = conflict.Message }),
            DiscordConversationLedElsewhereException led => Results.Conflict(new
            {
                error = "discord_conversation_led_elsewhere",
                message = led.Message,
                conversationLead = DiscordConversationLeadStore.Project(led.Lead, DateTimeOffset.UtcNow),
            }),
            UnauthorizedAccessException => Forbidden(ex.Message),
            ArgumentException => Results.BadRequest(new { error = "invalid_message", message = ex.Message }),
            _ => Results.Json(new { error = "delivery_unavailable", message = ex.Message },
                statusCode: StatusCodes.Status503ServiceUnavailable),
        };
}
