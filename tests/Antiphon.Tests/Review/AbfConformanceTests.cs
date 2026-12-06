using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// Runs every case of the ABF v1 conformance corpus (docs/specs/block-format/conformance) through the
/// C# parser, with the README's comparison rules. The legacy cases are also checked against today's
/// PipelineHandoff and ReviewEvidence parsers (currentParsers where the case has it).
/// </summary>
[Category("Unit")]
public class AbfConformanceTests
{
    private static readonly string CorpusRoot = FindCorpus();

    public static IEnumerable<Func<string>> Cases()
    {
        foreach (var folder in new[] { "valid", "tolerant", "invalid", "legacy" })
        {
            foreach (var json in Directory.GetFiles(Path.Combine(CorpusRoot, folder), "*.json").Order(StringComparer.Ordinal))
            {
                var name = $"{folder}/{Path.GetFileNameWithoutExtension(json)}";
                yield return () => name;
            }
        }
    }

    [Test]
    public async Task The_corpus_has_the_41_cases_the_spec_lists()
    {
        Cases().Count().ShouldBe(41);
        await Task.CompletedTask;
    }

    [Test]
    public void A_later_indented_declaration_with_bom_and_crlf_binds_version_one()
    {
        const string reply = "Reply follows.\r\n \uFEFF\t@abf 1 decision-response/01\r\n=== end\r\n";
        var document = AbfParser.ParseDecisionResponse(reply, request: null, verifierAdmission: true).Document;

        document.HeaderLine.ShouldBe(2);
        document.Version.ShouldBe("1.0");
        document.Diagnostics.ShouldBeEmpty();
        AbfParser.Parse(reply, AbfParseOptions.Expecting("decision-response/1.0"))
            .Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(AbfCodes.MissingDocument);
    }

    [Test]
    public void An_indented_declaration_in_a_finding_body_is_preserved()
    {
        const string body = "The log includes an example:\n  @abf 1 review-findings/1.0\nThe example is part of the finding.";
        var parsed = AbfParser.ParseReviewFindings($"""
            @abf 1 review-findings/1.0
            === finding F1
            check: CHK-0142
            severity: major
            confidence: 0.8
            file: src/Orders/OrderSaver.cs
            anchor: _lock.Release();
            --- body
            {body}
            === checks
            CHK-0142 pass
            === end
            """, assignedChecks: ["CHK-0142"]);

        parsed.HasErrors.ShouldBeFalse();
        var output = parsed.Value.ShouldNotBeNull();
        output.Checks.ShouldHaveSingleItem().CheckId.ShouldBe("CHK-0142");
        var finding = output.Findings.ShouldHaveSingleItem();
        finding.Id.ShouldBe("F1");
        finding.Body.ShouldBe(body);
    }

    [Test]
    public void Unmatched_field_fences_are_scanned_in_bounded_work_before_an_explicit_document()
    {
        const int openerCount = 20_000;
        var lines = new CountingLines([
            "=== response verify",
            "=== answer facts_c1",
            "--- reason",
            .. Enumerable.Repeat("```text", openerCount),
            "=== end",
            "@abf 1 decision-response/2.0",
            "```",
            "=== end",
        ]);

        var documents = AbfScanner.FindHeaderDocuments(lines, out var headerless,
            allowHeaderless: true, verifierAdmission: true);

        headerless.ShouldNotBeNull().Diagnostics.Count(d => d.Code == AbfCodes.UnterminatedFence).ShouldBe(openerCount);
        (documents.ShouldHaveSingleItem().Header?.Major).ShouldBe(2);
    }

    [Test]
    public void Record_recognition_and_fence_indexing_have_bounded_character_work()
    {
        // A per-line read bound also bounds character work only if recognition cannot backtrack.
        foreach (var name in new[] { "RecordPattern", "EndPattern" })
        {
            var pattern = typeof(AbfLines).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)
                ?.GetValue(null).ShouldBeOfType<Regex>();
            pattern.ShouldNotBeNull().Options.HasFlag(RegexOptions.NonBacktracking).ShouldBeTrue(name);
        }

        var trailing = "=== record id extra" + new string(' ', 200_000) + "more";
        var lines = new CountingLines([
            "@abf 1 decision-response/1.0",
            "=== answer facts_c1",
            "--- reason",
            "```text",
            "quoted text",
            "```",
            "=== E_-n_D trailing text  ",
            trailing,
            .. Enumerable.Repeat("details", 20_000),
        ]);

        var document = AbfScanner.FindHeaderDocuments(lines, out _, verifierAdmission: true).ShouldHaveSingleItem();

        document.SpanEnd.ShouldBe(6);
        document.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(AbfCodes.StrayText);
        AbfLines.TryRecord(trailing, out var record).ShouldBeTrue();
        record.Stray.ShouldBe(trailing[14..]);
    }

    private sealed class CountingLines(string[] lines) : IReadOnlyList<string>
    {
        private readonly long _characterBudget = 4 * lines.Sum(line => (long)line.Length + 1);
        private long _charactersRead;
        private int _reads;

        public int Count => lines.Length;

        public string this[int index]
        {
            get
            {
                if (++_reads > 4 * Count)
                    throw new InvalidOperationException("The scanner exceeded four line reads per input line.");
                var line = lines[index];
                _charactersRead += line.Length + 1;
                if (_charactersRead > _characterBudget)
                    throw new InvalidOperationException("The scanner exceeded four times the input character count.");
                return line;
            }
        }

        public IEnumerator<string> GetEnumerator()
        {
            for (var i = 0; i < Count; i++)
                yield return this[i];
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Test]
    [MethodDataSource(nameof(Cases))]
    public async Task Corpus_case_parses_as_expected(string name)
    {
        var folder = name.Split('/')[0];
        var stem = Path.Combine(CorpusRoot, name.Replace('/', Path.DirectorySeparatorChar));
        var expected = JsonNode.Parse(await File.ReadAllTextAsync(stem + ".json"))!.AsObject();
        var input = await File.ReadAllTextAsync(stem + (folder == "legacy" ? ".txt" : ".abf"));

        switch (folder)
        {
            case "valid":
                AssertDocument(Parse(name, input, $"{expected["type"]}/{expected["version"]}", AbfMode.Strict), expected);
                break;
            case "tolerant":
                var document = Parse(name, input, $"{expected["type"]}/{expected["version"]}", AbfMode.Tolerant);
                AssertDocument(document, expected);
                if (name == "tolerant/006-headerless")
                    AbfCanonicalJson.ToJson(document).ToJsonString().ShouldBe(expected.ToJsonString());
                break;
            case "invalid":
                AssertErrors(Parse(name, input, expected["expect"]!.GetValue<string>(), AbfMode.Strict), expected["errors"]!.AsArray());
                break;
            case "legacy":
                AssertLegacy(input, expected);
                break;
        }
    }

    private static AbfDocument Parse(string name, string input, string expect, AbfMode mode)
    {
        var options = AbfParseOptions.Expecting(expect, mode);
        if (options.Expect!.Value.Type == "decision-response")
        {
            // README: valid/005 and tolerant/010 answer the request in valid/004.
            var request = AbfParser.ParseDecisionRequest(File.ReadAllText(Path.Combine(CorpusRoot, "valid", "004-decision-request.abf")));
            request.HasErrors.ShouldBeFalse(name);
            options = options with { Request = request.Value };
        }

        return AbfParser.Parse(input, options);
    }

    private static void AssertDocument(AbfDocument document, JsonObject expected)
    {
        var actual = Reparse(AbfCanonicalJson.ToJson(document));
        foreach (var member in new[] { "abf", "type", "version", "records" })
            AssertJsonEqual(actual[member], expected[member], member);
        AssertDiagnostics(actual["diagnostics"]!.AsArray(), expected["diagnostics"]!.AsArray(), compareSeverity: true);
    }

    private static void AssertErrors(AbfDocument document, JsonArray expected)
    {
        var errors = AbfCanonicalJson.Diagnostics(document.Diagnostics.Where(d => d.Severity == AbfSeverity.Error));
        AssertDiagnostics(Reparse(errors).AsArray(), expected, compareSeverity: false);
    }

    /// <summary>README: compared on line, code and severity, plus name when the expected entry has one.</summary>
    private static void AssertDiagnostics(JsonArray actual, JsonArray expected, bool compareSeverity)
    {
        static string Key(JsonNode d, bool withName, bool withSeverity) =>
            $"{d["line"]}:{d["code"]}" + (withSeverity ? $":{d["severity"]}" : "") + (withName ? $":{d["name"]}" : "");

        var actualKeys = actual.Select((d, i) =>
            Key(d!, i < expected.Count && expected[i]!["name"] is not null, compareSeverity)).ToList();
        var expectedKeys = expected.Select(d => Key(d!, d!["name"] is not null, compareSeverity)).ToList();
        actualKeys.ShouldBe(expectedKeys, $"actual diagnostics: {actual.ToJsonString()}");
    }

    private static void AssertLegacy(string input, JsonObject expected)
    {
        var document = AbfLegacy.Read(input);
        AssertJsonEqual(Reparse(document.ToJson()), expected["legacy"], "legacy");
        AssertJsonEqual(Reparse(document.ValuesJson()), expected["values"], "values");

        var current = (expected["currentParsers"] ?? expected["values"])!;
        var handoff = PipelineHandoff.TryParse(input);
        var evidence = ReviewEvidence.TryParse(input);
        var currentJson = new JsonObject
        {
            ["next-stage"] = new JsonObject
            {
                ["found"] = handoff.Found,
                ["kind"] = handoff.Kind is { } kind ? PipelineHandoff.Token(kind) : null,
                ["rawToken"] = handoff.RawToken,
                ["handoff"] = handoff.Handoff,
                ["artifactPath"] = handoff.ArtifactPath,
            },
            ["review-evidence"] = new JsonObject
            {
                ["found"] = evidence.Found,
                ["usable"] = evidence.Usable,
                ["subjectTaskId"] = evidence.SubjectTaskId?.ToString("D"),
                ["reviewedSourceSha"] = evidence.ReviewedSourceSha,
                ["warning"] = evidence.Warning,
                ["scope"] = evidence.Scope.ToString(),
                ["reviewedSourceClean"] = evidence.ReviewedSourceClean,
            },
        };
        AssertJsonEqual(Reparse(currentJson), current, "currentParsers");
    }

    private static JsonNode Reparse(JsonNode node) => JsonNode.Parse(node.ToJsonString())!;

    private static void AssertJsonEqual(JsonNode? actual, JsonNode? expected, string member)
    {
        if (!JsonNode.DeepEquals(actual, expected))
            throw new ShouldAssertException($"{member} differs.\nexpected: {expected?.ToJsonString()}\nactual:   {actual?.ToJsonString()}");
    }

    private static string FindCorpus()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "docs", "specs", "block-format", "conformance");
                if (Directory.Exists(candidate))
                    return candidate;
            }
        }

        throw new DirectoryNotFoundException("docs/specs/block-format/conformance not found above the test output.");
    }
}
