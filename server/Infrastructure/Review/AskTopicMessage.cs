using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Confluent.Kafka;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// GitHub #183 phase 4: one <c>ask.*</c> outbox event as the <c>antiphon.asks</c> integrator topic carries it
/// (docs/messaging/asks-topic.md). A CloudEvent keyed <c>ask:&lt;id&gt;</c> (so one ask's events stay in order) whose data is
/// <c>{ ask, added }</c>: <c>ask</c> is the full ask (subject, actions, recipients, state, answer, expiry and the whole thread) and
/// <c>added</c> the thread lines this change added. Always JSON.
/// </summary>
internal static class AskTopicMessage
{
    public const string Schema = "antiphon.asks.v1";
    public const string Source = "/antiphon/asks";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsAskEvent(string type) => type.StartsWith("ask.", StringComparison.Ordinal);

    public static Message<string, byte[]> Build(ReviewOutboxMessage row)
    {
        var change = JsonNode.Parse(row.Data) as JsonObject ?? new JsonObject();
        var added = change["thread"]?.DeepClone() ?? new JsonArray();
        var history = change["history"];
        change.Remove("history");
        // An event written before the full thread was captured carries only the added lines.
        change["thread"] = history is JsonArray { Count: > 0 } full ? full.DeepClone() : added.DeepClone();
        var askId = change["id"]?.GetValue<string>() ?? "";
        var key = row.PartitionKey ?? $"ask:{askId}";
        var envelope = new JsonObject
        {
            ["specversion"] = "1.0",
            ["id"] = row.Id.ToString("D"),
            ["source"] = Source,
            ["type"] = row.Type,
            ["time"] = JsonSerializer.SerializeToNode(row.OccurredAt, Json),
            ["subject"] = key,
            ["datacontenttype"] = ReviewEventWire.JsonContentType,
            ["dataschema"] = $"urn:{Schema}",
            ["data"] = new JsonObject { ["ask"] = change, ["added"] = added },
        };
        return new Message<string, byte[]>
        {
            Key = key,
            Headers = new Headers
            {
                { "content-type", Encoding.UTF8.GetBytes(ReviewEventWire.JsonContentType) },
                { "ce_type", Encoding.UTF8.GetBytes(row.Type) },
                { "ce_id", Encoding.UTF8.GetBytes(row.Id.ToString("D")) },
                { "schema_version", Encoding.UTF8.GetBytes("1") },
            },
            Value = Encoding.UTF8.GetBytes(envelope.ToJsonString(Json)),
        };
    }
}
