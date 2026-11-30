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

    private static ReviewPromptOutputSchema Schema(params string[] fields)
    {
        var declared = fields.ToDictionary(field => field, _ => (object?)"string", StringComparer.Ordinal);
        ReviewPromptOutputSchema.TryRead(declared, out var schema).ShouldBeTrue();
        return schema.ShouldNotBeNull();
    }
}
