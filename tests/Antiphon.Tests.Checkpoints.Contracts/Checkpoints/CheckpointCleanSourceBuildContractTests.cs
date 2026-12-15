using System.Runtime.InteropServices;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// MSBuild contract half of CheckpointCleanSourceTests (group-110 round 16): the one real head-mode SDK and TUnit row,
// the default for task checkpoints, goes green end to end. It runs in the checkpoint contracts suite, selected when
// the build driver changes, and in rc Full (an SDK upgrade changes this behaviour with no repository diff).
[Category("Unit")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class CheckpointCleanSourceBuildContractTests : CheckpointCleanSourceFixture
{
    // One real head-mode build carries both the source-inventory bypass (ignored, untracked and hard-linked
    // inputs stay unread) and the default no-clean outcome (the row output and the warm folders stay).
    [Test]
    public async Task C2274_head_row_does_not_read_ignored_or_untracked_source_files_and_keeps_outputs_by_default()
    {
        var (repo, _) = CreateRepository();
        WriteSdkProject(repo, "");
        File.AppendAllText(Path.Combine(repo, ".gitignore"), "bin/\nobj/\n");
        var sha = Commit(repo);
        foreach (var folder in WarmFolders)
            File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(repo, "App", folder)).FullName, "kept.txt"), "warm");
        var cache = Directory.CreateDirectory(Path.Combine(repo, "bin")).FullName;
        for (var i = 0; i < 2048; i++)
            File.WriteAllText(Path.Combine(cache, $"cache-{i}.txt"), "warm build output");
        File.WriteAllText(Path.Combine(repo, "local.txt"), "untracked input");
        var outside = Path.Combine(TempDir(), "cache");
        File.WriteAllText(outside, "external bytes");
        var alias = Path.Combine(Directory.CreateDirectory(Path.Combine(repo, "App", "bin-earlier")).FullName, "payload");
        CreateHardLink(outside, alias);
        var originalOutside = NativeHardLink.Observe(outside);
        var originalAlias = NativeHardLink.Observe(alias);
        originalAlias.ShouldBe(originalOutside);
        originalOutside.Links.ShouldBe(2u);
        var stamped = new List<string>();
        var driver = new ProcessDriver
        {
            StandaloneStamp = path =>
            {
                stamped.Add(path);
                return BuildConfinement.Stamp(path);
            },
            TestStartOverride = CheckpointWarmCompiler.ApplyAsync,
        };

        var result = await RealRow(repo, sha, driver);

        stamped.ShouldBeEmpty("head mode must bypass the source inventory");
        result.Exit.ShouldBe(0, result.Output);
        result.Report.Worktree.ShouldBe(repo);
        result.Report.Source.SourceMode.ShouldBe("head");
        result.Report.Source.Start.DirtyFiles.ShouldBe(0);
        ReportValidator.Validate(result.Report, sha).ShouldBeNull(result.Output);
        Directory.GetFiles(cache).Length.ShouldBe(2048);
        File.ReadAllText(alias).ShouldBe("external bytes");
        File.ReadAllText(outside).ShouldBe("external bytes");
        NativeHardLink.Observe(alias).ShouldBe(originalAlias, "the earlier output alias must retain its identity and link count");
        NativeHardLink.Observe(outside).ShouldBe(originalOutside, "the external file must retain its identity and link count");
        AssertCleanedOnlyWhenRequested(repo, result.Report, cleanOutputs: false);
        var (exit, output) = await ValidateRow(repo, sha);
        exit.ShouldBe(0, output);
        output.ShouldContain("sourceMode=head");
    }
}
