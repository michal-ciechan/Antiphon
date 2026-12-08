using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Learn;

/// <summary>
/// GitHub #191 (GitHub #204: shared by the learn pass, the A/B gate after a passing A/B, and a person's approval at a proposal's gate): one
/// pull request per written layer (GitHub #181's path: <c>ICodeHost.OpenPullRequestAsync</c> on the repo that owns the layer, against the
/// target bundle's branch when <c>Review:Learn:TargetBundle</c> names one) with every proposal's file, the evidence threads and the A/B result.
/// </summary>
public static class ReviewLearnPullRequests
{
    /// <summary>The layer a proposal's file is written on: its target layer (GitHub #204), else its signals' layer.</summary>
    public static string WrittenLayer(ReviewLearnProposal p) => p.TargetLayer ?? p.LayerKind;

    /// <summary>
    /// Opens the pull requests of <paramref name="proposals"/> (those with a file), branch <c>&lt;stem&gt;-&lt;layer&gt;-&lt;n&gt;</c>. Each opened
    /// proposal gets its number, link and branch, and <paramref name="status"/> when given (else it keeps its status); a refused open records
    /// the problem on its proposals. GitHub #204: the body carries the full justification (<see cref="ReviewLearnJustification"/>), with how
    /// each proposal is merged (<paramref name="decidedBy"/>: the person who approved it).
    /// </summary>
    public static async Task<IReadOnlyList<ReviewLearnPullRequestDto>> OpenAsync(CodeHostRouter router, ReviewSettings settings,
        IReadOnlyList<ReviewLearnProposal> proposals, string stem, string label, string? status, DateTime now, CancellationToken ct, string? decidedBy = null)
    {
        var learn = settings.Learn ?? new ReviewLearnSettings();
        var eval = learn.Eval ?? new ReviewLearnEvalSettings();
        string Merge(ReviewLearnProposal p) => ReviewLearnJustification.MergePlan(p, ReviewLearnMerges.Switches(settings, p), eval.MinConfidence, decidedBy);
        var result = new List<ReviewLearnPullRequestDto>();
        var index = 0;
        foreach (var layer in proposals.Where(p => p.LayerRepo is not null && p.FilePath is not null)
                     .GroupBy(p => (p.Host, LayerKind: WrittenLayer(p), Repo: p.LayerRepo!, p.Layer, Base: BaseBranch(learn, p))))
        {
            index++;
            var list = layer.OrderBy(p => p.CreatedAt).ToList();
            var ids = list.Select(p => p.Id).ToList();
            var branch = $"{stem}-{layer.Key.LayerKind}-{index}";
            var title = Short($"Review learn: {list.Count} proposal{(list.Count == 1 ? "" : "s")} for the {layer.Key.LayerKind} layer"
                + (list.Count == 1 && list[0].Summary is { Length: > 0 } summary ? $" ({summary})" : ""), 120);
            var draft = new CodeHostPullRequestDraft(branch, layer.Key.Base, title, ReviewLearnProposals.PullRequestBody(layer.Key.LayerKind, layer.Key.Layer, list, Merge, eval),
                ReviewLearnProposals.PullRequestFiles(list), $"review learn: {list.Count} proposal(s) for {layer.Key.Layer} ({label})");
            try
            {
                var binding = ReviewPromptChangeService.PullRequestHost(router, layer.Key.Host, layer.Key.Repo);
                var opened = await binding.Host.OpenPullRequestAsync(binding.Target, draft, ct);
                foreach (var p in list)
                {
                    (p.PullRequestNumber, p.PullRequestUrl, p.Branch, p.UpdatedAt, p.Problem) = (opened.Number, opened.Url, opened.Branch, now, null);
                    if (status is not null)
                        p.Status = status;
                }

                result.Add(new ReviewLearnPullRequestDto(layer.Key.LayerKind, layer.Key.Layer, layer.Key.Repo, ids, opened.Number, opened.Url, opened.Branch, null));
            }
            catch (Exception ex) when (ex is BadRequestException or CodeHostException)
            {
                var problem = Cap($"The pull request was not opened: {ex.Message}", 2000);
                foreach (var p in list)
                    (p.Problem, p.UpdatedAt) = (problem, now);
                result.Add(new ReviewLearnPullRequestDto(layer.Key.LayerKind, layer.Key.Layer, layer.Key.Repo, ids, null, null, null, problem));
            }
        }

        return result;
    }

    /// <summary>GitHub #204: the branch a proposal's pull request targets: the target bundle's (<c>TargetBundle:Branch</c>) for a file written there.</summary>
    private static string? BaseBranch(ReviewLearnSettings learn, ReviewLearnProposal p) =>
        learn.TargetFor(p.Repo) is { Bundle.Branch: { Length: > 0 } branch } target && target.Layer == WrittenLayer(p) ? branch.Trim() : null;

    private static string Cap(string text, int max) => text.Length <= max ? text : text[..max];

    private static string Short(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
