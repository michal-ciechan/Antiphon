using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Review.Workflows;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public class ReviewPromptOutputSchemaTests
{
    [Test]
    public void Prompt_schema_accepts_each_declared_string_once()
    {
        var schema = Schema("summary", "risk");
        var accepted = schema.TryParse(
            """{"risk":"Low","summ\u0061ry":"One line\r\nSecond line"}""", out var values);

        accepted.ShouldBeTrue("a complete flat object of declared strings should be accepted");
        values.ShouldNotBeNull();
        values.Keys.ShouldBe(["summary", "risk"]);
        values["summary"].ShouldBe("One line\nSecond line");
        values["risk"].ShouldBe("Low");
    }

    [Test]
    [Arguments("{}")]
    [Arguments("""{"summary":"One"}""")]
    [Arguments("""{"summary":"One","summary":"Two","risk":"Low"}""")]
    [Arguments("""{"summary":"One","summ\u0061ry":"Two","risk":"Low"}""")]
    [Arguments("""{"summary":"One","risk":"Low","extra":"Unexpected"}""")]
    [Arguments("""{"summary":" \t\u2003","risk":"Low"}""")]
    [Arguments("""{"summary":{"text":"One"},"risk":"Low"}""")]
    [Arguments("""{"summary":["One"],"risk":"Low"}""")]
    [Arguments("""{"summary":true,"risk":"Low"}""")]
    [Arguments("""{"summary":null,"risk":"Low"}""")]
    [Arguments("""{"Summary":"One","risk":"Low"}""")]
    [Arguments("""{"summary":"\uD800","risk":"Low"}""")]
    [Arguments("""{"summary":"One","risk":"Low"} extra text""")]
    [Arguments("""Here is the result: {"summary":"One","risk":"Low"}""")]
    [Arguments("""[{"summary":"One","risk":"Low"}]""")]
    public void Prompt_schema_rejects_invalid_responses(string json)
    {
        Schema("summary", "risk").TryParse(json, out var values).ShouldBeFalse();
        values.ShouldBeNull();
    }

    [Test]
    public void Prompt_schema_bounds_decoded_unicode_characters()
    {
        var schema = Schema("summary");
        var atLimit = new string('x', 1_999) + "\U0001F680";
        schema.TryParse(JsonSerializer.Serialize(new { summary = atLimit }), out var values).ShouldBeTrue();
        values.ShouldNotBeNull()["summary"].ShouldBe(atLimit);

        schema.TryParse(JsonSerializer.Serialize(new { summary = atLimit + "x" }), out var oversized).ShouldBeFalse();
        oversized.ShouldBeNull();
        schema.TryParse("{\"summary\":\"" + '\uD800' + "\"}", out _).ShouldBeFalse();
    }

    [Test]
    public void Prompt_schema_bounds_serialized_output_in_bytes()
    {
        const int limit = 8_192;
        var schema = Schema("a", "b", "c", "d", "tail");
        var fields = schema.Fields.ToDictionary(name => name, _ => new string('x', 2_000), StringComparer.Ordinal);
        fields["tail"] = "";
        fields["tail"] = new string('x', limit - JsonSerializer.SerializeToUtf8Bytes(fields).Length);

        var atLimit = JsonSerializer.Serialize(fields);
        Encoding.UTF8.GetByteCount(atLimit).ShouldBe(limit);
        schema.TryParse(atLimit, out var values).ShouldBeTrue();
        values.ShouldNotBeNull()["tail"].ShouldBe(fields["tail"]);

        fields["tail"] += "x";
        schema.TryParse(JsonSerializer.Serialize(fields), out _).ShouldBeFalse();

        // The response fits before serialization escapes each non-ASCII character.
        var compactUnicode = "{\"summary\":\"" + new string('\u00e9', 1_400) + "\"}";
        Encoding.UTF8.GetByteCount(compactUnicode).ShouldBeLessThan(limit);
        Schema("summary").TryParse(compactUnicode, out _).ShouldBeFalse();
    }

    [Test]
    public void Prompt_schema_requires_one_to_eight_string_identifiers()
    {
        var fields = Enumerable.Range(1, 8).Select(index => $"field-{index}").ToArray();
        var schema = Schema(fields);
        var response = fields.ToDictionary(field => field, field => field, StringComparer.Ordinal);
        schema.TryParse(JsonSerializer.Serialize(response), out var values).ShouldBeTrue();
        values.ShouldNotBeNull().Keys.ShouldBe(fields);

        var invalid = new object?[]
        {
            null,
            new[] { "summary" },
            new Dictionary<string, object?>(),
            Enumerable.Range(1, 9).ToDictionary(index => $"field{index}", _ => (object?)"string"),
            new Dictionary<string, object?> { [new string('x', 65)] = "string" },
            new Dictionary<string, object?> { ["1summary"] = "string" },
            new Dictionary<string, object?> { ["summary.text"] = "string" },
            new Dictionary<string, object?> { ["summary"] = "number" },
        };
        foreach (var item in invalid)
        {
            ReviewPromptOutputSchema.TryRead(item, out var rejected).ShouldBeFalse();
            rejected.ShouldBeNull();
        }
    }

    private static ReviewPromptOutputSchema Schema(params string[] fields)
    {
        var declared = fields.ToDictionary(field => field, _ => (object?)"string", StringComparer.Ordinal);
        ReviewPromptOutputSchema.TryRead(declared, out var schema).ShouldBeTrue();
        return schema.ShouldNotBeNull();
    }
}
