using Antiphon.RepoCommands;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Screens;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #242: checks one Antiphon configuration file from its text, before it is pushed (<c>POST /api/config/check</c>). Each kind is
/// read by the reader Antiphon reads it with at a commit:
/// <list type="bullet">
/// <item><c>.antiphon/flows/*.yaml</c>: <see cref="FlowParser"/> (which also reads the stages' environments, <see cref="EnvironmentSpecs"/>),
/// with the flow catalog's size cap.</item>
/// <item><c>.antiphon/screens.yaml</c>: <see cref="ScreensConfig.Parse"/>.</item>
/// <item><c>.antiphon/commands.yaml</c> (GitHub #257): <see cref="RepoCommandsFile.Parse"/>, the reader a Command schedule's fire and a runner use.</item>
/// <item><c>.antiphon/review/policy.yaml</c>: the triggers and policy readers (<see cref="ReviewTriggerRepoFile"/>), then the policy layering a
/// review runs (<see cref="ReviewPolicyLayering.Resolve"/>) over this instance's <c>Review:Policy</c>, every <c>policyPaths</c> entry applied
/// as if the change touched it, so a value a review would leave out is a problem here.</item>
/// </list>
/// It reads no repo, no commit and nothing stored, and stores nothing: the answer depends on the text and the instance policy alone.
/// Cross-file rules (two flows marked <c>default: true</c>, a team flow of the same name) need the files together: check those at a
/// pushed commit with <c>GET /api/flows?repo=&amp;sha=</c>.
/// </summary>
public sealed class ConfigCheckService(IOptions<ReviewPolicySettings> policy, TimeProvider time)
{
    /// <summary>The most text one check reads; a larger body is refused before any parser sees it.</summary>
    public const int MaxTextChars = 256_000;

    public const string FlowsFolder = ".antiphon/flows/";

    /// <summary>The files a check reads, as the refusal names them.</summary>
    public static readonly IReadOnlyList<string> Files = [FlowsFolder + "*.yaml", ScreensConfig.FilePath, ReviewTriggerRepoFile.Path, RepoCommandsFile.FilePath];

    public ConfigCheckDto Check(ConfigCheckRequest request) => Check(request, policy.Value, time.GetUtcNow());

    public static ConfigCheckDto Check(ConfigCheckRequest request, ReviewPolicySettings instance, DateTimeOffset now)
    {
        var file = Normalize(request.File);
        var text = request.Text ?? throw new ValidationException("text", "Send the file's text (an empty string for an empty file).");
        if (text.Length > MaxTextChars)
            throw new ValidationException("text", $"The text is {text.Length} characters; a check reads at most {MaxTextChars}.");
        // The readers see what a checkout gives them on any system.
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);

        var problems = new List<string>();
        var warnings = new List<string>();
        var read = new List<string>();
        string kind;
        if (IsFlowFile(file))
        {
            kind = ConfigCheckKinds.Flow;
            CheckFlow(file, text, problems, read);
        }
        else if (file == ScreensConfig.FilePath)
        {
            kind = ConfigCheckKinds.Screens;
            CheckScreens(text, problems, read);
        }
        else if (file == ReviewTriggerRepoFile.Path)
        {
            kind = ConfigCheckKinds.ReviewPolicy;
            CheckPolicy(text, Blank(request.Repo), instance, now, problems, warnings, read);
        }
        else if (file == RepoCommandsFile.FilePath)
        {
            kind = ConfigCheckKinds.Commands;
            CheckCommands(text, problems, read);
        }
        else
        {
            throw new ValidationException("file",
                $"Antiphon checks {string.Join(", ", Files)}; '{request.File}' is none of them. Name the file by its path in the repo.");
        }

        return new ConfigCheckDto(file, kind, problems.Count == 0, Distinct(problems), Distinct(warnings), read);
    }

    private static void CheckFlow(string file, string text, List<string> problems, List<string> read)
    {
        if (text.Length > FlowCatalog.MaxFileChars)
        {
            problems.Add($"is {text.Length} characters; a flow file is at most {FlowCatalog.MaxFileChars}.");
            return;
        }

        var flow = FlowParser.Parse(file, text, problems);
        if (flow is null)
            return;
        var stages = flow.Stages.Select(s => s.Review is { } review ? $"{s.Id} ({review}{(s.Advisory ? ", advisory" : "")})" : s.Id);
        read.Add($"flow {flow.Name}{(flow.Default ? " (default)" : "")}: stages {string.Join(", ", stages)}.");
        // FlowParser has read the environments into its problems already; this list only says what it found.
        var environments = EnvironmentSpecs.Of(flow, []);
        if (environments.Count > 0)
            read.Add($"environments {string.Join(", ", environments.Select(e => e.Production ? $"{e.Key} (production)" : e.Key))}.");
    }

    private static void CheckScreens(string text, List<string> problems, List<string> read)
    {
        var config = ScreensConfig.Parse(text, problems);
        read.Add($"workdir {config.Workdir}; stories {config.Stories}; viewports {string.Join(", ", config.Viewports.Select(v => $"{v.Name} {v.Width}x{v.Height}"))}.");
        read.Add(config.Book is { } book ? $"book {book}." : "no scenario book.");
    }

    private static void CheckCommands(string text, List<string> problems, List<string> read)
    {
        var file = RepoCommandsFile.Parse(text);
        problems.AddRange(file.Problems);
        if (file.Commands.Count == 0)
        {
            if (file.Problems.Count == 0)
                read.Add("no commands: a Command schedule has nothing to run.");
            return;
        }

        foreach (var command in file.Commands.Values.OrderBy(c => c.Name, StringComparer.Ordinal))
        {
            read.Add($"command {command.Name}: {command.Display} ({command.Os}"
                + (command.Needs.Count > 0 ? $", needs {string.Join(", ", command.Needs)}" : "")
                + $", timeout {RepoCommandRun.FormatDuration((long)command.Timeout.TotalMilliseconds)}"
                + (command.Env.Count > 0 ? $", env {string.Join(", ", command.Env.Keys)}" : "") + ").");
        }
    }

    private static void CheckPolicy(string text, string? repo, ReviewPolicySettings instance, DateTimeOffset now, List<string> problems,
        List<string> warnings, List<string> read)
    {
        var triggers = ReviewTriggerRepoFile.Parse("check", text, now, null);
        if (triggers.Error is { } triggerError)
            problems.Add(triggerError);
        warnings.AddRange(triggers.Warnings);
        if (triggers.Triggers is not null)
            read.Add("triggers: read.");

        var file = ReviewTriggerRepoFile.ParsePolicy(text);
        if (file.Problem is { } problem)
            problems.Add(problem);
        warnings.AddRange(file.Warnings);
        if (file.Policy is null && file.Paths.Count == 0)
        {
            if (file.Problem is null && triggers.Triggers is null && triggers.Error is null)
                read.Add("no policy, policyPaths or triggers section: the file changes nothing.");
            return;
        }

        // The layers a review would add for this file, as ReviewPolicyResolver adds them.
        var key = repo ?? "check";
        var detail = $"repo {ReviewTriggerRepoFile.Path}";
        var layers = new List<ReviewPolicyLayerInput>();
        if (file.Policy is { } own)
            layers.Add(new(ReviewPolicyLayering.RepoLayer, key, own, Detail: detail));
        for (var i = 0; i < file.Paths.Count; i++)
            layers.Add(new(ReviewPolicyLayering.RepoLayer, $"{key}:policyPaths[{i}]", file.Paths[i].Policy,
                Detail: file.Paths[i].Detail($"repo policyPaths[{i}]")) { Label = file.Paths[i].Label });

        ReviewResolvedPolicy resolved;
        try
        {
            resolved = ReviewPolicyLayering.Resolve(instance, repo, layers);
        }
        catch (HttpException ex)
        {
            problems.Add(ex.Message);
            return;
        }

        var leftOut = layers.Select(l => l.Detail + " was left out: ").ToList();
        foreach (var warning in resolved.Warnings)
        {
            if (leftOut.Any(prefix => warning.StartsWith(prefix, StringComparison.Ordinal)))
                problems.Add(warning);
            else
                warnings.Add(warning);
        }

        if (file.Policy is { } applied)
            read.Add($"policy: {string.Join(", ", applied.Select(p => p.Key))}.");
        if (file.Paths.Count > 0)
            read.Add($"policyPaths: {string.Join("; ", file.Paths.Select((p, i) => p.Detail($"[{i}]")))}.");
        if (file.RiskTiers.Count > 0)
            read.Add($"riskTiers: {file.RiskTiers.Count}.");
    }

    /// <summary>The file's path in the repo: forward slashes, no leading <c>./</c> or <c>/</c>.</summary>
    private static string Normalize(string? file)
    {
        var path = (file ?? string.Empty).Trim().Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        path = path.TrimStart('/');
        if (path.Length == 0)
            throw new ValidationException("file", $"Name the file by its path in the repo ({string.Join(", ", Files)}).");
        return path;
    }

    private static bool IsFlowFile(string path) =>
        path.StartsWith(FlowsFolder, StringComparison.Ordinal) && !path[FlowsFolder.Length..].Contains('/')
        && (path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".yml", StringComparison.OrdinalIgnoreCase));

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> Distinct(List<string> values) => values.Distinct(StringComparer.Ordinal).ToList();
}
