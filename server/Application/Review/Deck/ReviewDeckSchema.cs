using System.Text.Json;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: the published schema of the deck's story JSON (JSON Schema 2020-12, served at <c>GET /api/review-decks/schema</c>),
/// and a validator for the rules it states. <c>$defs/answer</c> is the part the model writes (summary, flows, questions, rollout); the
/// deck node uses it as its output schema, so an answer that breaks it is a schema failure and the chain tries its next entry.
/// </summary>
public static class ReviewDeckSchema
{
    public const int Version = 1;
    public static readonly IReadOnlyList<string> Layouts = ["single", "two", "two-even"];
    public static readonly IReadOnlyList<string> Labels = ["verified", "documented", "inferred", "missing"];

    /// <summary>GitHub #316: the label of a check question no finding answers (written by code, never by the model).</summary>
    public const string CheckLabel = "check";

    /// <summary>GitHub #316: the labels a stored story may carry: the model's, and <see cref="CheckLabel"/>.</summary>
    public static readonly IReadOnlyList<string> StoryLabels = [.. Labels, CheckLabel];
    public static readonly IReadOnlyList<string> BlockTypes = ["summary", "files", "flow", "hunk", "question", "tests", "plan", "card", "prs", "image"];
    public static readonly IReadOnlyList<string> NodeStates = ["added", "changed", "removed", "same"];
    public static readonly IReadOnlyList<string> RiskLevels = ["low", "medium", "high"];
    public static readonly IReadOnlyList<string> QuestionLevels = ["blocker", "major", "minor", "nit", "check", "question"];

    public const string Json = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "$id": "https://antiphon.dev/schemas/review-deck-story/1",
          "title": "Antiphon PR explainer deck story",
          "type": "object",
          "required": ["version", "pr", "slides"],
          "properties": {
            "version": { "const": 1 },
            "kind": { "enum": ["release", "summary", "linked", "release-range", "finding", null] },
            "prs": { "type": "array", "description": "GitHub #219: a deck over several pull requests, each at its pinned head SHA." },
            "prompts": { "type": "object", "description": "GitHub #220: the deck prompt version and the layer that supplied the style and the slide text." },
            "pending": { "type": "array", "items": { "type": "integer", "minimum": 0 }, "description": "GitHub #218: 0-based slides an outline-first deck writes when they are opened." },
            "diffCoverage": { "$ref": "#/$defs/diffCoverage", "description": "Files in the whole-deck or outline deck.diff input." },
            "pr": {
              "type": "object",
              "required": ["host", "repo", "title", "baseSha", "headSha", "chips"],
              "properties": {
                "host": { "type": "string" },
                "repo": { "type": "string" },
                "number": { "type": ["integer", "null"] },
                "title": { "type": "string" },
                "baseSha": { "type": "string" },
                "headSha": { "type": "string" },
                "author": { "type": ["string", "null"] },
                "url": { "type": ["string", "null"] },
                "focusFile": { "type": ["string", "null"] },
                "chips": { "type": "array", "items": { "type": "object", "required": ["label", "tone"],
                  "properties": { "label": { "type": "string" }, "tone": { "enum": ["ok", "info", "warn", "risk"] } } } }
              }
            },
            "slides": {
              "type": "array", "minItems": 1,
              "items": {
                "type": "object",
                "required": ["kicker", "title", "layout", "columns"],
                "properties": {
                  "kicker": { "type": "string" },
                  "title": { "type": "string" },
                  "diffCoverage": { "$ref": "#/$defs/diffCoverage", "description": "A slide call's coverage when different from the deck's." },
                  "layout": { "enum": ["single", "two", "two-even"] },
                  "columns": { "type": "array", "minItems": 1, "items": { "type": "array", "items": { "$ref": "#/$defs/block" } } }
                }
              }
            }
          },
          "$defs": {
            "diffCoverage": {
              "type": "array", "items": { "type": "object", "required": ["path", "state"],
                "properties": { "path": { "type": "string" }, "state": { "enum": ["full", "headers", "summarised", "noText"] } } }
            },
            "text": { "type": "object", "required": ["text", "label"],
              "properties": { "text": { "type": "string" }, "label": { "enum": ["verified", "documented", "inferred", "missing", "check"] } } },
            "ref": { "type": "object", "required": ["path", "line", "inDiff"],
              "properties": { "path": { "type": "string" }, "line": { "type": "integer", "minimum": 1 }, "inDiff": { "type": "boolean" }, "repo": { "type": ["string", "null"] } } },
            "block": {
              "type": "object",
              "required": ["type"],
              "properties": { "type": { "enum": ["summary", "files", "flow", "hunk", "question", "tests", "plan", "card", "prs", "image"] } },
              "allOf": [
                { "if": { "properties": { "type": { "const": "summary" } } }, "then": { "required": ["headline", "why", "points", "totals", "risk"] } },
                { "if": { "properties": { "type": { "const": "files" } } }, "then": { "required": ["paths"] } },
                { "if": { "properties": { "type": { "const": "flow" } } }, "then": { "required": ["id", "title", "nodes", "edges"],
                  "properties": { "nodes": { "type": "array", "items": { "type": "object", "required": ["id", "label", "state", "hunks", "provenance"],
                    "properties": { "state": { "enum": ["added", "changed", "removed", "same"] }, "hunks": { "type": "array", "items": { "type": "string" } },
                      "ref": { "oneOf": [{ "type": "null" }, { "$ref": "#/$defs/ref" }] } } } },
                    "edges": { "type": "array", "items": { "type": "object", "required": ["from", "to", "state"] } } } } },
                { "if": { "properties": { "type": { "const": "hunk" } } }, "then": { "required": ["hunk"] } },
                { "if": { "properties": { "type": { "const": "question" } } }, "then": { "required": ["level", "body", "ask", "refs", "source"],
                  "properties": { "refs": { "type": "array", "items": { "$ref": "#/$defs/ref" } } } } },
                { "if": { "properties": { "type": { "const": "tests" } } }, "then": { "required": ["rows"],
                  "properties": { "rows": { "type": "array", "items": { "type": "object", "required": ["layer", "status", "name"],
                    "properties": { "layer": { "enum": ["unit", "integration", "manual", "post-release"] },
                      "status": { "enum": ["in-pr", "documented", "inferred", "missing"] } } } } } } },
                { "if": { "properties": { "type": { "const": "plan" } } }, "then": { "required": ["steps"] } },
                { "if": { "properties": { "type": { "const": "card" } } }, "then": { "required": ["title", "body"] } },
                { "if": { "properties": { "type": { "const": "image" } } }, "then": { "required": ["id", "src", "alt", "caption"],
                  "properties": { "pair": { "enum": ["before", "after", null] } } } },
                { "if": { "properties": { "type": { "const": "prs" } } }, "then": { "required": ["rows"],
                  "properties": { "rows": { "type": "array", "items": { "type": "object", "required": ["repo", "title", "risk", "tests", "testsTone"],
                    "properties": { "risk": { "enum": ["low", "medium", "high", "unknown"] }, "testsTone": { "enum": ["ok", "info", "warn", "risk"] } } } } } } }
              ]
            },
            "answer": {
              "description": "What the model writes; code writes the pr block, the files, the hunks and the test rows.",
              "type": "object",
              "required": ["summary", "flows", "questions", "rollout"],
              "properties": {
                "summary": { "type": "object", "required": ["headline", "why", "risk"],
                  "properties": {
                    "headline": { "type": "string" }, "why": { "type": "string" },
                    "whyLabel": { "enum": ["verified", "documented", "inferred", "missing"] },
                    "points": { "type": "array", "items": { "type": "object", "required": ["text", "label"] } },
                    "risk": { "type": "object", "required": ["level", "reason"], "properties": { "level": { "enum": ["low", "medium", "high"] } } } } },
                "flows": { "type": "array", "maxItems": 2, "items": { "type": "object", "required": ["title", "nodes", "edges"],
                  "properties": { "nodes": { "type": "array", "items": { "type": "object", "required": ["id", "label", "state"],
                    "properties": { "state": { "enum": ["added", "changed", "removed", "same"] }, "hunks": { "type": "array", "items": { "type": "string" } },
                      "symbol": { "type": "string" }, "path": { "type": "string" }, "line": { "type": "integer" } } } },
                    "edges": { "type": "array", "items": { "type": "object", "required": ["from", "to"] } } } } },
                "asks": { "type": "array", "items": { "type": "object", "required": ["id", "ask"] } },
                "questions": { "type": "array", "items": { "type": "object", "required": ["level", "body", "ask"],
                  "properties": { "refs": { "type": "array", "items": { "type": "object", "required": ["path", "line"] } } } } },
                "rollout": { "type": "array", "items": { "type": "object", "required": ["text", "label"] } },
                "contracts": { "type": "array", "items": { "type": "object", "required": ["text"] } }
              }
            }
          }
        }
        """;

    /// <summary>The story's problems against the schema's rules; empty when it is valid.</summary>
    public static IReadOnlyList<string> Validate(JsonElement story)
    {
        var problems = new List<string>();
        if (story.ValueKind != JsonValueKind.Object)
            return ["the story is not an object"];
        if (!story.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != Version)
            problems.Add("version must be 1");
        if (!story.TryGetProperty("pr", out var pr) || pr.ValueKind != JsonValueKind.Object)
            problems.Add("pr is required");
        else
        {
            foreach (var key in new[] { "host", "repo", "title", "baseSha", "headSha" })
                RequireString(pr, key, "pr", problems);
            if (!pr.TryGetProperty("chips", out var chips) || chips.ValueKind != JsonValueKind.Array)
                problems.Add("pr.chips must be an array");
        }

        ValidateCoverage(story, "story", problems);
        if (!story.TryGetProperty("slides", out var slides) || slides.ValueKind != JsonValueKind.Array || slides.GetArrayLength() == 0)
        {
            problems.Add("slides must be a non-empty array");
            return problems;
        }

        var index = 0;
        foreach (var slide in slides.EnumerateArray())
        {
            index++;
            var at = $"slides[{index}]";
            ValidateCoverage(slide, at, problems);
            RequireString(slide, "kicker", at, problems);
            RequireString(slide, "title", at, problems);
            if (!slide.TryGetProperty("layout", out var layout) || !Layouts.Contains(layout.GetString() ?? ""))
                problems.Add($"{at}.layout must be one of {string.Join(", ", Layouts)}");
            if (!slide.TryGetProperty("columns", out var columns) || columns.ValueKind != JsonValueKind.Array || columns.GetArrayLength() == 0)
            {
                problems.Add($"{at}.columns must be a non-empty array");
                continue;
            }

            foreach (var block in columns.EnumerateArray().SelectMany(c => c.ValueKind == JsonValueKind.Array ? c.EnumerateArray() : []))
                ValidateBlock(block, at, problems);
        }

        return problems;
    }

    private static void ValidateCoverage(JsonElement owner, string at, List<string> problems)
    {
        if (!owner.TryGetProperty("diffCoverage", out var coverage))
            return;
        if (coverage.ValueKind != JsonValueKind.Array || coverage.EnumerateArray().Any(f => f.ValueKind != JsonValueKind.Object
            || !f.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String
            || !f.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String
            || state.GetString() is not ("full" or "headers" or "summarised" or "noText")))
            problems.Add($"{at}.diffCoverage must list files with a path and a known state");
    }

    private static void ValidateBlock(JsonElement block, string at, List<string> problems)
    {
        var type = block.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (type is null || !BlockTypes.Contains(type))
        {
            problems.Add($"{at}: a block has no known type");
            return;
        }

        at = $"{at}.{type}";
        string[] required = type switch
        {
            "summary" => ["headline", "why", "points", "totals", "risk"],
            "files" => ["paths"],
            "flow" => ["id", "title", "nodes", "edges"],
            "hunk" => ["hunk"],
            "question" => ["level", "body", "ask", "refs", "source"],
            "tests" => ["rows"],
            "plan" => ["steps"],
            "prs" => ["rows"],
            "image" => ["id", "src", "alt", "caption"],
            _ => ["title", "body"],
        };
        foreach (var key in required.Where(key => !block.TryGetProperty(key, out _)))
            problems.Add($"{at}.{key} is required");

        foreach (var text in Texts(block))
        {
            if (!text.TryGetProperty("label", out var label) || !StoryLabels.Contains(label.GetString() ?? ""))
                problems.Add($"{at}: a prose field has no known label");
        }

        if (type == "flow" && block.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (!node.TryGetProperty("state", out var state) || !NodeStates.Contains(state.GetString() ?? ""))
                    problems.Add($"{at}: a node has no known state");
                if (node.TryGetProperty("ref", out var reference) && reference.ValueKind == JsonValueKind.Object)
                    ValidateRef(reference, at, problems);
            }
        }

        if (type == "question" && block.TryGetProperty("refs", out var refs) && refs.ValueKind == JsonValueKind.Array)
            foreach (var reference in refs.EnumerateArray())
                ValidateRef(reference, at, problems);

        if (type == "tests" && block.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                if (!row.TryGetProperty("layer", out var layer) || !ReviewDeckTestPlan.Layers.Contains(layer.GetString() ?? ""))
                    problems.Add($"{at}: a row has no known layer");
                if (!row.TryGetProperty("status", out var status) || !ReviewDeckTestPlan.Statuses.Contains(status.GetString() ?? ""))
                    problems.Add($"{at}: a row has no known status");
            }
        }
    }

    private static void ValidateRef(JsonElement reference, string at, List<string> problems)
    {
        if (!reference.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String
            || !reference.TryGetProperty("line", out var line) || line.ValueKind != JsonValueKind.Number || line.GetInt32() < 1
            || !reference.TryGetProperty("inDiff", out var inDiff) || inDiff.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            problems.Add($"{at}: a file:line reference needs path, line >= 1 and inDiff");
    }

    /// <summary>The block's prose fields (objects with a <c>text</c>), one level down and inside arrays.</summary>
    private static IEnumerable<JsonElement> Texts(JsonElement block)
    {
        foreach (var property in block.EnumerateObject())
        {
            var value = property.Value;
            if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("text", out _))
                yield return value;
            else if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.Object)
                yield return reason;
            else if (value.ValueKind == JsonValueKind.Array)
                foreach (var item in value.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("text", out _)
                             && i.TryGetProperty("label", out _)))
                    yield return item;
        }
    }

    private static void RequireString(JsonElement owner, string key, string at, List<string> problems)
    {
        if (owner.ValueKind != JsonValueKind.Object || !owner.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            problems.Add($"{at}.{key} must be a string");
    }
}
