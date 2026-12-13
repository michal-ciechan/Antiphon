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
/// reaches only reviews, whose repos are then not listed. GitHub #243: <see cref="YourRepos"/> are the repos the person may push to,
/// from their GitHub sign-in, listed even when <see cref="CanSeeRepos"/> is false.
/// </summary>
public sealed record GuidesDto(IReadOnlyList<GuideSummaryDto> Guides, IReadOnlyList<GuideRepoDto> Repos, bool CanSeeRepos,
    IReadOnlyList<GuideOwnRepoDto> YourRepos);

/// <summary>
/// GitHub #243: a repo the person may push to (GitHub reported write access when they signed in, through the GitHub App), and whether
/// Antiphon follows it: changes, environments or screens runs there in the last month, or it reviews the repo's pull requests.
/// </summary>
public sealed record GuideOwnRepoDto(string Repo, bool Followed);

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

/// <summary>
/// GitHub #242: <c>POST /api/config/check</c>. <see cref="File"/> is the file's path in the repo (<c>.antiphon/flows/default.yaml</c>,
/// <c>.antiphon/screens.yaml</c>, <c>.antiphon/review/policy.yaml</c>) and <see cref="Text"/> its whole text. <see cref="Repo"/> is
/// optional: it picks the instance's <c>Review:Policy:Repos</c> entry a review policy file is layered over.
/// </summary>
public sealed record ConfigCheckRequest(string? File, string? Text, string? Repo = null);

/// <summary>
/// GitHub #242: what the reader made of the file. <see cref="Problems"/> are what Antiphon would refuse (a flow with a problem is not
/// used; a policy layer with one is left out); <see cref="Warnings"/> are what it reads past. <see cref="Read"/> says, in a few lines,
/// what it understood (the flow's stages, the screens' viewports, the policy's sections), so an agent can see it read what was meant.
/// </summary>
public sealed record ConfigCheckDto(string File, string Kind, bool Ok, IReadOnlyList<string> Problems, IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Read);

public static class ConfigCheckKinds
{
    public const string Flow = "flow";
    public const string Screens = "screens";
    public const string ReviewPolicy = "review-policy";
}
