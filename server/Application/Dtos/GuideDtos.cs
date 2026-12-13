namespace Antiphon.Server.Application.Dtos;

/// <summary>GitHub #241: one configuration guide on the Guides page: what it sets up, when you need it, and where to read it.</summary>
public sealed record GuideSummaryDto(string Id, string Title, string Summary, string When, bool RepoScoped, string MarkdownUrl, string PagePath);

/// <summary>
/// GitHub #241: what Antiphon knows about one repo it follows, for the home page's next steps: whether its flows are declared, the
/// built-in flow or not known yet, the first flow problem, how many environments it has and whether screens run on it.
/// </summary>
public sealed record GuideRepoDto(string Repo, string Flows, string? FlowProblem, int Environments, bool Screens);

/// <summary>
/// GitHub #241: <c>GET /api/guides</c>. The guides, and the repos Antiphon follows. <see cref="CanSeeRepos"/> is false for a sign-in that
/// reaches only reviews, whose repos are then not listed.
/// </summary>
public sealed record GuidesDto(IReadOnlyList<GuideSummaryDto> Guides, IReadOnlyList<GuideRepoDto> Repos, bool CanSeeRepos);

/// <summary>GitHub #241: <c>GET /api/guides/{id}/prompt</c>: the text to paste into a coding agent, and the facts it carries.</summary>
public sealed record GuidePromptDto(string Id, string? Repo, string Prompt, IReadOnlyList<string> Known);

public static class GuideFlowStates
{
    /// <summary>A flow file (or a flow layer) declares the repo's flows.</summary>
    public const string Declared = "declared";

    /// <summary>Every change on the repo uses the built-in flow: no flow file.</summary>
    public const string Builtin = "builtin";

    /// <summary>No change has been classified on the repo yet.</summary>
    public const string Unknown = "unknown";
}
