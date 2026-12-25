using System.Globalization;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Flows;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Decisions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Screens;

/// <summary>
/// GitHub #238 (team home phase 4, docs/features/017-team-home/design.md D7): screens for UI changes. The sweep queues a run for each
/// open PR head whose repo has <c>.antiphon/screens.yaml</c> (read at the base), when the change touches its <c>workdir</c> and the
/// flow's UI stage (if it has one) applies. The worker runs one at a time: the repo's command builds Storybook at the base and the head,
/// screenshots the stories the change affects at each viewport, diffs them and measures overlapping or clipped controls; the run keeps
/// the files and a note on what changed. Region comments go to the building agent (a fix on the branch, whose push starts the next
/// run) or to the author. Advisory: the UI stage is never waiting or failed, and nothing waits on a run.
/// </summary>
public sealed class ScreensService(
    IScreensStore store,
    IFlowStore flowStore,
    IChangeStore changes,
    FlowService flows,
    ChangeService changeService,
    CodeHostRouter router,
    IScreensRunner runner,
    CompletionChain chains,
    IOptionsMonitor<TeamHomeSettings> settings,
    IOptions<ReviewSettings> reviewSettings,
    TimeProvider time,
    ILogger<ScreensService> logger)
{
    public const int SweepTake = 10;
    public const int MaxCommentChars = 4000;
    public const string ManifestFile = "manifest.json";
    private const int MaxNoteChars = 8000;
    private const int MaxLogChars = 8000;

    private ScreensSettings Options => settings.CurrentValue.Screens;

    private DateTime Now => time.GetUtcNow().UtcDateTime;

    /// <summary>Where runs keep their files: <c>TeamHome:Screens:ArtifactsRoot</c>, else <c>antiphon/screens</c> under the temp folder.</summary>
    public string ArtifactsRoot => Path.GetFullPath(string.IsNullOrWhiteSpace(Options.ArtifactsRoot)
        ? Path.Combine(Path.GetTempPath(), "antiphon", "screens")
        : Options.ArtifactsRoot);

    // ------------------------------------------------------------------ sweep

    /// <summary>Queues (or skips, with the reason) a run for each PR head that has none. Returns how many were queued.</summary>
    public async Task<int> SweepAsync(CancellationToken ct)
    {
        if (!Options.Enabled)
            return 0;
        await store.FailInterruptedAsync(Now - TimeSpan.FromMinutes(Math.Max(1, Options.TimeoutMinutes) + 10), Now, ct);
        var queued = 0;
        foreach (var candidate in await store.CandidatesAsync(SweepTake, ct))
        {
            var run = await PlanAsync(candidate, manual: null, ct);
            if (await store.AddRunAsync(run, ct) && run.Status == ScreensRun.Queued)
                queued++;
        }

        foreach (var (host, repo) in await store.ScreensReposAsync(Now - TimeSpan.FromDays(Math.Max(1, Options.BookLookbackDays)), ct))
        {
            if (await PlanBookAsync(host, repo, manual: null, ct) is { } book && await store.AddRunAsync(book, ct) && book.Status == ScreensRun.Queued)
                queued++;
        }

        await CleanupAsync(ct);
        return queued;
    }

    /// <summary>
    /// GitHub #240: the scenario book (PR 0) for the repo's default branch head: null when that head already has one (or the repo keeps no
    /// book and nobody asked); skipped when no file under the workdir changed since the last done book; else queued.
    /// </summary>
    private async Task<ScreensRun?> PlanBookAsync(ReviewHost host, string repo, string? manual, CancellationToken ct)
    {
        CodeHostBinding binding;
        string head;
        try
        {
            binding = router.Resolve(host, repo, null, null, null);
            if (!binding.Host.Capabilities.CanReadFiles)
                return manual is null ? null : throw new ConflictException("The code host cannot read repository files.", "scenarios_unreadable");
            var branches = await binding.Host.ReadTemplateEvidenceAsync(binding.Target, CodeHostTemplateEvidence.DefaultBranch, "", ct);
            if (branches is not { Count: > 0 })
                return manual is null ? null : throw new ConflictException($"{repo} has no default branch to read.", "scenarios_unreadable");
            head = (await binding.Host.GetBranchStateAsync(binding.Target, branches[0], branches[0], ct)).BaseTipSha;
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The scenario book of {Repo} could not read its default branch", repo);
            return manual is null ? null : throw new ConflictException($"The default branch of {repo} could not be read ({Cap(ex.Message, 300)}).", "scenarios_unreadable");
        }

        if (string.IsNullOrWhiteSpace(head))
            return null;
        if (await store.RunForHeadAsync(repo, 0, head, ct) is { } existing)
        {
            if (manual is null || existing.Status is ScreensRun.Queued or ScreensRun.Running or ScreensRun.Done)
                return manual is null ? null : throw new ConflictException($"The scenario book for {Short(head)} is already {existing.Status}.", "scenarios_exists");
            await store.DeleteRunAsync(existing.Id, ct);
        }

        var config = await ConfigAsync(binding, head, ct);
        if (config?.Config.Book is null)
            return manual is null ? null : throw new ConflictException($"{ScreensConfig.FilePath} at {Short(head)} has no book key.", "scenarios_off");
        var run = new ScreensRun
        {
            Id = Guid.NewGuid(), Host = host, Repo = repo, PrNumber = 0, HeadSha = head, BaseSha = "", HeadRef = "", Status = ScreensRun.Queued,
            CreatedAt = Now, Reason = manual is null ? null : $"Started by {manual}",
        };
        if (manual is null && await store.LatestDoneAsync(repo, 0, ct) is { } last && last.HeadSha != head)
        {
            try
            {
                var files = (await binding.Host.CompareAsync(binding.Target, last.HeadSha, head, ct)).Files;
                if (!files.Any(f => config.Value.Config.Touches(f.Path) || (f.PreviousPath is { } old && config.Value.Config.Touches(old))))
                {
                    run.Status = ScreensRun.Skipped;
                    run.Reason = $"no change under {(config.Value.Config.Workdir is "" ? "the repo" : config.Value.Config.Workdir + "/")} since the book at {Short(last.HeadSha)}";
                    run.FinishedAt = Now;
                }
            }
            catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
            {
                logger.LogDebug(ex, "The scenario book of {Repo} could not compare {From}..{To}; making a new one", repo, last.HeadSha, head);
            }
        }

        return run;
    }

    /// <summary>GitHub #240: makes the repo's scenario book now, at its default branch head (a failed or skipped one for that head again).</summary>
    public async Task<ScreensRunDto> StartBookAsync(ReviewHost host, string repo, string by, CancellationToken ct)
    {
        if (!Options.Enabled)
            throw new ConflictException("Screens are turned off (TeamHome:Screens:Enabled).", "screens_disabled");
        var run = await PlanBookAsync(host, repo.Trim(), by, ct)
            ?? throw new ConflictException($"{repo} has no scenario book to make.", "scenarios_off");
        if (!await store.AddRunAsync(run, ct))
            throw new ConflictException("A scenario book for this head was just queued.", "scenarios_exists");
        return ToDto(run);
    }

    /// <summary>
    /// Decides a candidate: queued, or skipped with why (no screens.yaml, nothing under its folder, the UI stage skipped, an author without
    /// write access). <paramref name="manual"/> is who asked for the run by hand; a manual run skips the author check.
    /// </summary>
    private async Task<ScreensRun> PlanAsync(ScreensCandidate candidate, string? manual, CancellationToken ct)
    {
        var run = new ScreensRun
        {
            Id = Guid.NewGuid(), Host = candidate.Host, Repo = candidate.Repo, PrNumber = candidate.PrNumber, HeadSha = candidate.HeadSha,
            BaseSha = candidate.BaseSha, HeadRef = candidate.HeadRef, Status = ScreensRun.Queued, CreatedAt = Now,
            Reason = manual is null ? null : $"Started by {manual}",
        };
        ScreensRun Skip(string reason)
        {
            run.Status = ScreensRun.Skipped;
            run.Reason = reason;
            run.FinishedAt = Now;
            return run;
        }

        try
        {
            var binding = router.Resolve(candidate.Host, candidate.Repo, candidate.PrNumber, null, null);
            if (!binding.Host.Capabilities.CanReadFiles)
                return Skip("the code host cannot read repository files");
            var pr = await binding.Host.GetPullRequestAsync(binding.Target, ct);
            run.BaseSha = pr.BaseSha;
            run.HeadSha = pr.HeadSha;
            run.HeadRef = pr.HeadRef;
            if (pr.State != CodeHostPullRequestState.Open)
                return Skip("the pull request is not open");
            var config = await ConfigAsync(binding, pr.BaseSha, ct);
            if (config is null)
                return Skip($"no {ScreensConfig.FilePath} at the base");
            var files = await binding.Host.ListChangedFilesAsync(binding.Target, new CodeHostRange(pr.BaseSha, pr.HeadSha), ct);
            if (!files.Any(f => config.Value.Config.Touches(f.Path) || (f.PreviousPath is { } old && config.Value.Config.Touches(old))))
                return Skip($"no change under {(config.Value.Config.Workdir is "" ? "the repo" : config.Value.Config.Workdir + "/")}");
            if (await UiStageSkippedAsync(candidate.Repo, candidate.PrNumber, ct) is { } skipped)
                return Skip(skipped);
            if (manual is null && !ReviewPoller.TrustedAssociations.Contains(pr.AuthorAssociation ?? "")
                && (await changes.FindLinkAsync(candidate.Repo, candidate.PrNumber, ct))?.AgentTaskId is null)
                return Skip("the author has no write access; anyone signed in can start a run from the Screens tab");
            return run;
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
        {
            logger.LogDebug(ex, "Screens could not read {Repo}#{Pr}", candidate.Repo, candidate.PrNumber);
            return Skip($"the pull request could not be read ({Cap(ex.Message, 300)})");
        }
    }

    /// <summary>
    /// GitHub #241: the repo's screens.yaml at its default branch head, for a configuration guide's prompt: the head, the config (null
    /// when there is no file) and its problems; null when the default branch cannot be read.
    /// </summary>
    public async Task<(string Head, ScreensConfig? Config, List<string> Problems)?> ConfigAtHeadAsync(ReviewHost host, string repo, CancellationToken ct)
    {
        try
        {
            var binding = router.Resolve(host, repo, null, null, null);
            if (!binding.Host.Capabilities.CanReadFiles)
                return null;
            var branches = await binding.Host.ReadTemplateEvidenceAsync(binding.Target, CodeHostTemplateEvidence.DefaultBranch, "", ct);
            if (branches is not { Count: > 0 })
                return null;
            var head = (await binding.Host.GetBranchStateAsync(binding.Target, branches[0], branches[0], ct)).BaseTipSha;
            if (string.IsNullOrWhiteSpace(head))
                return null;
            return await ConfigAsync(binding, head, ct) is { } found ? (head, found.Config, found.Problems) : (head, null, []);
        }
        catch (Exception ex) when (ex is CodeHostException or HttpException or InvalidOperationException)
        {
            logger.LogDebug(ex, "The screens.yaml of {Repo} could not be read for a guide", repo);
            return null;
        }
    }

    private async Task<(ScreensConfig Config, List<string> Problems)?> ConfigAsync(CodeHostBinding binding, string sha, CancellationToken ct)
    {
        var text = await binding.Host.ReadFileAsync(binding.Target, sha, ScreensConfig.FilePath, ct);
        if (text is null)
            return null;
        var problems = new List<string>();
        var config = ScreensConfig.Parse(text, problems);
        return (config, problems);
    }

    /// <summary>Why the flow's UI stage rules the change out, or null when it has no UI stage or the stage applies.</summary>
    private async Task<string?> UiStageSkippedAsync(string repo, int prNumber, CancellationToken ct)
    {
        if (await flowStore.ForPrAsync(repo, prNumber, ct) is not { } row || FlowService.Strip(row) is not { } strip)
            return null;
        var ui = strip.Stages.Where(s => s.Review == FlowReviewKinds.Ui).ToList();
        return ui.Count > 0 && ui.All(s => s.State == FlowStageStates.Skipped)
            ? $"the {ui[0].Label} stage of flow '{strip.Flow}' does not apply to this change"
            : null;
    }

    /// <summary>
    /// Queues a run for the PR's current head by hand (an author without write access, or a retry). A failed or skipped run for the
    /// same head is started again.
    /// </summary>
    public async Task<ScreensRunDto> StartAsync(ReviewHost host, string repo, int prNumber, string by, CancellationToken ct)
    {
        if (!Options.Enabled)
            throw new ConflictException("Screens are turned off (TeamHome:Screens:Enabled).", "screens_disabled");
        var binding = router.Resolve(host, repo, prNumber, null, null);
        var pr = await binding.Host.GetPullRequestAsync(binding.Target, ct);
        var existing = await store.RunForHeadAsync(repo, prNumber, pr.HeadSha, ct);
        if (existing is { Status: ScreensRun.Queued or ScreensRun.Running or ScreensRun.Done })
            return ToDto(existing);
        var planned = await PlanAsync(new ScreensCandidate(Guid.Empty, host, repo, prNumber, pr.HeadSha, pr.BaseSha, pr.HeadRef), by, ct);
        if (planned.Status == ScreensRun.Skipped)
            throw new ConflictException($"Nothing to capture: {planned.Reason}.", "screens_nothing_to_capture");
        if (existing is not null)
        {
            existing.Status = ScreensRun.Queued;
            existing.Reason = planned.Reason;
            existing.Note = null;
            existing.NoteBy = null;
            existing.Log = null;
            existing.StartedAt = null;
            existing.FinishedAt = null;
            existing.CreatedAt = Now;
            await store.SaveRunAsync(existing, ct);
            return ToDto(existing);
        }

        if (!await store.AddRunAsync(planned, ct))
            throw new ConflictException("A run for this head was just queued.", "screens_already_queued");
        logger.LogInformation("{By} started a screens run for {Repo}#{Pr} at {Head}", by, repo, prNumber, planned.HeadSha);
        return ToDto(planned);
    }

    // ------------------------------------------------------------------ worker

    /// <summary>Runs the oldest queued run, if any, to the end. Returns it (done or failed), or null when none was queued.</summary>
    public async Task<ScreensRun?> WorkAsync(CancellationToken ct)
    {
        if (!Options.Enabled || await store.ClaimNextAsync(Now, ct) is not { } run)
            return null;
        try
        {
            await ExecuteAsync(run, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Screens run {RunId} for {Repo}#{Pr} failed", run.Id, run.Repo, run.PrNumber);
            Fail(run, $"The run failed: {Cap(ex.Message, 500)}", null);
        }

        await store.SaveRunAsync(run, ct);
        if (run.PrNumber > 0)
            await RestripAsync(run, ct);
        return run;
    }

    private async Task ExecuteAsync(ScreensRun run, CancellationToken ct)
    {
        var book = run.PrNumber == 0;
        var binding = router.Resolve(run.Host, run.Repo, book ? null : run.PrNumber, null, null);
        if (await ConfigAsync(binding, book ? run.HeadSha : run.BaseSha, ct) is not { } loaded || (book && loaded.Config.Book is null))
        {
            Fail(run, book ? $"{ScreensConfig.FilePath} at the head has no book key." : $"{ScreensConfig.FilePath} is no longer at the base.", null);
            return;
        }

        var repositoryPath = await changes.LocalRepositoryPathAsync(run.Repo, ct);
        if (string.IsNullOrWhiteSpace(repositoryPath) || !Directory.Exists(repositoryPath))
        {
            Fail(run, $"No project has a local checkout of {run.Repo} to build in (set the project's local repository path).", null);
            return;
        }

        IReadOnlyList<CodeHostChangedFile> files = book ? [] : await binding.Host.ListChangedFilesAsync(binding.Target, new CodeHostRange(run.BaseSha, run.HeadSha), ct);
        var output = RunFolder(run);
        if (Directory.Exists(output))
            Directory.Delete(output, recursive: true);
        Directory.CreateDirectory(output);
        run.ArtifactsPath = output;
        var timeout = TimeSpan.FromMinutes(Math.Max(1, Options.TimeoutMinutes));
        if (loaded.Config.Timeout is { } own && own < timeout)
            timeout = own;
        var job = new ScreensJob(run.Id, run.Repo, run.PrNumber, run.BaseSha, run.HeadSha, run.HeadRef, repositoryPath,
            files.SelectMany(f => f.PreviousPath is { } old && old != f.Path ? new[] { f.Path, old } : [f.Path]).Distinct().ToList(),
            loaded.Config, output, timeout) { Mode = book ? ScreensModes.Book : ScreensModes.Pr };
        logger.LogInformation("Screens run {RunId}: {Repo}#{Pr} {Base}..{Head} in {Path}", run.Id, run.Repo, run.PrNumber, Short(run.BaseSha),
            Short(run.HeadSha), repositoryPath);
        var result = await runner.RunAsync(job, ct);
        if (!result.Ok)
        {
            Fail(run, result.Error!, result.LogTail);
            return;
        }

        var manifestPath = Path.Combine(output, ManifestFile);
        if (!File.Exists(manifestPath))
        {
            Fail(run, $"The command finished but wrote no {ManifestFile}.", result.LogTail);
            return;
        }

        ScreensManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<ScreensManifest>(await File.ReadAllTextAsync(manifestPath, ct), ProcessScreensRunner.Json);
        }
        catch (JsonException ex)
        {
            Fail(run, $"{ManifestFile} is not valid: {Cap(ex.Message, 300)}", result.LogTail);
            return;
        }

        if (manifest is null)
        {
            Fail(run, $"{ManifestFile} is empty.", result.LogTail);
            return;
        }

        var shots = Ingest(run, manifest, output);
        await ScoreAsync(run, manifest, shots, output, ct);
        await store.ReplaceShotsAsync(run.Id, shots, ct);
        run.Stories = manifest.Stories.Count;
        run.Changed = shots.Where(s => s.IsChanged).Select(s => s.StoryId).Distinct().Count();
        run.Flagged = shots.Sum(s => Findings(s).Count(f => f.Introduced));
        run.StorybookPath = SafeRelative(output, manifest.Storybook, directory: true);
        if (book)
        {
            (run.Note, run.NoteBy) = (BookNote(shots), ScenarioScores.ByRules);
            run.Status = ScreensRun.Done;
            run.Reason = $"{shots.Where(s => s.ScenarioJson is not null).Select(s => s.StoryId).Distinct().Count()} scenario steps at {Short(run.HeadSha)}";
            run.Log = Cap(result.LogTail, MaxLogChars);
            run.FinishedAt = Now;
            return;
        }

        var rules = RulesNote(manifest, shots, loaded.Problems);
        (run.Note, run.NoteBy) = await NoteAsync(run, rules, shots, job.ChangedFiles, ct);
        run.Status = ScreensRun.Done;
        run.Reason = run.Stories == 0 ? "No story is affected by this change." : FlowScreens(run).Describe();
        run.Log = Cap(result.LogTail, MaxLogChars);
        run.FinishedAt = Now;
    }

    private void Fail(ScreensRun run, string reason, string? log)
    {
        run.Status = ScreensRun.Failed;
        run.Reason = Cap(reason, 1000);
        run.Log = Cap(log, MaxLogChars);
        run.FinishedAt = Now;
    }

    private string RunFolder(ScreensRun run) =>
        Path.Combine(ArtifactsRoot, Sanitize(run.Repo), run.PrNumber.ToString(CultureInfo.InvariantCulture), run.Id.ToString("N"));

    private static string Sanitize(string repo) => string.Concat(repo.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_'));

    /// <summary>The manifest's shots as rows, keeping only files inside the run folder.</summary>
    internal static List<ScreenShot> Ingest(ScreensRun run, ScreensManifest manifest, string output)
    {
        var stories = manifest.Stories.GroupBy(s => s.Id).ToDictionary(g => g.Key, g => g.First());
        var shots = new List<ScreenShot>();
        foreach (var shot in manifest.Shots)
        {
            if (!stories.TryGetValue(shot.StoryId, out var story))
                continue;
            var findings = (shot.Findings ?? []).Select(f => new ScreenFindingDto(f.Kind, Cap(f.Element, 200)!, Cap(f.Other, 200), f.Introduced,
                f.Rect is { } r ? new ScreenRectDto(r.X, r.Y, r.Width, r.Height) : null)).Take(50).ToList();
            shots.Add(new ScreenShot
            {
                Id = Guid.NewGuid(), RunId = run.Id, StoryId = Cap(story.Id, 300)!, Title = Cap(story.Title, 300)!, Name = Cap(story.Name, 300)!,
                File = Cap(story.File, 500), Why = Cap(story.Why, 500), Viewport = Cap(shot.Viewport, 40)!, Width = shot.Width, Height = shot.Height,
                Before = SafeRelative(output, shot.Before), After = SafeRelative(output, shot.After), Diff = SafeRelative(output, shot.Diff),
                DiffRatio = double.IsFinite(shot.DiffRatio) ? Math.Clamp(shot.DiffRatio, 0, 1) : 0,
                IsChanged = run.PrNumber > 0 && (shot.Changed || shot.Before is null || shot.After is null),
                FindingsJson = findings.Count == 0 ? null : JsonSerializer.Serialize(findings, FlowService.Json),
                ScenarioJson = story.Scenario is { Job.Length: > 0 } scenario
                    ? Cap(JsonSerializer.Serialize(new ScenarioStepDto(Cap(scenario.Job, 20)!, Cap(scenario.JobTitle, 200), scenario.Step,
                        Cap(scenario.StepTitle, 200), Cap(scenario.Person, 100), Cap(scenario.Goal, 500)), FlowService.Json), 2000)
                    : null,
            });
        }

        return shots;
    }

    /// <summary>A path the manifest names, relative to the run folder, when it stays inside it and exists; else null.</summary>
    internal static string? SafeRelative(string root, string? relative, bool directory = false)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(':'))
            return null;
        // A manifest written on Windows may use backslashes; POSIX would read them as part of one file name.
        relative = relative.Replace('\\', '/');
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(rootFull, relative));
        if (!full.StartsWith(rootFull, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return null;
        if (directory ? !Directory.Exists(full) : !File.Exists(full))
            return null;
        return Path.GetRelativePath(rootFull, full).Replace('\\', '/');
    }

    internal static IReadOnlyList<ScreenFindingDto> Findings(ScreenShot shot)
    {
        if (string.IsNullOrWhiteSpace(shot.FindingsJson))
            return [];
        try
        {
            return JsonSerializer.Deserialize<List<ScreenFindingDto>>(shot.FindingsJson, FlowService.Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The rule's note: what changed per story and viewport, and every control the head made overlap or clip.</summary>
    internal static string RulesNote(ScreensManifest manifest, IReadOnlyList<ScreenShot> shots, IReadOnlyList<string> problems)
    {
        var text = new StringBuilder();
        var stories = shots.GroupBy(s => s.StoryId).ToList();
        var changed = stories.Where(g => g.Any(s => s.IsChanged)).ToList();
        text.AppendLine(stories.Count == 0
            ? "No story is affected by this change."
            : $"{changed.Count} of {stories.Count} affected {(stories.Count == 1 ? "story" : "stories")} changed on screen.");
        foreach (var story in changed.Take(30))
        {
            var first = story.First();
            var where = string.Join(", ", story.Where(s => s.IsChanged).Select(s =>
                s.Before is null ? $"{s.Viewport} new" : s.After is null ? $"{s.Viewport} removed" : $"{s.Viewport} {s.DiffRatio * 100:0.#}% of pixels"));
            text.AppendLine($"- {first.Title} / {first.Name}: {where}{(first.Why is { } why ? $" ({why})" : "")}");
        }

        var flagged = shots.SelectMany(s => Findings(s).Where(f => f.Introduced).Select(f => (Shot: s, Finding: f))).ToList();
        if (flagged.Count == 0)
            text.AppendLine("No overlapping or clipped control was introduced.");
        else
        {
            text.AppendLine($"Introduced by this change ({flagged.Count}):");
            foreach (var (shot, finding) in flagged.Take(30))
                text.AppendLine($"- {shot.Title} / {shot.Name} at {shot.Viewport}: {Describe(finding)}");
        }

        if (manifest.Truncated)
            text.AppendLine("More stories were affected than screens.yaml max-stories allows; the rest were not captured.");
        foreach (var note in (manifest.Notes ?? []).Concat(problems).Take(10))
            text.AppendLine($"Note: {note}");
        return text.ToString().Replace("\r\n", "\n").TrimEnd();
    }

    internal static string Describe(ScreenFindingDto finding) => finding.Kind switch
    {
        "overlap" => $"{finding.Element} overlaps {finding.Other ?? "another control"}",
        "clipped" => $"{finding.Element} is clipped{(finding.Other is { } by ? $" by {by}" : "")}",
        "render-error" => $"the story failed to render{(finding.Other is { } message ? $": {message}" : "")}",
        "squeezed" => $"{finding.Element} is squeezed to one word per line",
        "covered" => $"{finding.Element} is covered by {finding.Other ?? "another element"}",
        "overflow" => $"the page is wider than the screen{(finding.Other is { } wide ? $" ({wide})" : "")}",
        ScenarioScores.ScoreDrop => $"the scenario step scores lower ({finding.Other})",
        _ => $"{finding.Element}: {finding.Kind}",
    };

    /// <summary>
    /// The visual check's note. With a configured chain the agent writes it from the measurements (what changed, the flagged controls);
    /// every introduced finding is listed after its text whatever it says, so none is lost. Without one, the rule's note.
    /// </summary>
    private async Task<(string Note, string By)> NoteAsync(ScreensRun run, string rules, IReadOnlyList<ScreenShot> shots, IReadOnlyList<string> changedFiles,
        CancellationToken ct)
    {
        var chain = Options.NoteChain;
        if (shots.Count == 0 || string.IsNullOrWhiteSpace(chain) || !chains.IsConfigured(chain))
            return (Cap(rules, MaxNoteChars)!, "rules");
        var request = new CompletionRequest(
            "You check a pull request's UI change. Below are the measurements of its Storybook screenshots at the base and the head: per story "
            + "and viewport the share of pixels that changed, and the controls the layout check found overlapping or clipped (introduced = not at "
            + "the base). In at most six short sentences, say what changed on screen (infer it from the story names and changed files; do not "
            + "invent details you cannot infer) and call out every introduced overlap or clipped control by name. Plain text, no headings.",
            [
                new CompletionInput("measurements", Cap(rules, 6000)!, "The measurements"),
                new CompletionInput("files", string.Join("\n", changedFiles.Take(150)), "Changed files"),
            ], "text")
        { CorrelationId = $"screens-note:{run.Id:N}", TimeoutSeconds = 120 };
        try
        {
            var said = (await chains.CompleteAsync(chain, request, ct)).Text.Trim();
            if (said.Length == 0)
                return (Cap(rules, MaxNoteChars)!, "rules");
            var flagged = shots.SelectMany(s => Findings(s).Where(f => f.Introduced).Select(f => $"- {s.Title} / {s.Name} at {s.Viewport}: {Describe(f)}")).ToList();
            var note = flagged.Count == 0 ? said : $"{said}\n\nFlagged by the layout check:\n{string.Join("\n", flagged.Take(30))}";
            return (Cap(note, MaxNoteChars)!, "agent");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "The screens note chain {Chain} failed for {Repo}#{Pr}; using the rule's note", chain, run.Repo, run.PrNumber);
            return (Cap(rules, MaxNoteChars)!, "rules");
        }
    }

    private async Task RestripAsync(ScreensRun run, CancellationToken ct)
    {
        try
        {
            if (await flowStore.ForPrAsync(run.Repo, run.PrNumber, ct) is { } row)
                await flows.StripAsync(row, true, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogDebug(ex, "The strip of {Repo}#{Pr} was not refreshed after its screens run", run.Repo, run.PrNumber);
        }
    }

    private async Task CleanupAsync(CancellationToken ct)
    {
        foreach (var old in await store.ExpiredAsync(Now - TimeSpan.FromDays(Math.Max(1, Options.KeepDays)), 20, ct))
        {
            if (old.ArtifactsPath is { Length: > 0 } path && Directory.Exists(path) && IsUnderRoot(path))
            {
                try
                {
                    Directory.Delete(path, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    logger.LogDebug(ex, "Screens files at {Path} could not be deleted yet", path);
                    continue;
                }
            }

            await store.DeleteRunAsync(old.Id, ct);
        }
    }

    private bool IsUnderRoot(string path) =>
        Path.GetFullPath(path).StartsWith(ArtifactsRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    // ------------------------------------------------------------------ reads

    public async Task<ScreensViewDto> ViewAsync(string repo, int prNumber, CancellationToken ct)
    {
        repo = repo.Trim();
        var run = await store.LatestAsync(repo, prNumber, ct);
        var shots = run is null ? [] : await store.ShotsAsync(run.Id, ct);
        var comments = await store.CommentsAsync(repo, prNumber, ct);
        var review = await flowStore.RunStateAsync(repo, prNumber, ct);
        var (canSend, why) = review is null
            ? (false, "No review run for this pull request yet: sending to the agent needs one.")
            : review.Status is ReviewRunStatus.Merged or ReviewRunStatus.Closed
                ? (false, "The pull request is closed.")
                : (true, (string?)null);
        return new ScreensViewDto(repo, prNumber, run is null ? null : ToDto(run), shots.Select(s => ToDto(run!, s)).ToList(),
            comments.Select(ToDto).ToList(), canSend, why);
    }

    /// <summary>A run's file (a screenshot or the head Storybook build), when the path stays inside the run folder.</summary>
    public async Task<(string Path, string ContentType)?> FileAsync(Guid runId, string path, CancellationToken ct)
    {
        if (await store.GetRunAsync(runId, ct) is not { ArtifactsPath: { Length: > 0 } root } || !IsUnderRoot(root))
            return null;
        if (SafeRelative(root, Uri.UnescapeDataString(path)) is not { } relative)
            return null;
        var full = Path.Combine(root, relative);
        return (full, ContentType(full));
    }

    internal static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".gif" => "image/gif",
        ".ico" => "image/x-icon",
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".json" or ".map" => "application/json; charset=utf-8",
        ".woff2" => "font/woff2",
        ".woff" => "font/woff",
        ".ttf" => "font/ttf",
        ".txt" or ".log" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };

    public static string FileUrl(Guid runId, string relative) =>
        $"/api/screens/runs/{runId:D}/files/{string.Join('/', relative.Split('/').Select(Uri.EscapeDataString))}";

    private static FlowScreensFact FlowScreens(ScreensRun run) => new(run.Status, run.Stories, run.Changed, run.Flagged, run.Reason);

    internal static ScreensRunDto ToDto(ScreensRun run) => new(run.Id, run.Repo, run.PrNumber, run.HeadSha, run.BaseSha, run.Status, run.Reason,
        run.Note, run.NoteBy, run.Stories, run.Changed, run.Flagged,
        run.StorybookPath is { } sb ? FileUrl(run.Id, sb + "/index.html") : null, run.CreatedAt, run.StartedAt, run.FinishedAt, run.Log);

    private static ScreenShotDto ToDto(ScreensRun run, ScreenShot shot) => new(shot.Id, shot.StoryId, shot.Title, shot.Name, shot.File, shot.Why,
        shot.Viewport, shot.Width, shot.Height,
        shot.Before is { } before ? FileUrl(run.Id, before) : null,
        shot.After is { } after ? FileUrl(run.Id, after) : null,
        shot.Diff is { } diff ? FileUrl(run.Id, diff) : null,
        shot.DiffRatio, shot.IsChanged, Findings(shot),
        StoryUrl(run, shot), Score(shot));

    private static string? StoryUrl(ScreensRun run, ScreenShot shot) =>
        run.StorybookPath is { } sb && shot.After is not null ? FileUrl(run.Id, sb + "/index.html") + "?path=/story/" + Uri.EscapeDataString(shot.StoryId) : null;

    private static ScreenScoreDto? Score(ScreenShot shot) => shot.Simple is null && shot.Obvious is null && shot.BaseSimple is null && shot.BaseObvious is null
        ? null
        : new ScreenScoreDto(shot.Simple, shot.Obvious, shot.ScoreWhy, shot.ScoredBy, shot.BaseSimple, shot.BaseObvious);

    // ------------------------------------------------------------------ scenario book (GitHub #240)

    /// <summary>At most this many screenshots are scored by the chain in one run; the rest get the rule's scores.</summary>
    public const int MaxScoredByChain = 120;

    private const int MaxImageBytes = 5 * 1024 * 1024;

    /// <summary>
    /// Scores the scenario steps: every scenario shot of a book, and on a pull request each changed one at the head and the base, adding
    /// a <c>score-drop</c> finding when either score fell.
    /// </summary>
    private async Task ScoreAsync(ScreensRun run, ScreensManifest manifest, List<ScreenShot> shots, string output, CancellationToken ct)
    {
        var outlines = manifest.Shots.GroupBy(s => (s.StoryId, s.Viewport)).ToDictionary(g => g.Key, g => g.First());
        var calls = 0;
        foreach (var shot in shots)
        {
            if (shot.ScenarioJson is null || shot.After is null)
                continue;
            if (run.PrNumber > 0 && (!shot.IsChanged || shot.Before is null))
                continue;
            var step = JsonSerializer.Deserialize<ScenarioStepDto>(shot.ScenarioJson, FlowService.Json)!;
            outlines.TryGetValue((shot.StoryId, shot.Viewport), out var measured);
            var findings = Findings(shot);
            (shot.Simple, shot.Obvious, shot.ScoreWhy, shot.ScoredBy) = await ScoreOneAsync(run, step, shot.After, measured?.Outline, findings, output,
                calls++ < MaxScoredByChain, ct);
            if (run.PrNumber == 0)
                continue;
            var baseFindings = findings.Where(f => !f.Introduced).ToList();
            (shot.BaseSimple, shot.BaseObvious, _, _) = await ScoreOneAsync(run, step, shot.Before!, measured?.BaseOutline, baseFindings, output,
                calls++ < MaxScoredByChain, ct);
            if (ScenarioScores.Drop(shot.BaseSimple, shot.BaseObvious, shot.Simple, shot.Obvious) is { } drop)
                shot.FindingsJson = JsonSerializer.Serialize(findings.Append(drop).ToList(), FlowService.Json);
        }
    }

    private async Task<(int?, int?, string?, string?)> ScoreOneAsync(ScreensRun run, ScenarioStepDto step, string relative, string? outline,
        IReadOnlyList<ScreenFindingDto> findings, string output, bool useChain, CancellationToken ct)
    {
        var chain = Options.ScoreChain;
        if (useChain && !string.IsNullOrWhiteSpace(chain) && chains.IsConfigured(chain))
        {
            try
            {
                var file = Path.Combine(output, relative);
                var png = File.Exists(file) && new FileInfo(file).Length <= MaxImageBytes ? await File.ReadAllBytesAsync(file, ct) : null;
                var answer = await chains.CompleteAsync(chain, ScenarioScores.Request(step, outline, findings, png, $"scenario-score:{run.Id:N}"), ct);
                if (ScenarioScores.Parse(answer.Text) is { } scored)
                    return (scored.Simple, scored.Obvious, scored.Why, ScenarioScores.ByAgent);
                logger.LogDebug("The score chain {Chain} answered without both scores for {Story}; using the rule's", chain, relative);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The score chain {Chain} failed for {Repo} {Story}; using the rule's scores", chain, run.Repo, relative);
            }
        }

        var rules = ScenarioScores.Rules(outline, findings);
        return (rules.Simple, rules.Obvious, rules.Why, ScenarioScores.ByRules);
    }

    /// <summary>A book's note: how many steps, their average scores and how many layout problems.</summary>
    internal static string BookNote(IReadOnlyList<ScreenShot> shots)
    {
        var scored = shots.Where(s => s.Simple is not null).ToList();
        if (scored.Count == 0)
            return "No scenario step was found (stories need parameters.scenario).";
        var problems = scored.Sum(s => Findings(s).Count);
        return string.Create(CultureInfo.InvariantCulture,
            $"{scored.Select(s => s.StoryId).Distinct().Count()} steps, {scored.Count} screenshots: simple {scored.Average(s => s.Simple!.Value):0.0}, "
            + $"obvious {scored.Average(s => s.Obvious ?? 0):0.0} on average; {problems} layout problem{(problems == 1 ? "" : "s")}.");
    }

    /// <summary>
    /// The gallery: the repo's newest done book with every job's steps (in job and step order), each screenshot's scores and people's
    /// overrides; the newer book being made, if any. Without a repo, the first repo that has a book.
    /// </summary>
    public async Task<ScenarioBookDto> BookAsync(string? repo, CancellationToken ct)
    {
        var repos = (await store.ScreensReposAsync(Now - TimeSpan.FromDays(Math.Max(1, Options.BookLookbackDays)), ct)).Select(r => r.Repo).ToList();
        var books = new List<string>();
        foreach (var name in repos)
        {
            if (await store.LatestAsync(name, 0, ct) is not null)
                books.Add(name);
        }

        repo = string.IsNullOrWhiteSpace(repo) ? books.FirstOrDefault() : repo.Trim();
        if (repo is null)
            return new ScenarioBookDto(null, books, null, [], null);
        var done = await store.LatestDoneAsync(repo, 0, ct);
        var latest = await store.LatestAsync(repo, 0, ct);
        var pending = latest is { Status: ScreensRun.Queued or ScreensRun.Running or ScreensRun.Failed } && latest.Id != done?.Id ? latest : null;
        if (done is null)
            return new ScenarioBookDto(repo, books, null, [], pending is null ? null : ToDto(pending));
        var overrides = (await store.OverridesAsync(done.Host, repo, ct)).ToDictionary(o => (o.StoryId, o.Viewport));
        var steps = new List<(ScenarioStepDto Step, ScenarioStepViewDto View)>();
        foreach (var story in (await store.ShotsAsync(done.Id, ct)).Where(s => s.ScenarioJson is not null).GroupBy(s => s.StoryId))
        {
            var step = JsonSerializer.Deserialize<ScenarioStepDto>(story.First().ScenarioJson!, FlowService.Json)!;
            var shots = story.OrderBy(s => s.Width >= 800 ? 0 : 1).ThenBy(s => s.Viewport).Select(s => new ScenarioShotDto(s.Id, s.Viewport, s.Width,
                s.Height, s.After is { } after ? FileUrl(done.Id, after) : null, Score(s) ?? new ScreenScoreDto(null, null, null, null, null, null),
                overrides.TryGetValue((s.StoryId, s.Viewport), out var o) ? new ScenarioOverrideDto(o.Simple, o.Obvious, o.Note, o.By, o.UpdatedAt) : null,
                Findings(s), StoryUrl(done, s))).ToList();
            steps.Add((step, new ScenarioStepViewDto(story.Key, story.First().Title, story.First().Name, step, shots)));
        }

        var jobs = steps.GroupBy(s => s.Step.Job, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => JobOrder(g.Key)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ScenarioJobDto(g.Key, g.Select(s => s.Step.JobTitle).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? g.Key,
                g.OrderBy(s => s.Step.Step).ThenBy(s => s.View.Name, StringComparer.Ordinal).Select(s => s.View).ToList()))
            .ToList();
        return new ScenarioBookDto(repo, books, ToDto(done), jobs, pending is null ? null : ToDto(pending));
    }

    private static int JobOrder(string job) =>
        job.Length > 1 && (job[0] is 'J' or 'j') && int.TryParse(job[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : int.MaxValue;

    /// <summary>Records a person's scores for a step at one viewport (1 to 5; null clears that score); kept across regenerated books.</summary>
    public async Task<ScenarioOverrideDto> SaveOverrideAsync(ScenarioOverrideRequest request, string by, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Repo) || string.IsNullOrWhiteSpace(request.StoryId) || string.IsNullOrWhiteSpace(request.Viewport))
            throw new ValidationException("storyId", "repo, storyId and viewport are required.");
        if (request.Simple is { } s && s is < 1 or > 5 || request.Obvious is { } o && o is < 1 or > 5)
            throw new ValidationException("simple", "scores are 1 to 5.");
        if (request.Note is { Length: > 1000 })
            throw new ValidationException("note", "note is at most 1000 characters.");
        var entry = new ScenarioScoreOverride
        {
            Id = Guid.NewGuid(), Host = request.Host ?? ReviewHost.GitHub, Repo = request.Repo.Trim(), StoryId = request.StoryId.Trim(),
            Viewport = request.Viewport.Trim(), Simple = request.Simple, Obvious = request.Obvious,
            Note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(), By = by, CreatedAt = Now, UpdatedAt = Now,
        };
        await store.SaveOverrideAsync(entry, ct);
        return new ScenarioOverrideDto(entry.Simple, entry.Obvious, entry.Note, entry.By, entry.UpdatedAt);
    }

    private static ScreenCommentDto ToDto(ScreenComment c) => new(c.Id, c.RunId, c.StoryId, c.Viewport, c.Side,
        new ScreenRectDto(c.X, c.Y, c.Width, c.Height), c.Body, c.Author, c.State, c.SentTo, c.FixId, c.CreatedAt);

    // ------------------------------------------------------------------ region comments

    public async Task<ScreenCommentDto> AddCommentAsync(AddScreenCommentRequest request, string author, CancellationToken ct)
    {
        var body = request.Body?.Trim() ?? "";
        if (body.Length == 0)
            throw new ValidationException("body", "Say what to change.");
        if (body.Length > MaxCommentChars)
            throw new ValidationException("body", $"A comment is at most {MaxCommentChars} characters.");
        var rect = request.Rect ?? throw new ValidationException("rect", "Pin the comment to a rectangle on the screenshot.");
        if (!InUnit(rect.X) || !InUnit(rect.Y) || !(rect.Width > 0) || !(rect.Height > 0) || rect.X + rect.Width > 1.0001 || rect.Y + rect.Height > 1.0001)
            throw new ValidationException("rect", "The rectangle must lie within the screenshot (fractions from 0 to 1).");
        var side = (request.Side ?? "after").Trim().ToLowerInvariant();
        if (side is not ("after" or "before" or "diff"))
            throw new ValidationException("side", "side must be after, before or diff.");
        var run = await store.GetRunAsync(request.RunId, ct);
        if (run is null || !string.Equals(run.Repo, request.Repo?.Trim(), StringComparison.OrdinalIgnoreCase) || run.PrNumber != request.PrNumber)
            throw new NotFoundException("ScreensRun", request.RunId.ToString());
        var shots = await store.ShotsAsync(run.Id, ct);
        if (!shots.Any(s => s.StoryId == request.StoryId && s.Viewport == request.Viewport))
            throw new ValidationException("storyId", $"The run has no screenshot of {request.StoryId} at {request.Viewport}.");
        var comment = new ScreenComment
        {
            Id = Guid.NewGuid(), Repo = run.Repo, PrNumber = run.PrNumber, RunId = run.Id, StoryId = request.StoryId, Viewport = request.Viewport,
            Side = side, X = rect.X, Y = rect.Y, Width = Math.Min(rect.Width, 1 - rect.X), Height = Math.Min(rect.Height, 1 - rect.Y),
            Body = body, Author = author, State = ScreenComment.Open, CreatedAt = Now, UpdatedAt = Now,
        };
        await store.AddCommentAsync(comment, ct);
        return ToDto(comment);
    }

    private static bool InUnit(double v) => v is >= 0 and <= 1;

    /// <summary>
    /// Sends the PR's open screen comments: to the building agent (resumed, else a fresh one in the project checkout) as a fix on the
    /// branch, or to the author as one PR comment. The agent's push starts the next screens run, which regenerates the screenshots.
    /// </summary>
    public async Task<SendScreenCommentsResultDto> SendAsync(SendScreenCommentsRequest request, string by, CancellationToken ct)
    {
        var repo = request.Repo?.Trim() ?? "";
        var to = request.To?.Trim().ToLowerInvariant() switch
        {
            "agent" => ScreenComment.ToAgent,
            "author" => ScreenComment.ToAuthor,
            _ => throw new ValidationException("to", "to must be agent or author."),
        };
        var open = (await store.CommentsAsync(repo, request.PrNumber, ct)).Where(c => c.State == ScreenComment.Open).ToList();
        if (open.Count == 0)
            throw new ConflictException("There are no open screen comments to send.", "screens_nothing_to_send");
        var shots = new Dictionary<Guid, List<ScreenShot>>();
        foreach (var runId in open.Select(c => c.RunId).Distinct())
            shots[runId] = await store.ShotsAsync(runId, ct);
        var runs = new Dictionary<Guid, ScreensRun?>();
        foreach (var runId in shots.Keys)
            runs[runId] = await store.GetRunAsync(runId, ct);
        var baseUrl = reviewSettings.Value.PublicBaseUrl?.TrimEnd('/');
        var body = CommentsText(open, shots, runs, baseUrl, request.Note, markdown: to == ScreenComment.ToAuthor);
        var ids = open.Select(c => c.Id).ToList();
        if (to == ScreenComment.ToAgent)
        {
            var review = await flowStore.RunStateAsync(repo, request.PrNumber, ct)
                ?? throw new ConflictException("No review run for this pull request yet: sending to the agent needs one.", "screens_no_review_run");
            var result = await changeService.SendBriefAsync(review.RunId, "Screen comments", body,
                $"Screen comments on {repo}#{request.PrNumber}", by, $"Screen comments from {by}", ct);
            await store.MarkCommentsSentAsync(ids, to, result.Fix.Id, Now, ct);
            logger.LogInformation("{By} sent {Count} screen comment(s) on {Repo}#{Pr} to the agent (task {TaskId})", by, ids.Count, repo, request.PrNumber,
                result.Fix.AgentTaskId);
            return new SendScreenCommentsResultDto(to, ids.Count, result.Fix.Id, result.Fix.AgentTaskId, null,
                $"Sent {ids.Count} comment(s) to the agent. Its push starts a new screens run.");
        }

        var head = runs.Values.OfType<ScreensRun>().MaxBy(r => r.CreatedAt);
        var binding = router.Resolve(head?.Host ?? ReviewHost.GitHub, repo, request.PrNumber, null, null);
        if (!binding.Host.Capabilities.CanPostConversation)
            throw new ConflictException("The code host cannot post a comment on this pull request.", "screens_cannot_comment");
        var reply = await binding.Host.PostConversationCommentAsync(binding.Target, $"**Screen comments from {by}**\n\n{body}", ct);
        await store.MarkCommentsSentAsync(ids, to, null, Now, ct);
        logger.LogInformation("{By} sent {Count} screen comment(s) on {Repo}#{Pr} to the author", by, ids.Count, repo, request.PrNumber);
        return new SendScreenCommentsResultDto(to, ids.Count, null, null, reply.Url, $"Posted {ids.Count} comment(s) on the pull request.");
    }

    /// <summary>One entry per comment: the story and viewport, where on the screenshot (pixels), what to change, and links.</summary>
    internal static string CommentsText(IReadOnlyList<ScreenComment> comments, IReadOnlyDictionary<Guid, List<ScreenShot>> shots,
        IReadOnlyDictionary<Guid, ScreensRun?> runs, string? baseUrl, string? note, bool markdown)
    {
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(note))
            text.AppendLine(note.Trim()).AppendLine();
        var n = 0;
        foreach (var c in comments)
        {
            n++;
            var shot = shots.TryGetValue(c.RunId, out var list) ? list.FirstOrDefault(s => s.StoryId == c.StoryId && s.Viewport == c.Viewport) : null;
            var run = runs.TryGetValue(c.RunId, out var r) ? r : null;
            var width = shot?.Width ?? 0;
            var height = shot?.Height ?? 0;
            var where = width > 0 && height > 0
                ? $"x {c.X * width:0}-{(c.X + c.Width) * width:0}, y {c.Y * height:0}-{(c.Y + c.Height) * height:0} of {width}x{height}"
                : $"x {c.X:P0}-{c.X + c.Width:P0}, y {c.Y:P0}-{c.Y + c.Height:P0}";
            var story = shot is null ? c.StoryId : $"{shot.Title} / {shot.Name}";
            text.AppendLine(markdown
                ? $"{n}. **{story}** ({c.Viewport}, {c.Side} screenshot, {where}) from {c.Author}:"
                : $"{n}. Story {story} (id {c.StoryId}{(shot?.File is { } f ? $", {f}" : "")}), {c.Viewport} viewport, {c.Side} screenshot, region {where}, from {c.Author}:");
            foreach (var line in c.Body.Split('\n'))
                text.AppendLine($"   {line.TrimEnd()}");
            var image = c.Side switch { "before" => shot?.Before, "diff" => shot?.Diff, _ => shot?.After };
            if (baseUrl is not null && run is not null && image is not null)
                text.AppendLine($"   Screenshot: {baseUrl}{FileUrl(run.Id, image)}");
            if (baseUrl is not null && run?.StorybookPath is { } sb)
                text.AppendLine($"   Live story (head): {baseUrl}{FileUrl(run.Id, sb + "/index.html")}?path=/story/{Uri.EscapeDataString(c.StoryId)}");
        }

        return text.ToString().Replace("\r\n", "\n").TrimEnd();
    }

    // ------------------------------------------------------------------ Needs me

    /// <summary>
    /// D7: a done run with changed screens, for the people who opted in (<c>TeamHome:Screens:NeedsMeLogins</c>) and the flow's UI stage
    /// approvers, until they mark the stage looked at. Only flows with a UI stage (where "looked at" is recorded) list it. Advisory: the
    /// item never blocks anything.
    /// </summary>
    public async Task<List<NeedsMeItemDto>> NeedsMeAsync(ReviewViewer viewer, CancellationToken ct)
    {
        var items = new List<NeedsMeItemDto>();
        if (!Options.Enabled || string.IsNullOrWhiteSpace(viewer.Login))
            return items;
        var optedIn = Options.NeedsMeLogins.Contains(viewer.Login, StringComparer.OrdinalIgnoreCase);
        foreach (var run in await store.RecentDoneAsync(Now - TimeSpan.FromDays(14), 100, ct))
        {
            if (await flowStore.ForPrAsync(run.Repo, run.PrNumber, ct) is not { Active: true } row)
                continue;
            var stage = FlowService.Definition(row).Stages.FirstOrDefault(s => s.Review == FlowReviewKinds.Ui);
            if (stage is null)
                continue;
            var listed = stage.Approvers is { IsEmpty: false } && FlowService.CanApprove(stage, viewer, null);
            if (!optedIn && !listed)
                continue;
            var looked = (await flowStore.ArchitectureAsync(run.Repo, run.PrNumber, null, ct))
                .Any(a => a.StageId == stage.Id && a.Reviewer == ArchitectureReviewers.Person
                    && string.Equals(a.Actor, viewer.Login, StringComparison.OrdinalIgnoreCase) && a.CreatedAt >= (run.FinishedAt ?? run.CreatedAt));
            if (looked)
                continue;
            var byName = optedIn || stage.Approvers!.Users.Contains(viewer.Login, StringComparer.OrdinalIgnoreCase);
            var link = $"/changes?repo={Uri.EscapeDataString(run.Repo)}&pr={run.PrNumber}&tab=screens";
            var target = new Dictionary<string, object?> { ["repo"] = run.Repo, ["prNumber"] = run.PrNumber, ["stageId"] = stage.Id };
            var lookedAt = new NeedsMeActionDto("screens-looked", "Looked at", "POST", "/api/changes/architecture",
                Body: new Dictionary<string, object?>(target) { ["decision"] = ArchitectureDecisions.Approved });
            // The UI stage's decision is recorded like an architecture one (DecideAsync accepts a UI stage) and never blocks.
            var suggest = new NeedsMeActionDto("screens-suggest", "Suggest changes", "POST", "/api/changes/architecture", NeedsText: true,
                Body: new Dictionary<string, object?>(target) { ["decision"] = ArchitectureDecisions.ChangesRequested }, TextField: "note");
            var open = new NeedsMeActionDto("open", "Open screens", null, link);
            items.Add(new NeedsMeItemDto($"screens:{run.Id:D}", "Screens", NeedsMeKind.UI, row.Title,
                $"{stage.Label} (advisory): {FlowScreens(run).Describe()}", link, run.FinishedAt ?? run.CreatedAt, null,
                $"{run.Repo}#{run.PrNumber}", stage.Approvers?.Teams.FirstOrDefault(), row.OwnerLogin, byName ? "me" : "team", open,
                [open, lookedAt, suggest]));
        }

        return items;
    }

    private static string Short(string sha) => sha.Length > 12 ? sha[..12] : sha;

    private static string? Cap(string? text, int max) => text is null ? null : text.Length <= max ? text : text[..max];
}
