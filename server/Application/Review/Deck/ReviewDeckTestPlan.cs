using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: the test-plan rows code writes, with no model call. Test methods added in the diff are <c>in-pr</c> (unit, or
/// integration when the file or the method says so); a layer the PR body claims and the diff does not show is <c>documented</c>; a
/// layer with no evidence at all is <c>missing</c>. The four layers are unit, integration, manual and post-release. GitHub #318: a
/// parameterised method is one row that counts its cases (cases added to a method the diff does not show are one row); a browser
/// end-to-end spec is integration and a client component test says so in its detail.
/// </summary>
public static partial class ReviewDeckTestPlan
{
    public const string Unit = "unit";
    public const string Integration = "integration";
    public const string Manual = "manual";
    public const string PostRelease = "post-release";
    public static readonly IReadOnlyList<string> Layers = [Unit, Integration, Manual, PostRelease];

    public const string InPr = "in-pr";
    public const string Documented = "documented";
    public const string Inferred = "inferred";
    public const string Missing = "missing";
    public static readonly IReadOnlyList<string> Statuses = [InPr, Documented, Inferred, Missing];

    private const int MaxRows = 40;

    // C# / Java attributes and annotations that mark a test method or a test case row.
    [GeneratedRegex(@"^\s*\[(?<attr>Test|Fact|Theory|TestMethod|TestCase|InlineData|Arguments|DataRow)\b(?<args>[^\]]*)\]|^\s*@(?<attr>Test|ParameterizedTest)\b",
        RegexOptions.CultureInvariant)]
    private static partial Regex TestAttribute();

    [GeneratedRegex(@"\b(?:void|Task|async\s+Task|fun|def)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*)\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex MethodName();

    // JS/TS it('...') / test('...'), Python def test_x, Go func TestX.
    [GeneratedRegex(@"^\s*(?:it|test)\s*\(\s*['""`](?<name>[^'""`]+)['""`]|^\s*(?:async\s+)?def\s+(?<name>test_[A-Za-z0-9_]*)\s*\(|^\s*func\s+(?<name>Test[A-Za-z0-9_]*)\s*\(",
        RegexOptions.CultureInvariant)]
    private static partial Regex InlineTest();

    [GeneratedRegex(@"integration|e2e|end-?to-?end|EndToEnd|\bapi\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex IntegrationHint();

    [GeneratedRegex(@"\b(?:manual(?:ly)?|by hand|smoke[- ]test(?:ed)?|tested (?:locally|on staging|in staging|against)|QA)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ManualClaim();

    [GeneratedRegex(@"\b(?:post[- ]release|after (?:the )?release|monitor(?:ing)?|dashboard|alert(?:s|ing)?|canary|rollback plan)\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PostReleaseClaim();

    // GitHub #318: a browser driver in a file's added lines, or a browser-test folder, makes its tests browser end-to-end specs.
    [GeneratedRegex(@"@playwright/test|from\s+['""]cypress['""]|\bcy\.visit\(|\bpage\.goto\(|\bbrowser\.newPage\(", RegexOptions.CultureInvariant)]
    private static partial Regex BrowserDriver();

    [GeneratedRegex(@"(?:^|/)(?:playwright|cypress|e2e|browser-tests?)(?:/|$)|\.e2e\.", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BrowserPath();

    // A client component test: a JSX test file, or one rendering through Testing Library.
    [GeneratedRegex(@"\.(?:test|spec)\.[jt]sx$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ComponentTestPath();

    [GeneratedRegex(@"\bunit[- ]tests?\b", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex UnitClaim();

    [GeneratedRegex(@"\bintegration[- ]tests?\b|\be2e\b|end[- ]to[- ]end", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex IntegrationClaim();

    public static IReadOnlyList<DeckTestRow> Build(DeckHunks hunks, string? body)
    {
        var rows = new List<DeckTestRow>();
        var testFiles = hunks.Files.Where(f => f.Kind == "test").Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var browser = hunks.Hunks.Where(h => BrowserPath().IsMatch(h.Path) || h.Lines.Any(l => l.Kind != "del" && BrowserDriver().IsMatch(l.Text)))
            .Select(h => h.Path).ToHashSet(StringComparer.Ordinal);
        var component = hunks.Hunks.Where(h => ComponentTestPath().IsMatch(h.Path)
                || h.Lines.Any(l => l.Kind != "del" && l.Text.Contains("@testing-library/", StringComparison.Ordinal)))
            .Select(h => h.Path).ToHashSet(StringComparer.Ordinal);
        foreach (var hunk in hunks.Hunks)
        {
            var isTestFile = testFiles.Contains(hunk.Path);
            string? pendingAttribute = null;
            var cases = 0;
            DeckLine? firstCase = null;
            foreach (var line in hunk.Lines.Where(l => l.Kind == "add" && l.New is not null))
            {
                if (rows.Count >= MaxRows)
                    break;
                if (TestAttribute().Match(line.Text) is { Success: true } attribute)
                {
                    var attr = attribute.Groups["attr"].Value;
                    if (attr is "TestCase" or "InlineData" or "Arguments" or "DataRow")
                    {
                        cases++;
                        firstCase ??= line;
                    }
                    pendingAttribute = attr;
                    if (MethodName().Match(line.Text) is { Success: true } sameLine)
                        Add(sameLine.Groups["name"].Value, line);
                    continue;
                }

                if (pendingAttribute is not null && MethodName().Match(line.Text) is { Success: true } method)
                {
                    Add(method.Groups["name"].Value, line);
                    continue;
                }

                if ((isTestFile || hunk.Path.Contains("test", StringComparison.OrdinalIgnoreCase)) && InlineTest().Match(line.Text) is { Success: true } inline)
                    Add(inline.Groups["name"].Value, line);

                void Add(string name, DeckLine at)
                {
                    pendingAttribute = null;
                    rows.Add(new DeckTestRow(LayerOf(hunk.Path, name, browser), InPr, name, Detail(hunk.Path, browser, component) + Cases(cases),
                        new DeckRef(hunk.Path, at.New!.Value, true)));
                    (cases, firstCase) = (0, null);
                }
            }

            // Cases added to a method whose signature is not in the diff.
            if (cases > 0 && firstCase is not null && rows.Count < MaxRows)
                rows.Add(new DeckTestRow(LayerOf(hunk.Path, "", browser), InPr, $"{cases} new case{(cases == 1 ? "" : "s")}",
                    "cases added to an existing test method", new DeckRef(hunk.Path, firstCase.New!.Value, true)));
        }

        var claims = Sentences(body);
        foreach (var (layer, pattern) in new (string, Regex)[]
                 { (Unit, UnitClaim()), (Integration, IntegrationClaim()), (Manual, ManualClaim()), (PostRelease, PostReleaseClaim()) })
        {
            if (rows.Any(r => r.Layer == layer))
                continue;
            if (claims.FirstOrDefault(sentence => pattern.IsMatch(sentence)) is { } claim)
                rows.Add(new DeckTestRow(layer, Documented, Trim(claim), "claimed in the PR body only", null));
            else
                rows.Add(new DeckTestRow(layer, Missing, $"No {layer} testing", "no evidence in the diff or the PR body", null));
        }

        return rows.OrderBy(r => Layers.ToList().IndexOf(r.Layer)).ToList();
    }

    private static string LayerOf(string path, string name, IReadOnlySet<string> browser) =>
        browser.Contains(path) || IntegrationHint().IsMatch(path) || IntegrationHint().IsMatch(name) ? Integration : Unit;

    private static string Detail(string path, IReadOnlySet<string> browser, IReadOnlySet<string> component) =>
        browser.Contains(path) ? "browser end-to-end test" : component.Contains(path) ? "component test" : "test method";

    private static string Cases(int cases) => cases == 0 ? "" : $", {cases} case{(cases == 1 ? "" : "s")}";

    private static List<string> Sentences(string? body) => string.IsNullOrWhiteSpace(body)
        ? []
        : Regex.Split(body, @"(?<=[.!?])\s+|\r?\n").Select(s => Bullet().Replace(s, "").Trim()).Where(s => s.Length > 0).ToList();

    [GeneratedRegex(@"^\s*(?:[-*+]\s+)?(?:\[[ xX]\]\s*)?", RegexOptions.CultureInvariant)]
    private static partial Regex Bullet();

    private static string Trim(string text) => text.Length <= 200 ? text : text[..197] + "...";
}
