using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Antiphon.Messaging.Teams;

/// <summary>
/// GitHub #183 phase 4: a Microsoft Teams <see cref="IChannelAdapter"/> (a Bot Framework bot) behind the messaging contract v1.1.
/// <list type="bullet">
/// <item><b>Inbound:</b> Teams posts activities to the bot's messaging endpoint; the host validates the Bot Framework JWT and hands
/// each to <see cref="AcceptActivityAsync"/>, and <see cref="ReceiveAsync"/> yields them. A message is text (mentions of the bot
/// stripped); an Adaptive Card <c>Action.Submit</c> (or an <c>adaptiveCard/action</c> invoke) on an ask's card becomes
/// <see cref="ChannelMessage.Action"/>, with the card's reason input. The sender is the Azure AD object id in the tenant.</item>
/// <item><b>Outbound:</b> text is a markdown message; an ask (<see cref="ChannelReply.Ask"/>) is an Adaptive Card with one
/// <c>Action.Submit</c> per action and a reason box when an action needs one. A newer version of an ask updates the card in place
/// (<c>PUT .../activities/{id}</c>), by <see cref="ChannelReply.EditMessageId"/> or the message this adapter posted for it.</item>
/// </list>
/// Tokens come from the client-credentials flow and are never logged.
/// </summary>
public sealed partial class TeamsChannelAdapter : IChannelAdapter, IAsyncDisposable
{
    public const string ChannelKey = "teams";
    private const int MaxText = 28_000;
    private const string CardContentType = "application/vnd.microsoft.card.adaptive";

    private readonly HttpClient _http;
    private readonly TeamsSettings _settings;
    private readonly ILogger<TeamsChannelAdapter> _logger;
    private readonly System.Threading.Channels.Channel<ChannelMessage> _inbound = System.Threading.Channels.Channel.CreateUnbounded<ChannelMessage>();
    private readonly ConcurrentDictionary<string, string> _serviceUrls = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _askMessages = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    public TeamsChannelAdapter(HttpClient http, TeamsSettings settings, ILogger<TeamsChannelAdapter> logger)
    {
        _http = http;
        _settings = settings;
        _logger = logger;
    }

    public string Channel => ChannelKey;

    public ChannelCapabilities Capabilities { get; } = new()
    {
        Channel = ChannelKey, Mentions = true, Edit = true, Threads = true, MarkdownFlavor = "markdown", MaxTextLength = MaxText,
    };

    public async IAsyncEnumerable<ChannelMessage> ReceiveAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var message in _inbound.Reader.ReadAllAsync(cancellationToken))
            yield return message;
    }

    /// <summary>
    /// The bot's messaging endpoint: one Bot Framework activity as JSON. Call it only after validating the request's Bot Framework
    /// JWT. Returns the normalized message (also yielded by <see cref="ReceiveAsync"/>), or null when the activity is ignored (not a
    /// message or a card action, or from a tenant not allowed).
    /// </summary>
    public async Task<ChannelMessage?> AcceptActivityAsync(string activityJson, CancellationToken cancellationToken)
    {
        var message = Normalize(activityJson);
        if (message is not null)
            await _inbound.Writer.WriteAsync(message, cancellationToken);
        return message;
    }

    public async Task<SendResult> SendAsync(ChannelReply reply, CancellationToken cancellationToken)
    {
        var (serviceUrl, conversationId) = ResolveTarget(reply);
        if (string.IsNullOrEmpty(conversationId))
            return SendResult.Failed("Reply has no ConversationId or ReplyHandle.");
        if (reply.Text is null)
            return SendResult.Failed(reply.Attachments.Count > 0 ? "The Teams adapter does not send attachments yet." : "Reply has no text.");

        var activity = Activity(reply);
        var askKey = reply.Ask is { } ask ? $"{conversationId}|{ask.Id}" : null;
        var editId = reply.EditMessageId ?? (askKey is not null && _askMessages.TryGetValue(askKey, out var remembered) ? remembered : null);
        if (editId is not null)
        {
            var updated = await CallAsync(HttpMethod.Put, $"{Base(serviceUrl)}/v3/conversations/{Uri.EscapeDataString(conversationId)}/activities/{Uri.EscapeDataString(editId)}",
                WithId(activity, editId), editId, cancellationToken);
            if (updated.Ok)
            {
                if (askKey is not null)
                    _askMessages[askKey] = editId;
                return updated;
            }

            _logger.LogInformation("[teams] updating the ask's card failed ({Error}); posting a new one", updated.Error);
        }

        var posted = await CallAsync(HttpMethod.Post, $"{Base(serviceUrl)}/v3/conversations/{Uri.EscapeDataString(conversationId)}/activities",
            activity, null, cancellationToken);
        if (posted.Ok && askKey is not null && posted.ChannelMessageId is { Length: > 0 } id)
            _askMessages[askKey] = id;
        return posted;
    }

    public ValueTask DisposeAsync()
    {
        _inbound.Writer.TryComplete();
        _tokenGate.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---- inbound ----

    private ChannelMessage? Normalize(string json)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            _logger.LogWarning("[teams] an activity that is not JSON was ignored");
            return null;
        }

        var type = Str(root?["type"]);
        if (root is null || (type != "message" && !(type == "invoke" && Str(root["name"]) == "adaptiveCard/action")))
            return null;
        var conversation = root["conversation"] as JsonObject;
        var conversationId = Str(conversation?["id"]);
        if (string.IsNullOrEmpty(conversationId))
            return null;
        var tenant = Str(conversation?["tenantId"]) ?? Str(root["channelData"]?["tenant"]?["id"]);
        if (_settings.AllowedTenantIds.Length > 0 && (tenant is null || !_settings.AllowedTenantIds.Contains(tenant, StringComparer.OrdinalIgnoreCase)))
        {
            _logger.LogWarning("[teams] an activity from a tenant not allowed was ignored");
            return null;
        }

        if (Str(root["serviceUrl"]) is { Length: > 0 } serviceUrl)
            _serviceUrls[conversationId] = serviceUrl;
        var from = root["from"] as JsonObject;
        var fromId = Str(from?["id"]) ?? "";
        var name = Str(from?["name"]);
        var data = type == "invoke" ? root["value"]?["action"]?["data"] : root["value"];
        ChannelAction? action = null;
        if (data is JsonObject submitted && Str(submitted["antiphonAsk"]) is { Length: > 0 } askId && Str(submitted["actionId"]) is { Length: > 0 } actionId)
        {
            action = new ChannelAction
            {
                AskId = askId, ActionId = actionId, Version = Int(submitted["version"]),
                Reason = Str(submitted["reason"]) is { } reason && !string.IsNullOrWhiteSpace(reason) ? reason.Trim() : null,
            };
        }

        var timestamp = DateTimeOffset.TryParse(Str(root["timestamp"]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : DateTimeOffset.UtcNow;
        return new ChannelMessage
        {
            Id = Guid.NewGuid().ToString("N"),
            Channel = ChannelKey,
            ChannelMessageId = Str(root["id"]) ?? Guid.NewGuid().ToString("N"),
            Conversation = new Conversation
            {
                Id = conversationId,
                Kind = Str(conversation?["conversationType"]) switch { "personal" => ConversationKind.Direct, "channel" => ConversationKind.Channel, _ => ConversationKind.Group },
                Title = Str(conversation?["name"]),
            },
            Author = new Participant { Id = fromId, DisplayName = name, IsSelf = _settings.BotId is { Length: > 0 } bot && fromId == bot },
            Timestamp = timestamp,
            Text = action is null ? StripMentions(Str(root["text"])) : null,
            ReplyTo = Str(root["replyToId"]) is { Length: > 0 } replyTo ? new ReplyReference { ChannelMessageId = replyTo } : null,
            ReplyHandle = $"{Str(root["serviceUrl"]) ?? _settings.ServiceUrl}|{conversationId}",
            Raw = JsonDocument.Parse(json).RootElement.Clone(),
            Action = action,
            Sender = new VerifiedSender { ProviderUserId = Str(from?["aadObjectId"]) ?? fromId, DisplayName = name, Workspace = tenant },
        };
    }

    private static string? StripMentions(string? text) => text is null ? null : MentionTag().Replace(text, "").Trim();

    [GeneratedRegex("<at>.*?</at>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex MentionTag();

    // ---- outbound ----

    private (string ServiceUrl, string ConversationId) ResolveTarget(ChannelReply reply)
    {
        // The handle from an inbound activity is "serviceUrl|conversationId"; a bare conversation id uses the remembered service URL.
        var raw = !string.IsNullOrEmpty(reply.ReplyHandle) ? reply.ReplyHandle : reply.ConversationId;
        if (string.IsNullOrEmpty(raw))
            return (_settings.ServiceUrl, "");
        var bar = raw.LastIndexOf('|');
        if (bar > 0)
            return (raw[..bar], raw[(bar + 1)..]);
        return (_serviceUrls.TryGetValue(raw, out var known) ? known : _settings.ServiceUrl, raw);
    }

    /// <summary>A message activity: markdown text, or for an ask an Adaptive Card with its actions.</summary>
    internal static JsonObject Activity(ChannelReply reply)
    {
        var text = reply.Text is { Length: > MaxText } long_ ? long_[..MaxText] : reply.Text ?? "";
        var activity = new JsonObject { ["type"] = "message" };
        if (reply.ReplyToMessageId is { Length: > 0 } replyTo)
            activity["replyToId"] = replyTo;
        if (reply.Ask is not { } ask)
        {
            activity["text"] = text;
            activity["textFormat"] = "markdown";
            return activity;
        }

        var actions = reply.Actions ?? [];
        var body = new JsonArray { new JsonObject { ["type"] = "TextBlock", ["text"] = text, ["wrap"] = true } };
        if (actions.Any(a => a.NeedsReason))
        {
            body.Add(new JsonObject
            {
                ["type"] = "Input.Text", ["id"] = "reason", ["isMultiline"] = true,
                ["placeholder"] = "Reason, for " + string.Join(", ", actions.Where(a => a.NeedsReason).Select(a => a.Label)),
            });
        }

        var buttons = new JsonArray();
        foreach (var action in actions)
        {
            buttons.Add(new JsonObject
            {
                ["type"] = "Action.Submit",
                ["title"] = action.Label,
                ["style"] = action.Style switch { "primary" => "positive", "danger" => "destructive", _ => "default" },
                ["data"] = new JsonObject { ["antiphonAsk"] = ask.Id, ["version"] = ask.Version, ["actionId"] = action.Id },
            });
        }

        activity["attachments"] = new JsonArray
        {
            new JsonObject
            {
                ["contentType"] = CardContentType,
                ["content"] = new JsonObject
                {
                    ["type"] = "AdaptiveCard", ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json", ["version"] = "1.4",
                    ["body"] = body, ["actions"] = buttons,
                },
            },
        };
        return activity;
    }

    private static JsonObject WithId(JsonObject activity, string id)
    {
        var copy = (JsonObject)activity.DeepClone();
        copy["id"] = id;
        return copy;
    }

    private async Task<SendResult> CallAsync(HttpMethod method, string url, JsonObject activity, string? knownId, CancellationToken ct)
    {
        var token = await TokenAsync(ct);
        if (token is null)
            return SendResult.Failed("No Bot Framework token (check Teams:AppId and Teams:AppPassword).");
        using var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(activity.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return SendResult.Failed($"Teams answered {(int)response.StatusCode}.");
            var id = knownId;
            if (!string.IsNullOrWhiteSpace(body) && JsonNode.Parse(body) is JsonObject answer && Str(answer["id"]) is { Length: > 0 } returned)
                id = returned;
            return SendResult.Sent(id);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return SendResult.Failed($"Teams could not be reached ({e.GetType().Name}).");
        }
    }

    private async Task<string?> TokenAsync(CancellationToken ct)
    {
        if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires)
            return _token;
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token is not null && DateTimeOffset.UtcNow < _tokenExpires)
                return _token;
            using var response = await _http.PostAsync(_settings.TokenUrl, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials", ["client_id"] = _settings.AppId, ["client_secret"] = _settings.AppPassword, ["scope"] = _settings.Scope,
            }), ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("[teams] the token endpoint answered {Status}", (int)response.StatusCode);
                return null;
            }

            var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct)) as JsonObject;
            _token = Str(answer?["access_token"]);
            var seconds = Int(answer?["expires_in"]) ?? 3600;
            _tokenExpires = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, seconds - 300));
            return _token;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("[teams] the token endpoint could not be reached ({Error})", e.GetType().Name);
            return null;
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static string Base(string serviceUrl) => serviceUrl.TrimEnd('/');

    private static string? Str(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node is JsonValue other ? other.ToJsonString().Trim('"') : null;

    private static int? Int(JsonNode? node) =>
        node is JsonValue value && (value.TryGetValue<int>(out var number) || (value.TryGetValue<string>(out var text) && int.TryParse(text, out number)))
            ? number
            : null;
}
