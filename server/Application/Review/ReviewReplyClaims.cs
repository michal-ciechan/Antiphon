using System.Globalization;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #382: the pull request's own commits, read from the code host at most once per sync and only when a reply needs them. A
/// host that cannot list them, or fails, backs nothing (<see cref="CommitsAsync"/> is null).
/// </summary>
public sealed class ReviewPullRequestCommits(ICodeHost host, CodeHostTarget target)
{
    private CodeHostPullRequest? _pr;
    private IReadOnlyList<CodeHostCommit>? _commits;
    private bool _read;
    private readonly Dictionary<string, AuthorCommitChange?> _changes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The commits between the live base and head; null when they could not be read.</summary>
    public async Task<IReadOnlyList<CodeHostCommit>?> CommitsAsync(CancellationToken ct)
    {
        if (_read)
            return _commits;
        _read = true;
        try
        {
            // The live head: a reply that names a commit is often written before the next push reaches the run.
            using (CodeHostCallContext.LiveReads())
                _pr = await host.GetPullRequestAsync(target, ct);
            _commits = await host.ListCommitsAsync(target, _pr.BaseSha, _pr.HeadSha, ct);
        }
        catch (CodeHostException)
        {
            _commits = null;
        }

        return _commits;
    }

    /// <summary>What <paramref name="commit"/> changed (a merge keeps only what the base side did not bring); null when it could not be read.</summary>
    public async Task<AuthorCommitChange?> ChangeAsync(CodeHostCommit commit, CancellationToken ct)
    {
        if (_changes.TryGetValue(commit.Sha, out var known))
            return known;
        try
        {
            return _changes[commit.Sha] = (await ReviewAuthorChange.ReadAsync(host, target, _pr!.BaseSha, [commit], ct)).FirstOrDefault();
        }
        catch (CodeHostException)
        {
            return _changes[commit.Sha] = null;
        }
    }
}

/// <summary>
/// GitHub #382: what a classified reply is recorded as once it is held against the pull request. The classifier reads text only, so its
/// "fixed" is the reply's word. It is recorded as <see cref="ReviewReplyIntent.Fixed"/> only when the reply names a commit of this pull
/// request that changes the finding's file. Any other is <see cref="ReviewReplyIntent.FixClaimed"/>, whatever its confidence: the finding
/// is WillFix and the next fix check decides. The classifier's own answer stays on the event and the learn signal.
/// </summary>
public static partial class ReviewReplyClaims
{
    /// <summary>The most commits of one reply looked up.</summary>
    private const int MaxCited = 5;

    [GeneratedRegex(@"(?<![0-9A-Za-z_-])[0-9a-f]{7,40}(?![0-9A-Za-z_-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShaLike();

    /// <summary>Settles each of <paramref name="classified"/> that says fixed; the others are returned as they are.</summary>
    /// <param name="commits">The pull request's commits; null when there is no code host to ask, which backs nothing.</param>
    public static async Task<IReadOnlyDictionary<string, ReviewReplyClassification>> SettleAsync(IReadOnlyList<ReviewPendingReply> replies,
        IReadOnlyDictionary<string, ReviewReplyClassification> classified, ReviewReplyIntentSettings settings, ReviewPullRequestCommits? commits,
        CancellationToken ct)
    {
        var settled = new Dictionary<string, ReviewReplyClassification>(classified, StringComparer.Ordinal);
        foreach (var reply in replies)
        {
            if (settled.TryGetValue(reply.Comment.CommentId, out var reading) && reading.Outcome == ReviewReplyIntent.Fixed)
                settled[reply.Comment.CommentId] = await FixedAsync(reply, reading, settings, commits, ct);
        }

        return settled;
    }

    private static async Task<ReviewReplyClassification> FixedAsync(ReviewPendingReply reply, ReviewReplyClassification reading,
        ReviewReplyIntentSettings settings, ReviewPullRequestCommits? commits, CancellationToken ct)
    {
        var (backed, note) = await EvidenceAsync(reply, commits, ct);
        if (backed)
            return reading with { Note = note };
        if (reading.Classifier == ReviewReplyIntents.ModelClassifier && settings.FixedMinConfidence is { } bar && (reading.Confidence ?? 0) < bar)
            return reading.As(ReviewReplyIntent.Other, string.Create(CultureInfo.InvariantCulture,
                $"Read as fixed at p={reading.Confidence ?? 0:0.00}, below ReplyIntent:FixedMinConfidence ({bar:0.00}). {note}"));
        return reading.As(ReviewReplyIntent.FixClaimed, note);
    }

    private static async Task<(bool Backed, string Note)> EvidenceAsync(ReviewPendingReply reply, ReviewPullRequestCommits? commits, CancellationToken ct)
    {
        var cited = CitedCommits(reply.Comment.Body);
        if (cited.Count == 0)
            return (false, "The reply names no commit; the next fix check decides.");
        if (commits is null || await commits.CommitsAsync(ct) is not { } listed)
            return (false, "The commit it names could not be checked; the next fix check decides.");
        var own = cited.Select(sha => listed.FirstOrDefault(c => c.Sha.StartsWith(sha, StringComparison.OrdinalIgnoreCase)))
            .OfType<CodeHostCommit>().DistinctBy(c => c.Sha).ToList();
        if (own.Count == 0)
            return (false, $"`{ReviewIntake.Short(cited[0])}` is not a commit of this pull request; the next fix check decides.");
        var file = reply.Finding.FilePath;
        foreach (var commit in own)
            if (file.Length > 0 && await commits.ChangeAsync(commit, ct) is { } change && change.Sections.ContainsKey(file))
                return (true, $"`{ReviewIntake.Short(commit.Sha)}` is in this pull request and changes `{file}`.");
        return (false, file.Length == 0 ? "The finding names no file to check the commit against; the next fix check decides."
            : $"`{ReviewIntake.Short(own[0].Sha)}` does not change `{file}`; the next fix check decides.");
    }

    /// <summary>What the reply's own text (quoted lines left out) names that could be a commit. Only a commit of the pull request counts.</summary>
    internal static IReadOnlyList<string> CitedCommits(string? text) =>
        ShaLike().Matches(ReviewReplyIntents.AnswerText(text)).Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxCited).ToList();
}
