using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #241: the Guides page and its copy prompts. <see cref="ListAsync"/> lists the configuration guides with the repos Antiphon
/// follows (whether each has its own flows, environments and screens), so the home page can say what to do next.
/// <see cref="PromptAsync"/> writes the text a person pastes into their own coding agent: the guide's Markdown URL, this site's address,
/// what Antiphon already knows about the repo (its flows and their problems, its screens.yaml, the environments it has seen), how to
/// check the result and open it as a pull request, and never a secret.
/// </summary>
public sealed class GuidesService(
    IAfterMergeStore afterMerge,
    IFlowStore flowStore,
    IScreensStore screensStore,
    FlowService flows,
    ScreensService screens,
    PersonDirectory directory,
    TimeProvider time,
    ILogger<GuidesService> logger)
{
    public const int LookbackDays = 30;
    public const int MaxRepos = 50;
    private const int MaxKnownChars = 300;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    public async Task<GuidesDto> ListAsync(ReviewViewer viewer, string baseUrl, CancellationToken ct)
    {
        var root = baseUrl.TrimEnd('/');
        var guides = ConfigGuides.All.Select(g => new GuideSummaryDto(g.Id, g.Title, g.Summary, g.When, g.RepoScoped, $"{root}/byoa/{g.Id}.md",
            $"/guides/{g.Id}")).ToList();
        if (!NeedsMeService.HasFleetAccess(viewer))
            return new GuidesDto(guides, [], false);
        return new GuidesDto(guides, await ReposAsync(ct), true);
    }

    /// <summary>The repos Antiphon follows: those with a change flow or an environment, or with screens runs, in the last month.</summary>
    private async Task<List<GuideRepoDto>> ReposAsync(CancellationToken ct)
    {
        var since = Now.AddDays(-LookbackDays);
        var tracked = await afterMerge.TrackedReposAsync(since, ct);
        var withScreens = await screensStore.ScreensReposAsync(since, ct);
        var names = tracked.Concat(withScreens).Select(r => r.Repo).Where(r => r.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Take(MaxRepos).ToList();
        if (names.Count == 0)
            return [];

        var rows = (await flowStore.ActiveAsync(5_000, ct)).GroupBy(r => r.Repo, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var environments = (await afterMerge.EnvironmentsAsync(null, ct)).Where(e => e.Declared)
            .GroupBy(e => e.Repo, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var screened = withScreens.Select(r => r.Repo).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return names.Select(repo =>
        {
            rows.TryGetValue(repo, out var active);
            var count = environments.GetValueOrDefault(repo);
            var state = active is { Count: > 0 }
                ? active.Any(r => r.Layer != FlowLayers.Builtin) ? GuideFlowStates.Declared : GuideFlowStates.Builtin
                : count > 0 ? GuideFlowStates.Declared : GuideFlowStates.Unknown;
            var problem = active?.Select(r => r.Problems).FirstOrDefault(p => !string.IsNullOrWhiteSpace(p));
            return new GuideRepoDto(repo, state, Cap(problem), count, screened.Contains(repo));
        }).ToList();
    }

    public async Task<GuidePromptDto> PromptAsync(string id, string? repo, ReviewHost host, ReviewViewer viewer, string baseUrl, CancellationToken ct)
    {
        var guide = ConfigGuides.Find(id) ?? throw new NotFoundException("guide", id);
        var root = baseUrl.TrimEnd('/');
        var name = string.IsNullOrWhiteSpace(repo) ? null : repo.Trim();
        if (name is not null && (name.Length > 200 || name.Count(c => c == '/') != 1))
            throw new ValidationException("repo", "Name the repo as owner/name.");

        var known = new List<string>();
        var fleet = NeedsMeService.HasFleetAccess(viewer);
        if (guide.RepoScoped && name is not null)
        {
            if (fleet)
                known.AddRange(await RepoFactsAsync(guide.Id, host, name, ct));
            else
                known.Add("Antiphon did not look at the repo: this sign-in reaches only reviews.");
        }
        else if (!guide.RepoScoped)
        {
            known.Add(await PersonFactAsync(viewer, ct));
        }

        return new GuidePromptDto(guide.Id, guide.RepoScoped ? name : null, Prompt(guide, guide.RepoScoped ? name : null, root, known), known);
    }

    private async Task<string> PersonFactAsync(ReviewViewer viewer, CancellationToken ct)
    {
        var teams = viewer.Teams.Count == 0 ? "no team Antiphon knows of" : $"teams {string.Join(", ", viewer.Teams.Take(10))}";
        var role = await directory.IsOperatorAsync(viewer.Login, ct) ? "an operator" : "not an operator";
        return $"I am {viewer.Login} on Antiphon ({teams}; {role}).";
    }

    private async Task<List<string>> RepoFactsAsync(string guide, ReviewHost host, string repo, CancellationToken ct)
    {
        var facts = new List<string>();
        if (guide is "flows" or "after-merge" or "add-a-repo")
            facts.AddRange(await FlowFactsAsync(host, repo, ct));
        if (guide is "after-merge")
            facts.AddRange(await EnvironmentFactsAsync(repo, ct));
        if (guide is "screens")
            facts.AddRange(await ScreensFactsAsync(host, repo, ct));
        if (guide is "add-a-repo")
        {
            var tracked = (await afterMerge.TrackedReposAsync(Now.AddDays(-LookbackDays), ct)).Any(r => string.Equals(r.Repo, repo, StringComparison.OrdinalIgnoreCase));
            facts.Insert(0, tracked
                ? $"Antiphon already follows {repo}: it has changes or environments there."
                : $"Antiphon has seen no change on {repo} in the last {LookbackDays} days.");
        }

        return facts;
    }

    private async Task<List<string>> FlowFactsAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        try
        {
            var catalog = await flows.CatalogAsync(host, repo, null, ct);
            var facts = new List<string>();
            var own = catalog.Flows.Where(f => f.Layer != FlowLayers.Builtin).ToList();
            if (own.Count == 0)
                facts.Add("No flow file at the default branch: the built-in flow (build, code, merge) applies.");
            foreach (var flow in own)
                facts.Add(Cap($"Flow {flow.Name}{(flow.Default ? " (default)" : "")} from {flow.Location} ({flow.Layer}): stages {string.Join(", ", flow.Stages.Select(s => s.Id))}.")!);
            facts.Add(catalog.Problems.Count == 0
                ? "Antiphon reports no problem in the flows."
                : Cap($"Problems Antiphon reports: {string.Join("; ", catalog.Problems.Take(5))}{(catalog.Problems.Count > 5 ? $" (and {catalog.Problems.Count - 5} more)" : "")}.")!);
            return facts;
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException or ValidationException)
        {
            logger.LogDebug(ex, "The flows of {Repo} could not be read for a guide prompt", repo);
            return [Cap($"Antiphon could not read the repo's flows ({ex.Message}).")!];
        }
    }

    private async Task<List<string>> EnvironmentFactsAsync(string repo, CancellationToken ct)
    {
        var environments = (await afterMerge.EnvironmentsAsync(repo, ct)).Where(e => e.Declared).OrderBy(e => e.Order).ToList();
        if (environments.Count == 0)
            return ["Antiphon has seen no environment on the repo yet."];
        return [Cap("Environments Antiphon has read: " + string.Join("; ", environments.Select(e =>
            $"{e.Key} ({e.Kind}{(e.Kind == DeployEnvironment.KindDeploy ? $", deployer {e.Deployer ?? DeployEnvironment.DeployerCi}" : "")})")) + ".")!];
    }

    private async Task<List<string>> ScreensFactsAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        if (await screens.ConfigAtHeadAsync(host, repo, ct) is not { } found)
            return ["Antiphon could not read the repo's default branch for .antiphon/screens.yaml."];
        var head = found.Head.Length > 12 ? found.Head[..12] : found.Head;
        if (found.Config is null)
            return [$"There is no {ScreensConfig.FilePath} at the default branch ({head})."];
        var config = found.Config;
        var facts = new List<string>
        {
            Cap($"{ScreensConfig.FilePath} at {head}: workdir {config.Workdir}, stories {config.Stories}, viewports {string.Join(", ", config.Viewports.Select(v => $"{v.Name} {v.Width}x{v.Height}"))}, scenario book {(config.Book is null ? "off" : config.Book)}.")!,
            found.Problems.Count == 0 ? "Antiphon reports no problem in it." : Cap($"Problems Antiphon reports: {string.Join("; ", found.Problems.Take(5))}.")!,
        };
        return facts;
    }

    internal static string Prompt(ConfigGuide guide, string? repo, string root, IReadOnlyList<string> known)
    {
        var text = new StringBuilder();
        text.Append("I want to configure Antiphon, our self-hosted control plane for AI agents and code review at ").Append(root);
        text.Append(repo is null ? ": " : $", for the repo {repo}: ").Append(guide.Title).AppendLine(".");
        text.AppendLine();
        text.Append("Read this guide first and follow it: ").Append(root).Append("/byoa/").Append(guide.Id).AppendLine(".md");
        text.Append("It sets up: ").AppendLine(guide.Summary);
        if (known.Count > 0)
        {
            text.AppendLine();
            text.AppendLine(repo is null ? "What Antiphon already knows:" : $"What Antiphon already knows about {repo}:");
            foreach (var fact in known)
                text.Append("- ").AppendLine(fact);
        }

        text.AppendLine();
        text.AppendLine("Do this:");
        if (guide.RepoScoped)
        {
            text.AppendLine("1. Read the repo's existing .antiphon/ files and the guide. Change only what this needs; keep what is there.");
            text.AppendLine("2. Write the files in the format the guide shows (each has an example).");
            text.Append("3. Check the result: ").AppendLine(Check(guide.Id, root, repo));
            text.AppendLine("4. Open it as a pull request on a new branch, saying what changed and why. Do not push to the default branch.");
        }
        else
        {
            text.AppendLine("1. Read the guide and tell me, in a few lines, what I can set myself and what needs an operator.");
            text.AppendLine("2. Walk me through the steps I asked for, one at a time, and check each one as the guide says.");
        }

        text.AppendLine();
        text.AppendLine("Never put a key, token or password in a file, a commit or your output. Ask me before anything you cannot undo.");
        // One line ending everywhere: the prompt is pasted into tools on any system.
        return text.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static string Check(string guide, string root, string? repo)
    {
        var name = repo ?? "<owner/name>";
        return guide switch
        {
            "flows" or "after-merge" => $"before you push, {CheckFile(root, ".antiphon/flows/<name>.yaml")} for each flow file you wrote. "
                + $"Once the branch is pushed, GET {root}/api/flows?repo={name}&sha=<your branch's commit> must list no problems too.",
            "screens" => $"before you push, {CheckFile(root, ".antiphon/screens.yaml")}. Once the pull request is open, "
                + $"GET {root}/api/screens?repo={name}&pr=<its number> shows the run, or why it was skipped.",
            "add-a-repo" => $"if you wrote .antiphon/review/policy.yaml, {CheckFile(root, ".antiphon/review/policy.yaml")} before you push. "
                + $"Then open a small pull request; a review run for it appears at {root}/reviews within a few minutes.",
            _ => "follow the guide's Check it section.",
        };
    }

    /// <summary>GitHub #242: the check that needs no push: the file's text through the reader Antiphon uses.</summary>
    private static string CheckFile(string root, string file) =>
        $"POST {root}/api/config/check with {{\"file\": \"{file}\", \"text\": \"<the whole file>\"}} must answer \"ok\": true with no problems";

    private static string? Cap(string? text) =>
        text is null ? null : text.Length <= MaxKnownChars ? text : text[..(MaxKnownChars - 1)] + "…";
}
