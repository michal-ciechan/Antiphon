using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>GitHub #72: the reviewer instructions layer.</summary>
[Category("Unit")]
public class ReviewReviewerInstructionsTests
{
    [Test]
    public void Layers_compose_instance_first_with_a_stable_hash_and_none_is_empty()
    {
        var both = ReviewReviewerInstructions.Compose([("instance", "Plain English."), ("repo", "Do not flag TODOs.")]);
        both.Section.ShouldStartWith("\n# Reviewer instructions");
        both.Section.IndexOf("## Instance", StringComparison.Ordinal).ShouldBeLessThan(both.Section.IndexOf("## Repo", StringComparison.Ordinal));
        both.Section.ShouldContain("Do not flag TODOs.");
        both.Layers.ShouldBe(["instance", "repo"]);
        both.Hash.ShouldBe(ReviewReviewerInstructions.Compose([("instance", "Plain English."), ("repo", "Do not flag TODOs.")]).Hash);
        ReviewReviewerInstructions.Compose([]).ShouldBe(ReviewerInstructions.None);
    }

    /// <summary>
    /// GitHub #119: the instance's per-repo instructions come after the instance-wide file and before the repo's own file,
    /// the broadest match first (<c>*</c>, <c>owner/*</c>, then the repo by name), and an entry for another repo is left out.
    /// </summary>
    [Test]
    public async Task Instance_per_repo_instructions_sit_between_the_instance_file_and_the_repo_file_most_specific_last()
    {
        var folder = Directory.CreateTempSubdirectory("gh119-instructions-");
        try
        {
            string Write(string name, string text)
            {
                var path = Path.Combine(folder.FullName, name);
                File.WriteAllText(path, text);
                return path;
            }

            var instance = Write("instance.md", "Plain English.");
            var entries = new List<ReviewRepoInstructionsSettings>
            {
                new() { Name = "widgets", Repos = ["acme/widgets"], Path = Write("widgets.md", "Widgets: flag blocking I/O.") },
                new() { Name = "acme org", Repos = ["acme/*"], Path = Write("org.md", "Acme: cite the ADR.") },
                new() { Name = "web team", Repos = ["acme/web", "acme/site"], Path = Write("web.md", "Web: check accessibility.") },
                new() { Name = "everyone", Repos = ["*"], Path = Write("all.md", "All: be brief.") },
            };
            var host = new ScriptedCodeHost();
            host.Capabilities = host.Capabilities with { CanReadFiles = true };
            host.FileContents[("base", ReviewReviewerInstructions.RepoPath)] = "Repo: do not flag TODOs.";
            var target = new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets");

            var loaded = await ReviewReviewerInstructions.LoadAsync(instance, host, target, "base", CancellationToken.None,
                [("source style@abc", "Source rule.")], entries);

            loaded.Layers.ShouldBe(["source style@abc", "instance", "instance for everyone", "instance for acme org", "instance for widgets", "repo"]);
            loaded.Section.ShouldContain("## Instance, for widgets");
            loaded.Section.ShouldNotContain("accessibility");
            loaded.Section.IndexOf("Widgets: flag blocking I/O.", StringComparison.Ordinal)
                .ShouldBeLessThan(loaded.Section.IndexOf("Repo: do not flag TODOs.", StringComparison.Ordinal));
            ReviewReviewerInstructions.ForRepo(entries, "acme/site").Select(e => e.Name).ShouldBe(["everyone", "acme org", "web team"]);
            ReviewReviewerInstructions.ForRepo(entries, "other/repo").Select(e => e.Name).ShouldBe(["everyone"]);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
