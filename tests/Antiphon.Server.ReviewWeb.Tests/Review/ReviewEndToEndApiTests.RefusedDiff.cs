using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewEndToEndApiTests
{
    /// <summary>
    /// GitHub #296 end to end: the code host refuses the pull request diff and its compare as too large, so the run rebuilds the diff
    /// from the changed files' patches, which leave out one very large new file. The packs node names the source and warns about the file
    /// without diff text; a finding on that file is listed in the summary because the code host gave no diff for it (not because its line
    /// is "outside the diff"); and the coverage counts the file and the finding, on the run and in the summary comment.
    /// </summary>
    [Test]
    public async Task GH296_a_refused_diff_is_rebuilt_from_patches_and_a_finding_on_a_file_without_diff_text_says_so()
    {
        const int number = 2960;
        const string hugeAnchor = "public sealed class Huge";
        IReadOnlyList<CodeHostChangedFile> files = [.. Files, new("src/Huge.cs", CodeHostFileStatus.Added, 5_000, 0)];
        var pr = factory.Host.Open(number, "Add the huge generator", "dana", BaseSha, HeadSha, files,
            Diff + "\n" + AddedFile("src/Huge.cs", 'h', 100));
        factory.Host.FileContents[(HeadSha, "src/Huge.cs")] = $"namespace Acme;\n{hugeAnchor}\n{{\n}}\n";
        factory.Decisions.Categorise(externalContract: 0.1);
        Applies(seed0001: 0.9, seed0002: 0.1, seed0004: 0.1, seed0006: 0.2);
        factory.Reviewer.Script(number, 1, "correctness",
            new ScriptedFinding("SEED-0001", "minor", 0.9, "src/Huge.cs", hugeAnchor, "The generator is never disposed", "Dispose it."));
        var capabilities = factory.Host.Capabilities;
        var tooLarge = new CodeHostException(CodeHostFailureKind.TooLarge, "the diff exceeded the maximum number of files (300)");
        using var client = factory.CreateClient();
        try
        {
            factory.Host.Capabilities = capabilities with { CanReadFiles = true };
            factory.Host.TargetDiffFailure = (target, _) => target.PrNumber == number ? tooLarge : null;
            factory.Host.PatchDiff = (target, _) => target.PrNumber == number ? new CodeHostPatchDiff(Diff + "\n", ["src/Huge.cs"]) : null;

            var id = await StartWithPolicyAsync(client, number, new { approval = new { blockAtLeast = "major" } });
            var run = await WaitForAsync(client, id, "AtGate");

            var packs = Node(run, 1, "packs").GetProperty("summary").GetString()!;
            packs.ShouldContain("Diff source: from the changed files' patches (the code host refused the diff as too large)");
            packs.ShouldContain("The diff has no text for 1 of 3 changed files: src/Huge.cs; findings on them cannot be placed on diff lines.");
            var coverage = run.GetProperty("diffCoverage");
            coverage.GetProperty("noDiffText").GetInt32().ShouldBe(1);
            coverage.GetProperty("noDiffTextPaths").EnumerateArray().Select(p => p.GetString()).ShouldBe(["src/Huge.cs"]);
            coverage.GetProperty("diffSource").GetString().ShouldBe("patches");
            coverage.GetProperty("findingsWithoutDiff").GetInt32().ShouldBe(1);

            var body = pr.Read(p => p.Reviews.Last().Body);
            body.ShouldContain("the code host gave no diff for");
            body.ShouldContain("1 changed file had no diff text, 1 finding on them placed without diff data");
            var findings = await client.GetFromJsonAsync<JsonElement>($"/api/review-runs/{id}/findings");
            findings.GetRawText().ShouldContain("the code host gave no diff for this file, so its line could not be placed");
        }
        finally
        {
            factory.Host.Capabilities = capabilities;
            factory.Host.TargetDiffFailure = null;
            factory.Host.PatchDiff = null;
        }
    }
}
