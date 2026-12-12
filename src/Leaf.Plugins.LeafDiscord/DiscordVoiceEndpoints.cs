using Leaf.Sdk.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Leaf.Plugins.LeafDiscord;

public static partial class DiscordEndpoints
{
    private static void MapVoice(RouteGroupBuilder group)
    {
        group.MapGet("/voice/destinations", async (Guid agentId, HttpContext http, IAuthContext auth,
            DiscordBotConfigurationStore configurations, DiscordAgentResolver agents, DiscordBotService bots,
            CancellationToken ct) =>
        {
            if (!CanControlVoice(http, auth)) return Forbidden("Voice controls require the signed-in owner or administrator.");
            var items = new List<object>();
            foreach (var config in await configurations.ListAsync(ct))
            {
                if (!await IsVoiceBotAsync(config, agentId, auth, agents, ct)) continue;
                foreach (var target in bots.VoiceDestinations(config.EntityId))
                    items.Add(new { botId = config.EntityId, target.GuildId, target.Server, target.IconUrl,
                        target.ChannelId, target.Channel, target.Unavailable });
            }
            return Results.Ok(new { items });
        }).WithSummary("Lists voice channels for the selected Agent's connected Discord bots.");

        group.MapPost("/voice/calls", async (VoiceJoin join, HttpContext http, IAuthContext auth,
            DiscordBotConfigurationStore configurations, DiscordAgentResolver agents, DiscordVoiceCalls calls,
            CancellationToken ct) =>
        {
            if (!CanControlVoice(http, auth)) return Forbidden("Voice controls require a signed-in owner.");
            var config = await configurations.GetAsync(join.BotId, ct);
            if (config == null || !await IsVoiceBotAsync(config, join.AgentId, auth, agents, ct))
                return Forbidden("This bot is unavailable to the selected Agent.");
            try
            {
                var call = await calls.StartAsync(auth.UserId!, config, join, ct);
                return Results.Ok(new { call.Id });
            }
            catch (ArgumentException) { return Results.BadRequest(new { message = "Invalid voice channel." }); }
            catch (InvalidOperationException)
            { return Results.Conflict(new { message = "The bot or channel is no longer available." }); }
            catch (HttpRequestException)
            { return Results.Json(new { message = "The server speech service is unavailable." }, statusCode: 503); }
        }).WithSummary("Join an authorized Discord voice channel with the selected Agent's bot.");

        group.MapPost("/voice/calls/{id}/poll", (string id, long after, HttpContext http,
            IAuthContext auth, DiscordVoiceCalls calls) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            if (!CanControlVoice(http, auth)) return Forbidden("Voice controls require a signed-in owner.");
            var call = calls.Find(auth.UserId!, id);
            return call == null ? Results.NotFound() : Results.Ok(call.Poll(after));
        }).WithSummary("Renew the active controller lease and read new attributed captions.");

        group.MapPost("/voice/calls/{id}/listening", (string id, bool paused, HttpContext http,
            IAuthContext auth, DiscordVoiceCalls calls) =>
        {
            if (!CanControlVoice(http, auth)) return Forbidden("Voice controls require a signed-in owner.");
            var call = calls.Find(auth.UserId!, id);
            if (call == null) return Results.NotFound();
            call.SetPaused(paused);
            return Results.Ok(new { paused });
        }).WithSummary("Pause or resume the bot's voice input.");

        group.MapPost("/voice/calls/{id}/leave", (string id, HttpContext http,
            IAuthContext auth, DiscordVoiceCalls calls) =>
        {
            if (!CanControlVoice(http, auth)) return Forbidden("Voice controls require a signed-in owner.");
            calls.Find(auth.UserId!, id)?.Life.Cancel();
            return Results.Ok(new { closed = true });
        }).WithSummary("End a Discord voice call and discard pending playback.");
    }

    internal static bool CanControlVoice(HttpContext http, IAuthContext auth)
    {
        if (!IsAdmin(auth) || string.IsNullOrWhiteSpace(auth.UserId)
            || http.User.Identity?.IsAuthenticated != true
            || http.User.Identity.AuthenticationType == "LocalDefault") return false;
        if (!string.Equals(http.User.FindFirst("token_use")?.Value, "execution", StringComparison.OrdinalIgnoreCase))
            return CanApprovePrivateOutreach(http, auth);
        // Nova browser requests bear a signed app execution identity. An Agent,
        // automation or Discord conversation must never be able to start a call.
        var raw = http.User.FindFirst("execution_identity")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(raw);
            var root = document.RootElement;
            return root.GetProperty("app").GetProperty("id").GetString() == "nova"
                && root.GetProperty("actor").GetProperty("kind").GetString() == "app"
                && root.GetProperty("beneficiary").GetProperty("kind").GetString() == "user"
                && root.GetProperty("beneficiary").GetProperty("id").GetString() == auth.UserId
                && root.GetProperty("context").EnumerateArray().Any(x => x.GetProperty("kind").GetString() == "browser");
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or System.Text.Json.JsonException)
        { return false; }
    }

    internal static async Task<bool> IsVoiceBotAsync(LeafDiscordConfig config, Guid agentId,
        IAuthContext auth, DiscordAgentResolver agents, CancellationToken ct)
        => config.Enabled && CanManageBot(auth, config)
            && (await agents.ResolveAsync(config.AgentId, ct))?.Id == agentId;
}
