using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>What intake read from the code host: the PR with its pinned SHAs, and its changed files.</summary>
public sealed record IntakeSnapshot(CodeHostPullRequest PullRequest, IReadOnlyList<CodeHostChangedFile> Files,
    ReviewOwnerResolution? Owners = null)
{
    public int Additions => Files.Sum(f => f.Additions);
    public int Deletions => Files.Sum(f => f.Deletions);

    /// <summary>
    /// GitHub #137: the counted and total size. <see cref="ReviewIntake"/> measures it under the repo's <c>SizeExclude</c>;
    /// a snapshot made elsewhere gets the default exclusions.
    /// </summary>
    public ReviewSize Size { get; init; } = ReviewSize.Measure(Files);

    /// <summary>The counted size's bucket (GitHub #137): what the large-PR gate reads.</summary>
    public string SizeBucket => Size.Bucket;

    /// <summary>
    /// GitHub #212: the pull request's own head when intake read a pinned range (an eval case's <c>baseSha</c>/<c>headSha</c>) in place
    /// of the PR's current one; null when the read was not pinned. <see cref="PullRequest"/> then carries the pinned SHAs.
    /// </summary>
    public string? PullRequestHeadSha { get; init; }
}

/// <summary>
/// GitHub #212: a pinned intake: the base and head the run reviewed (an eval case's <c>baseSha</c>/<c>headSha</c>) and the pull request's own
/// head when intake read it. <see cref="Moved"/>: the PR's head is not the pinned one (the author pushed since the case was written).
/// </summary>
public sealed record ReviewIntakePin(string BaseSha, string HeadSha, string PullRequestHeadSha)
{
    public bool Moved => !string.Equals(HeadSha, PullRequestHeadSha, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Intake (design 4.1) as far as this slice goes: resolves the subject's code host, pins the base
/// and head SHAs, lists the changed files and resolves their code owners (GitHub #75). Mirrors, policy at
/// the base SHA, areas and languages come later. The intake node's summary carries the size bucket, the
/// owners with their source, and the file list.
/// </summary>
public sealed class ReviewIntake(CodeHostRouter router, Microsoft.Extensions.Options.IOptions<Antiphon.Server.Application.Settings.ReviewSettings>? settings = null,
    Microsoft.Extensions.Options.IOptions<Antiphon.Server.Application.Settings.ReviewPolicySettings>? policy = null, ReviewFileClassifier? classifier = null,
    IReviewExtensionRegistry? extensions = null, ILocalStore? store = null)
{
    /// <summary>
    /// The intake node's output: where the subject's owners came from (null when owners were not resolved), and the PR's
    /// counted and total size (GitHub #137).
    /// </summary>
    /// <param name="Pin">GitHub #212: the pinned range the run reviewed in place of the PR's current one; null (left out) when not pinned.</param>
    public sealed record IntakeOutput(string? OwnersSource, ReviewSize? Size = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        ReviewIntakePin? Pin = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<ReviewExtensionCallAudit>? OwnerExtensionCalls = null);

    public const string NodeId = "intake";

    /// <summary>Files listed in a node summary before it says how many more there are.</summary>
    public const int SummaryFileLimit = 200;

    public Task<IntakeSnapshot> ReadAsync(ReviewHost host, string repo, int? prNumber, string? baseRef, string? headRef, CancellationToken ct) =>
        ReadAsync(host, repo, prNumber, baseRef, headRef, expectedRepositoryKey: null, ct);

    /// <param name="pin">GitHub #212: a range to review in place of the pull request's current base and head (an eval case's pinned
    /// <c>baseSha</c>/<c>headSha</c>; a blank base keeps the PR's); the PR is still read for its title, state and identity.</param>
    public Task<IntakeSnapshot> ReadAsync(ReviewHost host, string repo, int? prNumber, string? baseRef, string? headRef,
        string? expectedRepositoryKey, CancellationToken ct, CodeHostPullRequest? fresh = null, CodeHostRange? pin = null)
    {
        var binding = router.Resolve(host, repo, prNumber, baseRef, headRef);
        binding = binding with { Target = binding.Target with { Repository = CodeHostRepositoryIdentity.Parse(expectedRepositoryKey) } };
        return ReadAsync(binding, ct, fresh, pin);
    }

    public Task<IntakeSnapshot> ReadAsync(ReviewSubject subject, CancellationToken ct, CodeHostPullRequest? fresh = null, CodeHostRange? pin = null) =>
        ReadAsync(router.Resolve(subject), ct, fresh, pin);

    private async Task<IntakeSnapshot> ReadAsync(CodeHostBinding binding, CancellationToken ct, CodeHostPullRequest? fresh = null, CodeHostRange? pin = null)
    {
        using var attribution = CodeHostCallContext.Intake();
        var live = fresh ?? await binding.Host.GetPullRequestAsync(binding.Target, ct);
        if (binding.Target.Repository is { } expected && live.Repository != expected)
            throw new CodeHostException(CodeHostFailureKind.NotFound, "The pull request belongs to a different repository identity.");
        // GitHub #212: a pinned range is reviewed as pinned, whatever the PR's head is now. GitHub #259: its files are listed for the pinned
        // SHAs, not from the PR's own endpoints (which answer for the PR's current head).
        if (pin is not null)
            binding = binding with { Target = binding.Target with { PinnedRange = true } };
        var pr = pin is null ? live : live with
        {
            BaseSha = string.IsNullOrWhiteSpace(pin.BaseSha) ? live.BaseSha : pin.BaseSha.Trim(),
            HeadSha = pin.HeadSha.Trim(),
        };
        var files = await binding.Host.ListChangedFilesAsync(binding.Target, new CodeHostRange(pr.BaseSha, pr.HeadSha), ct);
        var ownerBinding = binding with { Target = binding.Target with { Repository = live.Repository } };
        var owners = await ReviewCodeOwners.ResolveAsync(ownerBinding, binding.Target.Repo, pr.BaseSha, files,
            settings?.Value.Owners ?? new Antiphon.Server.Application.Settings.ReviewOwnerSettings(), extensions, ct, store);
        return new IntakeSnapshot(pr, files, owners)
        {
            Size = ReviewSize.Measure(files, policy?.Value.ForRepo(binding.Target.Repo).Policy, classifier),
            PullRequestHeadSha = pin is null ? null : live.HeadSha,
        };
    }

    /// <summary>
    /// Pins the snapshot's refs and SHAs on the subject and the iteration, and completes the intake
    /// node with the summary. The title and author are the caller's: a manual title wins at creation.
    /// </summary>
    public static void Apply(ReviewSubject subject, ReviewIteration iteration, ReviewNodeExecution node, IntakeSnapshot snapshot, DateTime now,
        string? note = null)
    {
        var pr = snapshot.PullRequest;
        // GitHub #280: what the review queue's label:, draft: and size: filters read.
        if (pr.Labels is { } labels)
            subject.Labels = labels.Where(label => !string.IsNullOrWhiteSpace(label)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        subject.IsDraft = pr.IsDraft;
        subject.ChangedLines = snapshot.Size.CountedLines;
        subject.BaseRef = pr.BaseRef;
        subject.HeadRef = pr.HeadRef;
        subject.BaseSha = pr.BaseSha;
        subject.HeadSha = pr.HeadSha;
        if (pr.Url is not null)
            subject.Url = pr.Url;
        iteration.BaseSha = pr.BaseSha;
        iteration.HeadSha = pr.HeadSha;
        node.Kind = ReviewNodeKind.Code;
        node.Status = ReviewNodeStatus.Succeeded;
        node.StartedAt ??= now;
        node.CompletedAt = now;
        node.Outcome = null;
        var owners = snapshot.Owners;
        if (owners is not null)
        {
            subject.OwnerTeams = owners.Teams.ToList();
            subject.OwnerUsers = owners.Users.ToList();
            var line = owners.Any ? $"Owners: {string.Join(", ", owners.Teams.Concat(owners.Users))} ({owners.Source})" : $"Owners: none ({owners.Source})";
            note = string.IsNullOrWhiteSpace(note) ? line : note + "\n" + line;
        }

        // GitHub #212: a pinned range says so, and names the PR's own head when the author pushed since the case was written.
        var pin = snapshot.PullRequestHeadSha is { } live ? new ReviewIntakePin(pr.BaseSha, pr.HeadSha, live) : null;
        var detail = $"base {Short(pr.BaseSha)}, head {Short(pr.HeadSha)}" + (pin is null ? ""
            : pin.Moved ? $" (pinned by the eval case; the pull request's head is now {Short(pin.PullRequestHeadSha)})"
            : " (pinned by the eval case, the pull request's head)");
        node.OutputJson = System.Text.Json.JsonSerializer.Serialize(new IntakeOutput(owners?.Source, snapshot.Size, pin, owners?.ExtensionCalls), OutputJson);
        node.Summary = Summary(snapshot.Files, detail, note, snapshot.Size);
    }

    /// <summary>GitHub #212: the pinned range of the latest intake that recorded one; null when the run's intake was never pinned.</summary>
    public static ReviewIntakePin? Pin(IEnumerable<ReviewNodeExecution> nodes) =>
        nodes.Where(n => n.NodeId == NodeId && n.ItemKey == null && n.OutputJson is { Length: > 0 })
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .Select(n => TryOutput(n.OutputJson!)?.Pin)
            .FirstOrDefault(p => p is not null);

    /// <summary>GitHub #212: the range a later intake of the run re-reads (the run's pin), or null to read the PR's current head.</summary>
    public static CodeHostRange? PinnedRange(IEnumerable<ReviewNodeExecution> nodes) =>
        Pin(nodes) is { } pin ? new CodeHostRange(pin.BaseSha, pin.HeadSha) : null;

    /// <summary>GitHub #137: the PR's counted and total size from the latest intake output; null before an intake recorded one.</summary>
    public static ReviewSize? Size(IEnumerable<ReviewNodeExecution> nodes) =>
        nodes.Where(n => n.NodeId == NodeId && n.ItemKey == null && n.OutputJson is { Length: > 0 })
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .Select(n => TryOutput(n.OutputJson!)?.Size)
            .FirstOrDefault(s => s is not null);

    internal static ReviewRunStatus? EndedStatus(CodeHostPullRequest pr) => pr.State switch
    {
        CodeHostPullRequestState.Merged => ReviewRunStatus.Merged,
        CodeHostPullRequestState.Closed => ReviewRunStatus.Closed,
        _ => null,
    };

    private static readonly System.Text.Json.JsonSerializerOptions OutputJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>Where the subject's owners came from, from the latest intake output; null before an intake recorded one.</summary>
    public static string? OwnersSource(IEnumerable<ReviewNodeExecution> nodes) =>
        nodes.Where(n => n.NodeId == NodeId && n.ItemKey == null && n.OutputJson is { Length: > 0 })
            .OrderByDescending(n => n.Iteration).ThenByDescending(n => n.Sequence)
            .Select(n => TryOutput(n.OutputJson!)?.OwnersSource)
            .FirstOrDefault(s => s is not null);

    private static IntakeOutput? TryOutput(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<IntakeOutput>(json, OutputJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// <c>12 files, +340 -20, size M</c>, the detail, the note, then one line per file (status, path,
    /// stats) up to <see cref="SummaryFileLimit"/>. With <paramref name="size"/> (GitHub #137) the size is the counted one,
    /// with the total beside it when files were left out: <c>size M (151 counted lines; 1478 total, XL, incl. 218
    /// snapshot/fixture files)</c>; without it, every changed line counts.
    /// </summary>
    public static string Summary(IReadOnlyList<CodeHostChangedFile> files, string? detail = null, string? note = null, ReviewSize? size = null)
    {
        var additions = files.Sum(f => f.Additions);
        var deletions = files.Sum(f => f.Deletions);
        var text = new StringBuilder()
            .Append(files.Count).Append(files.Count == 1 ? " file" : " files")
            .Append(", +").Append(additions).Append(" -").Append(deletions)
            .Append(", ").Append(size?.Describe() ?? "size " + SizeBucket(additions + deletions));
        if (!string.IsNullOrWhiteSpace(detail))
            text.Append(", ").Append(detail);
        if (!string.IsNullOrWhiteSpace(note))
            text.Append('\n').Append(note);
        foreach (var file in files.Take(SummaryFileLimit))
            text.Append('\n').Append(FileLine(file));
        if (files.Count > SummaryFileLimit)
            text.Append("\n... and ").Append(files.Count - SummaryFileLimit).Append(" more");
        return text.ToString();
    }

    public static string FileLine(CodeHostChangedFile file)
    {
        var path = file.PreviousPath is { Length: > 0 } previous && previous != file.Path ? $"{previous} -> {file.Path}" : file.Path;
        return $"{StatusLetter(file.Status)} {path} (+{file.Additions} -{file.Deletions})";
    }

    /// <summary>Changed lines (added plus deleted): XS under 10, S under 50, M under 250, L under 1000, else XL.</summary>
    public static string SizeBucket(int changedLines) => changedLines switch
    {
        < 10 => "XS",
        < 50 => "S",
        < 250 => "M",
        < 1000 => "L",
        _ => "XL",
    };

    public static string Short(string? sha) => string.IsNullOrEmpty(sha) ? "?" : sha.Length <= 7 ? sha : sha[..7];

    private static char StatusLetter(CodeHostFileStatus status) => status switch
    {
        CodeHostFileStatus.Added => 'A',
        CodeHostFileStatus.Modified => 'M',
        CodeHostFileStatus.Deleted => 'D',
        CodeHostFileStatus.Renamed => 'R',
        CodeHostFileStatus.Copied => 'C',
        _ => '?',
    };
}

/// <summary>Wakes the workflow executor when a run has work, so it need not wait for its next poll.</summary>
public sealed class ReviewExecutorSignal
{
    private readonly SemaphoreSlim _signal = new(0, 1);

    public void Wake()
    {
        try
        {
            _signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signalled.
        }
    }

    /// <summary>Waits until woken or <paramref name="timeout"/> passes. Throws only when <paramref name="ct"/> is cancelled.</summary>
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _signal.WaitAsync(timeout, ct);
}
