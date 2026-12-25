namespace Antiphon.Server.Application.Settings;

public sealed class ReviewContextSelectionSettings
{
    public const string SectionName = "Review:ContextSelection";

    public ReviewVerifyContextSettings Verify { get; set; } = new();
    public ReviewPackContextSettings Packs { get; set; } = new();
    public ReviewSplitterSettings Splitters { get; set; } = new();
}

public enum ReviewPackContextMode { Diff, UnitsPerCheck }

public sealed class ReviewPackContextSettings
{
    public ReviewPackContextMode Mode { get; set; }
    public int BudgetTokens { get; set; } = 4_000;
}

public enum ReviewVerifyContextMode { Diff, Units }
public enum ReviewContextPool { ChangedFiles, ChangedAndRelated }
public enum ReviewContextScorerKind { Heuristic, DecisionModel }
public enum ReviewContextQuestionKind { Noul, Score }
public enum ReviewContextScoreReading { Mean, Mode }

public sealed class ReviewVerifyContextSettings
{
    public ReviewVerifyContextMode Mode { get; set; }
    public int BudgetTokens { get; set; } = 4_000;
    public ReviewContextPool Pool { get; set; }
    public ReviewContextScorerSettings[] Scorers { get; set; } = [];
}

public sealed class ReviewContextScorerSettings
{
    public ReviewContextScorerKind Kind { get; set; }
    public string Chain { get; set; } = "context-relevance";
    public ReviewContextQuestionKind Question { get; set; }
    public string Instructions { get; set; } = "Is this code unit needed to judge whether the finding holds at head?";
    public string[]? LevelDescriptions { get; set; }
    public ReviewContextScoreReading ScoreReading { get; set; }
    public int MaxStateTokens { get; set; } = 30_000;
    public int MaxQuestionChars { get; set; } = 150_000;
}

public sealed class ReviewSplitterSettings
{
    public int MaxUnitTokens { get; set; } = 1_500;
    public bool TreeSitterEnabled { get; set; }
}
