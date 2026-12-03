using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Review.Events.MessagePack.Tests;

[Category("Unit")]
public sealed class ReviewEventWireTests
{
    [Test]
    public void Both_formats_decode_the_same_envelope()
    {
        const string json = """
            {"specversion":"1.0","type":"review.node.completed","data":{"change":{"count":42,"text":"日本語","list":[true,null,0.25]}}}
            """;
        var codec = new ReviewEventMessagePack();
        var encoded = ReviewEventWire.Encode(json, codec);
        (encoded[0] & 0xF0).ShouldBe(0x80);
        using var packed = ReviewEventWire.Decode(encoded, ReviewEventWire.MessagePackContentType, codec);
        using var plain = ReviewEventWire.Decode(ReviewEventWire.Encode(json, null), null, null);
        JsonNode.DeepEquals(JsonNode.Parse(packed.RootElement.GetRawText()),
            JsonNode.Parse(plain.RootElement.GetRawText())).ShouldBeTrue();
    }

    [Test]
    public void Topic_override_wins_over_the_default_format()
    {
        var settings = new ReviewKafkaEventSettings();
        settings.UsesMessagePackFor("review").ShouldBeFalse();
        settings.TopicFormats["compact"] = "msgpack";
        settings.UsesMessagePack.ShouldBeTrue();
        settings.UsesMessagePackFor("compact").ShouldBeTrue();
        settings.UsesMessagePackFor("review").ShouldBeFalse();
        settings.Format = "msgpack";
        settings.TopicFormats["review"] = "json";
        settings.UsesMessagePackFor("review").ShouldBeFalse();
        settings.UsesMessagePackFor("fallback").ShouldBeTrue();
    }
}
