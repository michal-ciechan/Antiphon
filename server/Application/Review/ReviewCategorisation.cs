using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;

namespace Antiphon.Server.Application.Review;

/// <summary>What categorise concluded: the change kind, the blast radius on a 1-5 scale each, and the categories.</summary>
public sealed record CategorisationOutcome(
    string ChangeKind,
    int Reach,
    int ExternalContract,
    int Data,
    int RollbackAtRelease,
    int ReversalAfterMonths,
    int Exposure,
    IReadOnlyList<string> Categories)
{
    /// <summary>
    /// GitHub #156 follow-up: the "needs a person" reasons for uncertain gate-driving answers (an answer within
    /// <c>CutoffMargin</c> of its gate's cut-off, or samples that disagree with <c>VarianceRoute: human</c>), each naming the
    /// uncertainty; the human-approval question adds them. Null when no question has a margin or a human route (the default),
    /// empty when the check ran and found none.
    /// </summary>
    public IReadOnlyList<string>? NeedsPerson { get; init; }
}

/// <summary>
/// The categorise node (design 4.3): one batched decision call over a state built from the title,
/// description, changed files and a diff excerpt. The per-risk-area questions and code-only
/// evidence of design 4.3 come later.
/// </summary>
public static class ReviewCategorisation
{
    private const int MaxRepoPolicyChars = 16_384;
    private static readonly JsonSerializerOptions RepoPolicyJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public const string DefaultChain = "decisions-default";
    public const int MaxDescriptionChars = 4_000;
    public const int MaxStateFiles = 300;
    public const int MaxDiffChars = 24_000;

    /// <summary>A yes/no answer at or above this probability of yes adds its category.</summary>
    public const double CategoryThreshold = 0.5;

    public static readonly IReadOnlyList<string> ChangeKinds = ["feature", "bugfix", "refactor", "test", "docs", "infra", "dependency"];

    /// <summary>The design 4.3 question set, in its order.</summary>
    public static readonly IReadOnlyList<DecisionQuestion> Questions =
    [
        new("change_kind", DecisionQuestionKind.Choice, "What kind of change is this?", ChangeKinds.Select(k => new DecisionOption(k)).ToList()),
        DecisionQuestion.Noul("external_contract",
            "Does this change an API, message schema, public type, CLI flag or config key that other teams, systems or users rely on?"),
        DecisionQuestion.Noul("persistent_data",
            "Does this change database schema, migrations, stored data, or a persisted file or message format?"),
        Score("reach", "How many components, callers or services does this affect?",
            "One place", "A few", "A module", "Many modules", "System-wide"),
        Score("rollback_at_release", "If this breaks on release, how hard is it to roll back?",
            "Trivial", "Easy", "Moderate", "Hard", "Very hard"),
        Score("reversal_after_months", "After months in production, how hard is it to undo this design?",
            "Trivial", "Easy", "Moderate", "Hard", "One-way door"),
        Score("exposure", "How user-facing and high-traffic is the changed behaviour?",
            "Internal only", "Low", "Medium", "High", "Critical path"),
    ];

    public static IReadOnlyList<DecisionQuestion> BuildQuestions(ReviewCategoriseSettings settings) =>
        Questions.Select(question =>
        {
            if (!settings.Questions.TryGetValue(question.Name, out var policy))
                return question;

            return question with
            {
                Instructions = policy.Instructions ?? question.Instructions,
                Options = question.Options.Select(option => option with
                {
                    Description = policy.LevelDescriptions.GetValueOrDefault(option.Value) ?? option.Description,
                }).ToList(),
            };
        }).ToList();

    internal static ReviewCategoriseSettings ApplyRepoPolicy(ReviewCategoriseSettings instance, string json)
    {
        if (json.Length > MaxRepoPolicyChars)
            throw new FormatException("The categorise review policy exceeds the length limit.");

        ReviewCategoriseSettings repo;
        try
        {
            repo = JsonSerializer.Deserialize<ReviewCategoriseSettings>(json, RepoPolicyJson)
                ?? throw new JsonException();
        }
        catch (JsonException)
        {
            throw new FormatException("The categorise review policy is not a valid settings object.");
        }

        if (repo.Questions is null || repo.SectionOrder is null || repo.SectionOrder.Any(string.IsNullOrWhiteSpace)
            || repo.Questions.Any(pair => pair.Value?.LevelDescriptions is null)
            || !ValidScorePolicy(repo.ScoreReading, repo.TailProbability)
            || repo.Questions.Values.Any(question => !ValidScorePolicy(question.ScoreReading, question.TailProbability))
            || repo.SamplingProblems().Count > 0)
            throw new FormatException("The categorise review policy contains invalid settings.");

        var questions = new Dictionary<string, ReviewCategoriseQuestionSettings>(instance.Questions, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, question) in repo.Questions)
        {
            var inherited = questions.GetValueOrDefault(name) ?? new ReviewCategoriseQuestionSettings();
            var descriptions = new Dictionary<string, string>(inherited.LevelDescriptions, StringComparer.OrdinalIgnoreCase);
            foreach (var (level, description) in question.LevelDescriptions)
                descriptions[level] = description;
            questions[name] = new ReviewCategoriseQuestionSettings
            {
                Instructions = question.Instructions ?? inherited.Instructions,
                LevelDescriptions = descriptions,
                ScoreReading = question.ScoreReading ?? inherited.ScoreReading,
                TailProbability = question.TailProbability ?? inherited.TailProbability,
                // GitHub #156: a repo may sample a question (or change how); unset fields keep the instance's.
                Samples = question.Samples ?? inherited.Samples,
                SampleProviders = question.SampleProviders.Count > 0 ? question.SampleProviders : inherited.SampleProviders,
                Aggregate = question.Aggregate ?? inherited.Aggregate,
                VarianceThreshold = question.VarianceThreshold ?? inherited.VarianceThreshold,
                // GitHub #156 follow-up: first-entry sampling, the variance route and the cut-off margin with its route.
                SampleFirstEntry = question.SampleFirstEntry ?? inherited.SampleFirstEntry,
                VarianceRoute = question.VarianceRoute ?? inherited.VarianceRoute,
                CutoffMargin = question.CutoffMargin ?? inherited.CutoffMargin,
                UncertainRoute = question.UncertainRoute ?? inherited.UncertainRoute,
            };
        }

        return new ReviewCategoriseSettings
        {
            Questions = questions,
            SectionOrder = repo.SectionOrder.Count > 0 ? repo.SectionOrder : instance.SectionOrder,
            Preamble = repo.Preamble ?? instance.Preamble,
            ScoreReading = repo.ScoreReading ?? instance.ScoreReading,
            TailProbability = repo.TailProbability ?? instance.TailProbability,
        };
    }

    private static bool ValidScorePolicy(string? reading, double? tailProbability) =>
        (reading is null or "round-mean" or "mode" or "tail") && (tailProbability is null or (>= 0 and <= 1));

    /// <summary>
    /// The decision state: title, description, scope, the file list with stats, and a window of the diff (GitHub #77):
    /// production code first, then tests, then config and docs, then snapshots, fixtures and generated files (GitHub #138),
    /// with the files left out named and the summarised classes counted.
    /// </summary>
    public static string BuildState(string title, string? description, string scope, IReadOnlyList<CodeHostChangedFile> files, string? diff,
        string? diffNote, int diffBudget = MaxDiffChars) =>
        BuildState(title, description, scope, files, string.IsNullOrEmpty(diff) ? null : ReviewDiffWindow.Build(diff, diffBudget), diffNote);

    public static string BuildState(string title, string? description, string scope, IReadOnlyList<CodeHostChangedFile> files, DiffWindow? window,
        string? diffNote, ReviewCategoriseSettings? settings = null)
    {
        var additions = files.Sum(f => f.Additions);
        var deletions = files.Sum(f => f.Deletions);
        var changedFiles = new StringBuilder()
            .Append("Changed files: ").Append(files.Count).Append(", +").Append(additions).Append(" -").Append(deletions)
            .Append(", size ").AppendLine(ReviewIntake.SizeBucket(additions + deletions));
        foreach (var file in files.Take(MaxStateFiles))
            changedFiles.AppendLine(ReviewIntake.FileLine(file));
        if (files.Count > MaxStateFiles)
            changedFiles.Append("... and ").Append(files.Count - MaxStateFiles).AppendLine(" more files");
        changedFiles.AppendLine();
        var diff = new StringBuilder();
        if (diffNote is not null)
            diff.AppendLine(diffNote);
        if (window is { Files: > 0 })
        {
            diff.AppendLine(window.Complete
                    ? "Diff:"
                    : $"Diff ({window.DescribeByClass()}; production code first, then tests, then config and docs, then snapshots, fixtures and generated files):")
                .AppendLine(window.Text);
        }

        var sections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["title"] = new StringBuilder().Append("Title: ").AppendLine(title).AppendLine().ToString(),
            ["description"] = new StringBuilder().AppendLine("Description:")
                .AppendLine(string.IsNullOrWhiteSpace(description) ? "(none)" : Truncate(description.Trim(), MaxDescriptionChars))
                .AppendLine().ToString(),
            ["scope"] = new StringBuilder().Append("Scope: ").AppendLine(scope).ToString(),
            ["files"] = changedFiles.ToString(),
            ["diff"] = diff.ToString(),
        };
        var state = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(settings?.Preamble))
            state.AppendLine(settings.Preamble.Trim()).AppendLine();

        var order = (settings?.SectionOrder ?? []).Concat(sections.Keys).Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var name in order)
        {
            if (sections.TryGetValue(name, out var section))
                state.Append(section);
        }

        return state.ToString();
    }

    /// <summary>
    /// The outcome, or null with the questions that have no answer: refused by every entry of the
    /// chain. A yes/no probability maps to 1-5 as <c>1 + round(4p)</c>; a score is its level's position.
    /// </summary>
    public static CategorisationOutcome? Read(IReadOnlyDictionary<string, DecisionAnswer> answers, out IReadOnlyList<string> unanswered,
        ReviewCategoriseSettings? settings = null)
    {
        var missing = new List<string>();
        string? Choice(string name) => Answer(name) is { Value: { } value } ? value : Missing(name);
        int Probability(string name) => NoulScore(Answer(name)) ?? MissingScore(name);
        int Level(string name) => LevelOf(name, Answer(name), settings) ?? MissingScore(name);

        DecisionAnswer? Answer(string name) => answers.TryGetValue(name, out var a) && !a.Refused ? a : null;
        string? Missing(string name)
        {
            missing.Add(name);
            return null;
        }

        int MissingScore(string name)
        {
            missing.Add(name);
            return 0;
        }

        var kind = Choice("change_kind");
        var contract = Probability("external_contract");
        var data = Probability("persistent_data");
        var outcome = new CategorisationOutcome(kind ?? "", Level("reach"), contract, data, Level("rollback_at_release"),
            Level("reversal_after_months"), Level("exposure"), []);
        unanswered = missing;
        if (missing.Count > 0)
            return null;

        var categories = new List<string> { kind! };
        if (YesProbability(answers["external_contract"]) >= CategoryThreshold)
            categories.Add("external-contract");
        if (YesProbability(answers["persistent_data"]) >= CategoryThreshold)
            categories.Add("persistent-data");
        return outcome with { Categories = categories };
    }

    /// <summary>A yes/no answer on the 1-5 scale (<c>1 + round(4p)</c>), or null without a probability of yes.</summary>
    public static int? NoulScore(DecisionAnswer? answer) => answer?.Probabilities is { } p && p.TryGetValue("yes", out var yes)
        ? 1 + (int)Math.Round(Math.Clamp(yes, 0, 1) * 4, MidpointRounding.AwayFromZero)
        : null;

    /// <summary>
    /// A score question's level (1-5) read as configured (<c>round-mean</c> by the answer's label, <c>mode</c> or <c>tail</c>
    /// from its probabilities), or null for no answer.
    /// </summary>
    public static int? LevelOf(string name, DecisionAnswer? answer, ReviewCategoriseSettings? settings)
    {
        if (answer is null || answer.Refused || Questions.FirstOrDefault(q => q.Name == name) is not { } question)
            return null;
        var policy = settings?.Questions.GetValueOrDefault(name);
        var reading = policy?.ScoreReading ?? settings?.ScoreReading;
        if (answer.Probabilities is { Count: > 0 } probabilities && reading is "mode" or "tail")
        {
            var mass = question.Options.Select(option => probabilities.GetValueOrDefault(option.Value)).ToArray();
            var total = mass.Sum();
            if (total > 0)
            {
                // Resolve mode ties toward the higher risk level.
                if (reading == "mode")
                    return Array.LastIndexOf(mass, mass.Max()) + 1;

                // Pick the highest level whose upper-tail mass meets the configured probability.
                var requiredMass = (policy?.TailProbability ?? settings?.TailProbability ?? 0.5) * total;
                var tail = 0.0;
                for (var level = mass.Length; level > 1; level--)
                {
                    tail += mass[level - 1];
                    if (tail >= requiredMass)
                        return level;
                }

                return 1;
            }
        }

        var index = answer.Value is { } value ? question.Options.ToList().FindIndex(o => o.Value == value) : -1;
        return index >= 0 ? index + 1 : null;
    }

    public static string Describe(CategorisationOutcome o) =>
        $"{o.ChangeKind}; reach {o.Reach}, contract {o.ExternalContract}, data {o.Data}, rollback {o.RollbackAtRelease}, "
        + $"reversal {o.ReversalAfterMonths}, exposure {o.Exposure} (1-5); categories {string.Join(", ", o.Categories)}";

    private static double YesProbability(DecisionAnswer answer) =>
        answer.Probabilities is { } p && p.TryGetValue("yes", out var yes) ? yes : 0;

    private static DecisionQuestion Score(string name, string instructions, params string[] levels) =>
        new(name, DecisionQuestionKind.Score, instructions, levels.Select(l => new DecisionOption(l)).ToList());

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
