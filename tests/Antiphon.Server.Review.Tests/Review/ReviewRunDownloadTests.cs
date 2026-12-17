using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// 2026-12-17: the run download's selection (repeated execution and node, iteration, item, include), the kind each stored part
/// belongs to, the folder of each execution in the zip and the zip's name. The endpoint itself is
/// ReviewExecutionArtifactApiTests.
/// </summary>
[Category("Unit")]
public sealed class ReviewRunDownloadTests
{
    [Test]
    public void A_blank_include_is_everything_and_a_list_keeps_the_canonical_order()
    {
        var all = ReviewDownloadSelection.Parse(null, null, null, null, null);
        all.WholeRun.ShouldBeTrue();
        all.Include.ShouldBe(["inputs", "outputs", "transcripts", "trace", "decisions"]);

        var some = ReviewDownloadSelection.Parse([], [" reviewer ", "reviewer", ""], 2, " security ", "trace, inputs,trace");
        some.WholeRun.ShouldBeFalse();
        some.Nodes.ShouldBe(["reviewer"]);
        (some.Iteration, some.Item).ShouldBe((2, "security"));
        some.Include.ShouldBe(["inputs", "trace"]);
    }

    [Test]
    [Arguments("bogus")]
    [Arguments(",")]
    [Arguments("Inputs")]
    public void An_unknown_or_empty_include_is_refused(string include)
    {
        Should.Throw<ValidationException>(() => ReviewDownloadSelection.Parse(null, null, null, null, include));
    }

    [Test]
    public void Iteration_zero_is_refused()
    {
        Should.Throw<ValidationException>(() => ReviewDownloadSelection.Parse(null, null, 0, null, null));
    }

    [Test]
    public void Each_stored_part_belongs_to_one_kind()
    {
        var call = Guid.NewGuid();
        ReviewDownloadParts.Of("input").ShouldBe("inputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.Pack).ShouldBe("inputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.PromptSpans).ShouldBe("inputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.PackSpans).ShouldBe("inputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.CallRequest(call)).ShouldBe("inputs");
        ReviewDownloadParts.Of("output").ShouldBe("outputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.OutputMetadata).ShouldBe("outputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.CallResponse(call)).ShouldBe("outputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.CallRecord(call)).ShouldBe("outputs");
        ReviewDownloadParts.Of(ReviewArtifactParts.Transcript).ShouldBe("transcripts");
        ReviewDownloadParts.Of(ReviewArtifactParts.NativeTranscript).ShouldBe("transcripts");
        ReviewDownloadParts.Of(ReviewArtifactParts.TranscriptRange(call)).ShouldBe("transcripts");
        ReviewDownloadParts.Of(ReviewArtifactParts.TemplateRender).ShouldBeNull();
        ReviewDownloadParts.Of(ReviewArtifactParts.EvalState).ShouldBeNull();
    }

    [Test]
    public void Folders_are_iteration_step_and_item_made_safe_and_a_second_execution_there_gets_its_id()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var first = Node("reviewer", 1, "security/../x y");
        var second = Node("reviewer", 1, "security/../x y");
        ReviewRunDownloadService.Folder(first, used).ShouldBe("it1/reviewer/security-..-x-y");
        ReviewRunDownloadService.Folder(second, used).ShouldBe($"it1/reviewer/security-..-x-y~{second.Id.ToString("N")[..8]}");
        ReviewRunDownloadService.Folder(Node("human-approve", 3, null), used).ShouldBe("it3/human-approve");
    }

    [Test]
    public void The_zip_is_named_after_what_was_picked()
    {
        var security = Node("reviewer", 2, "security");
        var style = Node("reviewer", 2, "style");
        var run = new ReviewRun { Id = Guid.Parse("0d7c3c39-5c5a-4f0e-9c55-3b3a8b0c1f11"), Nodes = [security, style] };

        string Name(ReviewDownloadSelection selection) =>
            ReviewRunDownloadService.FileName(run, selection, ReviewRunDownloadService.Select(run, selection));

        Name(ReviewDownloadSelection.Parse(null, null, null, null, null)).ShouldBe("review-0d7c3c395c5a4f0e9c553b3a8b0c1f11-artifacts.zip");
        Name(ReviewDownloadSelection.Parse([security.Id], null, null, null, null)).ShouldBe("review-0d7c3c39-reviewer-security-it2.zip");
        Name(ReviewDownloadSelection.Parse(null, ["reviewer"], null, null, null)).ShouldBe("review-0d7c3c39-reviewer.zip");
        Name(ReviewDownloadSelection.Parse(null, ["reviewer"], 2, null, null)).ShouldBe("review-0d7c3c39-reviewer-it2.zip");
        Name(ReviewDownloadSelection.Parse(null, null, 2, null, null)).ShouldBe("review-0d7c3c39-it2.zip");
        Name(ReviewDownloadSelection.Parse([security.Id, style.Id], null, null, null, null)).ShouldBe("review-0d7c3c39-2-executions.zip");
    }

    [Test]
    public void A_selection_takes_executions_by_id_or_step_then_narrows_by_iteration_and_item()
    {
        var categorise = Node("categorise", 1, null);
        var security = Node("reviewer", 1, "security");
        var style = Node("reviewer", 1, "style");
        var later = Node("reviewer", 2, "security");
        var run = new ReviewRun { Id = Guid.NewGuid(), Nodes = [later, style, security, categorise] };

        IReadOnlyList<Guid> Pick(ReviewDownloadSelection selection) => ReviewRunDownloadService.Select(run, selection).Select(node => node.Id).ToList();

        Pick(ReviewDownloadSelection.Parse(null, null, null, null, null)).ShouldBe([categorise.Id, security.Id, style.Id, later.Id]);
        Pick(ReviewDownloadSelection.Parse([categorise.Id], ["reviewer"], null, null, null)).ShouldBe([categorise.Id, security.Id, style.Id, later.Id]);
        Pick(ReviewDownloadSelection.Parse(null, ["reviewer"], null, "security", null)).ShouldBe([security.Id, later.Id]);
        Pick(ReviewDownloadSelection.Parse(null, null, 2, null, null)).ShouldBe([later.Id]);
    }

    private static ReviewNodeExecution Node(string nodeId, int iteration, string? item) => new()
    {
        Id = Guid.NewGuid(), NodeId = nodeId, Iteration = iteration, ItemKey = item, Kind = ReviewNodeKind.Agent, Status = ReviewNodeStatus.Succeeded,
        Sequence = nodeId == "categorise" ? 0 : 1,
    };
}
