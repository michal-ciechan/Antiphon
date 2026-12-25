using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Antiphon.Messaging.Tests.FakeTeams;

/// <summary>
/// GitHub #183 phase 4: an in-process fake of the Bot Framework surface the Teams adapter calls. It covers the client-credentials
/// token endpoint and the Bot Connector's <c>POST /v3/conversations/{id}/activities</c> (send) and
/// <c>PUT /v3/conversations/{id}/activities/{activityId}</c> (update). Sends need the token it issued. An update of an activity it
/// never posted is a 404, as in real Teams. No real tenant is involved, and the credentials are test values.
/// </summary>
public sealed class FakeTeamsServer : IAsyncDisposable
{
    public const string AppId = "00000000-0000-0000-0000-00000000a11d";
    public const string AppPassword = "test-only-teams-app-password";

    private readonly WebApplication _app;
    private readonly object _gate = new();
    private readonly List<TeamsActivity> _sent = [];
    private readonly List<TeamsActivity> _updated = [];
    private readonly List<string> _issued = [];
    private int _nextId = 1;

    public string BaseUrl { get; private set; } = "";
    public string TokenUrl => BaseUrl + "/botframework/token";
    public string ServiceUrl => BaseUrl + "/teams/";

    public int TokenCalls { get; private set; }

    public IReadOnlyList<TeamsActivity> SentActivities
    {
        get { lock (_gate) return _sent.ToList(); }
    }

    public IReadOnlyList<TeamsActivity> UpdatedActivities
    {
        get { lock (_gate) return _updated.ToList(); }
    }

    public FakeTeamsServer()
    {
        var builder = WebApplication.CreateSlimBuilder();
        KestrelLoopback.ListenEphemeral(builder.WebHost);
        builder.Logging.ClearProviders();
        _app = builder.Build();
        Map(_app);
    }

    public async Task StartAsync()
    {
        await _app.StartAsync();
        BaseUrl = KestrelLoopback.BoundUrl(_app);
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    /// <summary>A personal-chat text message from a user, as Teams posts it to the bot's endpoint.</summary>
    public string MessageActivity(string conversationId, string aadObjectId, string text, string tenantId = "tenant-1", string? id = null) =>
        Activity(conversationId, aadObjectId, tenantId, id).Also(a => a["text"] = text).ToJsonString();

    /// <summary>An <c>Action.Submit</c> on an ask's card: the card's data merged with its inputs, replying to the card's activity.</summary>
    public string SubmitActivity(string conversationId, string aadObjectId, string cardActivityId, string askId, int version, string actionId,
        string? reason = null, string tenantId = "tenant-1") =>
        Activity(conversationId, aadObjectId, tenantId, null).Also(a =>
        {
            a["replyToId"] = cardActivityId;
            var value = new JsonObject { ["antiphonAsk"] = askId, ["version"] = version, ["actionId"] = actionId };
            if (reason is not null)
                value["reason"] = reason;
            a["value"] = value;
        }).ToJsonString();

    private JsonObject Activity(string conversationId, string aadObjectId, string tenantId, string? id) => new()
    {
        ["type"] = "message",
        ["id"] = id ?? $"in-{Guid.NewGuid():N}",
        ["timestamp"] = "2026-12-08T15:00:00Z",
        ["serviceUrl"] = ServiceUrl,
        ["channelId"] = "msteams",
        ["from"] = new JsonObject { ["id"] = $"29:{aadObjectId}", ["name"] = "Fiona", ["aadObjectId"] = aadObjectId },
        ["conversation"] = new JsonObject { ["id"] = conversationId, ["conversationType"] = "personal", ["tenantId"] = tenantId },
        ["recipient"] = new JsonObject { ["id"] = "28:bot", ["name"] = "Antiphon" },
        ["channelData"] = new JsonObject { ["tenant"] = new JsonObject { ["id"] = tenantId } },
    };

    private void Map(WebApplication app)
    {
        app.MapPost("/botframework/token", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            TokenCalls++;
            if (form["grant_type"] != "client_credentials" || form["client_id"] != AppId || form["client_secret"] != AppPassword)
                return Results.Json(new JsonObject { ["error"] = "invalid_client" }, statusCode: 401);
            var token = $"fake-teams-token-{TokenCalls}";
            lock (_gate)
                _issued.Add(token);
            return Results.Json(new JsonObject { ["token_type"] = "Bearer", ["expires_in"] = 3600, ["access_token"] = token });
        });

        app.MapPost("/teams/v3/conversations/{conversationId}/activities", async (string conversationId, HttpContext ctx) =>
        {
            if (!Authorized(ctx))
                return Results.StatusCode(401);
            var body = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject ?? new JsonObject();
            string id;
            lock (_gate)
            {
                id = $"act-{_nextId++}";
                _sent.Add(new TeamsActivity(conversationId, id, body));
            }

            return Results.Json(new JsonObject { ["id"] = id }, statusCode: 201);
        });

        app.MapPut("/teams/v3/conversations/{conversationId}/activities/{activityId}", async (string conversationId, string activityId, HttpContext ctx) =>
        {
            if (!Authorized(ctx))
                return Results.StatusCode(401);
            var body = await JsonNode.ParseAsync(ctx.Request.Body) as JsonObject ?? new JsonObject();
            lock (_gate)
            {
                if (!_sent.Any(s => s.ConversationId == conversationId && s.Id == activityId))
                    return Results.Json(new JsonObject { ["error"] = new JsonObject { ["code"] = "ActivityNotFound" } }, statusCode: 404);
                _updated.Add(new TeamsActivity(conversationId, activityId, body));
            }

            return Results.Json(new JsonObject { ["id"] = activityId });
        });
    }

    private bool Authorized(HttpContext ctx)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        lock (_gate)
            return header.StartsWith("Bearer ", StringComparison.Ordinal) && _issued.Contains(header["Bearer ".Length..]);
    }
}

public sealed record TeamsActivity(string ConversationId, string Id, JsonObject Body);

internal static class JsonObjectExtensions
{
    public static JsonObject Also(this JsonObject node, Action<JsonObject> change)
    {
        change(node);
        return node;
    }
}
