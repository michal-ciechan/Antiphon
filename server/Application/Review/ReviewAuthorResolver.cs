using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// GitHub #346: the stored author resolution of a pull request a service account opened: the deciding signal, every candidate, the
/// model's pick and confidence when it chose, and the head and body it read (so a new commit or an edited body resolves it again).
/// </summary>
public sealed record ReviewAuthorResolutionRecord(
    string By,
    IReadOnlyList<ReviewAuthorResolution.Candidate> Candidates,
    string Head,
    string BodyHash,
    DateTime At)
{
    public string? ModelPick { get; init; }
    public double? ModelConfidence { get; init; }

    /// <summary>Why the model did not choose, when the signals conflicted and it was not asked or failed.</summary>
    public string? ModelProblem { get; init; }

    /// <summary>Why the commits were not read (the host could not list them); the body and branch still counted.</summary>
    public string? CommitsProblem { get; init; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public static ReviewAuthorResolutionRecord? Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            return JsonSerializer.Deserialize<ReviewAuthorResolutionRecord>(json, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// GitHub #346 (design 11.5): resolves the author of a pull request a service account opened, at intake and again whenever a later read
/// sees a new head or an edited body, until a person has decided one of the run's gates. The author becomes the person behind the change
/// (<see cref="ReviewSubject.AuthorLogin"/>), the bot stays <see cref="ReviewSubject.OpenedByLogin"/>, and
/// <see cref="ReviewSubject.AuthorResolvedBy"/> names the deciding signal. When the signals name several people a decision chain chooses;
/// when none names anyone the author stays the bot, marked <c>unknown</c>.
/// </summary>
public sealed class ReviewAuthorResolver(
    CodeHostRouter router,
    IOptions<ReviewAuthorSettings> settings,
    IOptions<ReviewSettings> review,
    TimeProvider time,
    ILogger<ReviewAuthorResolver> logger,
    ITeamHomeStore? people = null,
    DecisionChain? decisions = null,
    IReviewServiceStore? runs = null,
    ICardStore? cards = null)
{
    public const string QuestionName = "author";
    public const int MaxBodyChars = 4_000;

    /// <summary>Whether <paramref name="login"/> is a service account whose pull requests are resolved.</summary>
    public bool IsServiceAccount(string? login) => ReviewAuthorResolution.Matches(login, ServiceAccounts);

    private IReadOnlyList<string> ServiceAccounts => settings.Value.ServiceAccounts ?? review.Value.RunsList.EffectiveServiceAccounts;

    /// <summary>
    /// Resolves (or re-resolves) <paramref name="subject"/>'s author from <paramref name="pr"/> as the code host just returned it. Does
    /// nothing for a local review, a PR a person opened, when off, when the head and body are what it last read, or once a person has
    /// decided one of the gates of <paramref name="runId"/> (null at intake, before the run has any).
    /// </summary>
    public async Task ApplyAsync(ReviewSubject subject, CodeHostPullRequest pr, Guid? runId, CancellationToken ct)
    {
        var options = settings.Value;
        if (!options.Enabled || subject.PrNumber is null || subject.Host == ReviewHost.Local)
            return;
        var opener = subject.OpenedByLogin is { Length: > 0 } opened ? opened : pr.AuthorLogin;
        if (!IsServiceAccount(opener))
            return;
        var previous = ReviewAuthorResolutionRecord.Read(subject.AuthorResolutionJson);
        var bodyHash = Hash(pr.Description);
        if (previous is not null && string.Equals(previous.Head, pr.HeadSha, StringComparison.OrdinalIgnoreCase) && previous.BodyHash == bodyHash)
            return;
        if (previous is not null && runId is { } run && runs is not null
            && (await runs.GateDecidersAsync(run, ct)).Any(by => by.Length > 0 && !IsServiceAccount(by)
                && !string.Equals(by, Execution.ReviewWalk.BotLogin, StringComparison.OrdinalIgnoreCase)))
            return;

        IReadOnlyList<CodeHostCommit> commits = [];
        string? commitsProblem = null;
        try
        {
            var binding = router.Resolve(subject);
            commits = pr.BaseSha.Length > 0 && pr.HeadSha.Length > 0
                ? await binding.Host.ListCommitsAsync(binding.Target, pr.BaseSha, pr.HeadSha, ct) ?? [] : [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            commitsProblem = ex.Message;
            logger.LogWarning(ex, "Author resolution for {Repo}#{Number}: the commits could not be read", subject.Repo, subject.PrNumber);
        }

        var directory = people is null ? [] : await people.ListUsersAsync(ct);
        var known = people is null ? [] : (await people.ListMembershipsAsync(null, null, ct)).Select(m => m.Login).ToList();
        var keys = ReviewAuthorResolution.TicketKeys(pr.Title, pr.HeadRef);
        var tickets = cards is null || keys.Count == 0 ? [] : (await cards.TicketPeopleAsync(keys, ct))
            .Where(t => (t.OwnerLogin ?? t.CreatedByLogin) is { Length: > 0 })
            .Select(t => new ReviewAuthorResolution.TicketPerson(t.Key, (t.OwnerLogin is { Length: > 0 } owner ? owner : t.CreatedByLogin)!))
            .ToList();
        var outcome = ReviewAuthorResolution.Resolve(new ReviewAuthorResolution.Input(opener, pr.Description, pr.HeadRef, commits,
            directory.Select(u => new ReviewAuthorResolution.Person(u.UserName, u.DisplayName, u.Email)).ToList(), known,
            ServiceAccounts, options.EffectiveIgnoreIdentities, options.EffectiveRequestedByPatterns) { Tickets = tickets });

        var login = outcome.Login;
        var by = outcome.By;
        string? pick = null, modelProblem = null;
        double? confidence = null;
        if (outcome.Conflict)
        {
            (pick, confidence, modelProblem) = await ChooseAsync(subject, pr, opener, outcome, ct);
            if (pick is not null)
                (login, by) = (pick, ReviewAuthorResolution.Model);
        }

        subject.OpenedByLogin = opener;
        if (login is not null)
        {
            subject.AuthorLogin = login;
            subject.AuthorDisplayName = directory.FirstOrDefault(u => string.Equals(u.UserName, login, StringComparison.OrdinalIgnoreCase))?.DisplayName;
        }
        else
        {
            subject.AuthorLogin = opener;
            subject.AuthorDisplayName = pr.AuthorDisplayName;
        }

        subject.AuthorResolvedBy = by;
        subject.AuthorResolutionJson = new ReviewAuthorResolutionRecord(by, outcome.Candidates, pr.HeadSha, bodyHash, time.GetUtcNow().UtcDateTime)
        {
            ModelPick = pick,
            ModelConfidence = confidence,
            ModelProblem = modelProblem,
            CommitsProblem = commitsProblem,
        }.ToJson();
    }

    /// <summary>A decision chain's choice between the people the signals named; null with the reason when it was not asked or failed.</summary>
    private async Task<(string? Pick, double? Confidence, string? Problem)> ChooseAsync(ReviewSubject subject, CodeHostPullRequest pr, string opener,
        ReviewAuthorResolution.Outcome outcome, CancellationToken ct)
    {
        if (settings.Value.EffectiveChain is not { } chain)
            return (null, null, "no decision chain is set (Review:Authors:Chain is blank)");
        if (decisions is null)
            return (null, null, "no decision chain is available");
        var people = outcome.People;
        var state = new StringBuilder()
            .AppendLine($"Pull request {subject.Repo}#{subject.PrNumber}: {pr.Title}")
            .AppendLine($"Opened by the service account {opener}, on behalf of a person. Branch: {pr.HeadRef}.")
            .AppendLine()
            .AppendLine("Body:")
            .AppendLine(pr.Description is { Length: > MaxBodyChars } body ? body[..MaxBodyChars] + "…" : pr.Description ?? "(none)")
            .AppendLine()
            .AppendLine("What names a person:");
        foreach (var candidate in outcome.Candidates)
            state.AppendLine($"- {candidate.Login} ({candidate.Signal}): {candidate.Evidence}");
        var question = new DecisionQuestion(QuestionName, DecisionQuestionKind.Choice,
            "Who asked for this change and answers for it (the person the service account opened it for)?",
            people.Select(p => new DecisionOption(p, string.Join("; ", outcome.Candidates.Where(c => string.Equals(c.Login, p, StringComparison.OrdinalIgnoreCase))
                .Select(c => c.Signal).Distinct()))).ToList());
        try
        {
            var result = await decisions.DecideAsync(chain, new DecisionRequest(state.ToString(), [question]), ct);
            if (!result.Answers.TryGetValue(QuestionName, out var answer) || answer.Refused || answer.Value is null)
                return (null, null, "the model gave no answer");
            var pick = people.FirstOrDefault(p => string.Equals(p, answer.Value.Trim().TrimStart('@'), StringComparison.OrdinalIgnoreCase));
            return pick is null ? (null, null, $"the model chose '{answer.Value}', who is not a candidate") : (pick, answer.Confidence, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Author resolution for {Repo}#{Number}: the decision chain {Chain} failed", subject.Repo, subject.PrNumber, chain);
            return (null, null, $"the decision chain {chain} failed: {ex.Message}");
        }
    }

    private static string Hash(string? body) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body ?? "")))[..16];
}
