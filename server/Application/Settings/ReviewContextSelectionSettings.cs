namespace Antiphon.Server.Application.Settings;

public sealed class ReviewContextSelectionSettings
{
    public const string SectionName = "Review:ContextSelection";

    public ReviewVerifyContextSettings Verify { get; set; } = new();
    public ReviewSplitterSettings Splitters { get; set; } = new();
}

public enum ReviewVerifyContextMode { Diff, Units }

public sealed class ReviewVerifyContextSettings
{
    public ReviewVerifyContextMode Mode { get; set; }
    public int BudgetTokens { get; set; } = 4_000;
}

public sealed class ReviewSplitterSettings
{
    public int MaxUnitTokens { get; set; } = 1_500;
}
