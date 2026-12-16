using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>CARD-2226: <c>files.changed()</c> names the selection language. <c>FileLine</c> does not.</summary>
[Category("Unit")]
public sealed class ReviewStateTemplateTests
{
    [Test]
    public async Task files_changed_lists_the_selection_language()
    {
        CodeHostChangedFile[] files =
        [
            new("src/Lease.cs", CodeHostFileStatus.Modified, 3, 1),
            new("Src/Lease.CS", CodeHostFileStatus.Modified, 1, 0),
            new("data.bin", CodeHostFileStatus.Added, 4, 0),
            new("src/Gone.cs", CodeHostFileStatus.Deleted, 0, 12),
            new("docs/Widget.md", CodeHostFileStatus.Renamed, 2, 2, "old/Widget.cs"),
        ];

        var rendered = await RenderChangedAsync(files);
        var lines = JsonSerializer.Deserialize<string>(rendered["Untrusted data (JSON string): ".Length..])!;

        lines.ShouldContain("M src/Lease.cs csharp (+3 -1)");
        // The raw string keeps the source file's newlines. A Windows checkout is CRLF;
        // files.changed() joins with \n.
        lines.ReplaceLineEndings("\n").ShouldBe("""
            M src/Lease.cs csharp (+3 -1)
            M Src/Lease.CS csharp (+1 -0)
            A data.bin (+4 -0)
            D src/Gone.cs csharp (+0 -12)
            R old/Widget.cs -> docs/Widget.md markdown (+2 -2)
            """.ReplaceLineEndings("\n"));

        ReviewIntake.FileLine(files[0]).ShouldBe("M src/Lease.cs (+3 -1)");
        var categorise = ReviewCategorisation.BuildState("Title", "body", "full", files, (string?)null, null);
        categorise.ShouldContain("M src/Lease.cs (+3 -1)");
        categorise.ShouldNotContain("csharp");
        categorise.ShouldNotContain("markdown");
    }

    private static async Task<string> RenderChangedAsync(IReadOnlyList<CodeHostChangedFile> files)
    {
        var services = new ServiceCollection().BuildServiceProvider();
        var run = new ReviewRun
        {
            Id = Guid.NewGuid(),
            Round = 1,
            Subject = new ReviewSubject
            {
                Host = ReviewHost.GitHub,
                Repo = "acme/widgets",
                PrNumber = 7,
                Title = "Tax rounding",
                AuthorLogin = "dev",
            },
        };
        var walk = new ReviewWalk(services, null!, null!, run,
            new ReviewIteration { Iteration = 1, BaseSha = "base", HeadSha = "head" },
            ReviewWorkflowYaml.LoadDefault(), TimeProvider.System);
        var scope = new DeltaScope(
            new CodeHostBinding(null!, new CodeHostTarget("github", ReviewHost.GitHub, "acme/widgets", 7)),
            new CodeHostRange("base", "head"),
            files,
            "full review",
            null);
        return await ReviewStateTemplate.TryBuildAsync(
            walk, "select", CancellationToken.None, scope, preview: "{{ files.changed() }}")
            ?? throw new InvalidOperationException("files.changed() rendered nothing.");
    }
}
