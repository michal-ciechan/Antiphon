using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace Antiphon.Tests.Application;

/// <summary>CARD-2696: <see cref="DesktopLegacyWorld"/> with the prune on, aged build output and the prune's run, rows and log.</summary>
internal static class BuildOutputPruneWorld
{
    public const int FileBytes = 64;

    public static async Task<DesktopLegacyWorld> CreateAsync(Action<WorktreeLegacyReleaseSettings>? tweak = null)
    {
        var w = await DesktopLegacyWorld.CreateAsync(settings =>
        {
            settings.PruneBuildOutput = true;
            tweak?.Invoke(settings);
        }, services =>
        {
            services.AddSingleton<ILogger<DesktopLegacyReleasePolicyService>>(new RecordingLogger<DesktopLegacyReleasePolicyService>());
            services.AddScoped<WorktreeBuildOutputPrune>();
        });
        // The fixture's .gitignore already names bin-*/, obj/ and .antiphon/; the common exclude adds the rest untracked.
        var info = Directory.CreateDirectory(Path.Combine(w.Fixture.Repository, ".git", "info"));
        await File.AppendAllTextAsync(Path.Combine(info.FullName, "exclude"), "\nbin/\nnode_modules/\ndist/\nlogs/\n");
        return w;
    }

    /// <summary>Writes files of <see cref="FileBytes"/> bytes last written 30 h ago, then ages every folder above them.</summary>
    public static void Seed(this DesktopLegacyWorld w, DesktopLegacyWorld.Handle task, params string[] files)
    {
        foreach (var file in files)
        {
            var path = Path.Combine(task.Path, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, new byte[FileBytes]);
            File.SetLastWriteTimeUtc(path, w.Now.AddHours(-30));
        }
        foreach (var file in files)
            w.Age(task, Path.GetDirectoryName(file)!);
    }

    /// <summary>Ages a folder and its parents (not the tree itself): a child written into a folder touches the folder.</summary>
    public static void Age(this DesktopLegacyWorld w, DesktopLegacyWorld.Handle task, string folder)
    {
        for (var relative = folder; !string.IsNullOrEmpty(relative); relative = Path.GetDirectoryName(relative))
            Directory.SetLastWriteTimeUtc(Path.Combine(task.Path, relative), w.Now.AddHours(-30));
    }

    public static bool Has(this DesktopLegacyWorld w, DesktopLegacyWorld.Handle task, string relative) =>
        Path.Exists(Path.Combine(task.Path, relative));

    public static async Task<List<WorktreeResidueRun>> PruneRunsAsync(this DesktopLegacyWorld w)
    {
        await using var db = w.Db();
        return await db.WorktreeResidueRuns.AsNoTracking()
            .Where(r => r.Scope == DesktopLegacyReleasePolicyService.PruneScope).OrderBy(r => r.StartedAt).ToListAsync();
    }

    public static async Task<List<WorktreeResidueRunCandidate>> PruneRowsAsync(this DesktopLegacyWorld w, DesktopLegacyWorld.Handle task)
    {
        await using var db = w.Db();
        return await db.WorktreeResidueRunCandidates.AsNoTracking()
            .Where(r => r.TaskId == task.Id && r.Lane == DesktopLegacyReleasePolicyService.PruneLane)
            .OrderBy(r => r.EvaluatedAt).ToListAsync();
    }

    /// <summary>The prune cursor as <c>kind|reason</c>, or null.</summary>
    public static async Task<string?> PruneCursorAsync(this DesktopLegacyWorld w, DesktopLegacyWorld.Handle task)
    {
        await using var db = w.Db();
        var key = DesktopLegacyReleasePolicyService.PruneCursorKey(task.Id);
        var cursor = await db.WorktreeResidueCandidateCursors.AsNoTracking().SingleOrDefaultAsync(c => c.CandidateKey == key);
        var parts = cursor?.LastOutcomeKey?.Split('|', 5);
        return parts is null ? null : parts[1] + "|" + parts[4];
    }

    /// <summary>The fields of a prune run's summary line.</summary>
    public static IReadOnlyDictionary<string, object?> PruneLog(this DesktopLegacyWorld w, WorktreeResidueRun run)
    {
        var log = (RecordingLogger<DesktopLegacyReleasePolicyService>)w.Host.Services
            .GetRequiredService<ILogger<DesktopLegacyReleasePolicyService>>();
        return log.Entries.Single(e => Equals(e.State.GetValueOrDefault("RunId"), run.Id) && e.State.ContainsKey("Worktrees")).State;
    }

    public static async Task AssertPrunedAsync(this DesktopLegacyWorld w, DesktopLegacyWorld.Handle task, params string[] folders)
    {
        foreach (var folder in folders)
            w.Has(task, folder).ShouldBeFalse(folder + " is pruned");
        Directory.GetFileSystemEntries(task.Path, "bin-antiphon-prune-*", SearchOption.AllDirectories)
            .ShouldBeEmpty("no renamed folder is left");
        (await w.PruneRowsAsync(task)).ShouldContain(r => r.Outcome == "Removed" && r.ReasonCode == "pruned");
    }
}
