using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>Document eligibility and byte-preserving source copy/ZIP behavior.</summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class DeliverableBundleServiceTests
{
    [Test]
    [Arguments(AgentTaskRole.Plan, false)]
    [Arguments(AgentTaskRole.Plan, true)]
    [Arguments(AgentTaskRole.Docs, false)]
    [Arguments(AgentTaskRole.Docs, true)]
    [Arguments(AgentTaskRole.Custom, false)]
    [Arguments(AgentTaskRole.Custom, true)]
    public async Task Default_settlement_preserves_sources_without_conversion(
        AgentTaskRole role, bool secondProject)
    {
        using var workspace = new TempDir();
        WriteDocs(workspace.Path, "01-requirements.md", "02-design.md", "03-api.md", "04-test.md");
        var task = NewTask(workspace.Path, role, WorkspaceMode.Worktree);
        task.ProjectId = secondProject
            ? Guid.Parse("22222222-2222-2222-2222-222222222222")
            : Guid.Parse("11111111-1111-1111-1111-111111111111");
        var report = """
            Wrote `docs/features/001-kalshi-ref-data-downloader/01-requirements.md`,
            `docs/features/001-kalshi-ref-data-downloader/02-design.md`,
            `docs/features/001-kalshi-ref-data-downloader/03-api.md`,
            `docs/features/001-kalshi-ref-data-downloader/04-test.md`.
            """;

        await CreateService().TryBuildAsync(task, report, db: null, CancellationToken.None);

        task.DeliverableBundleDir.ShouldNotBeNull();
        task.DeliverableBundleDir.ShouldBe(
            Path.Combine(workspace.Path, ".antiphon", "deliverables", DelegationReportFormatter.Short(task.Id)));
        task.DeliverableFileCount.ShouldBe(4);
        task.DeliverablePdfPath.ShouldBeNull();
        task.DeliverableRenderError.ShouldBeNull();
        Directory.GetFiles(task.DeliverableBundleDir, "*.md").Length.ShouldBe(4);
        File.Exists(Path.Combine(task.DeliverableBundleDir, "render.log")).ShouldBeFalse();
        DeliverableBundleService.ListAttachableFiles(task).Count.ShouldBe(4);
        DeliverableBundleService.FormatNoteBit(task).ShouldBe("4 md");
        foreach (var name in new[] { "01-requirements.md", "02-design.md", "03-api.md", "04-test.md" })
        {
            var original = Path.Combine(workspace.Path, "docs", "features",
                "001-kalshi-ref-data-downloader", name);
            var bundled = Path.Combine(task.DeliverableBundleDir, name);
            (await File.ReadAllBytesAsync(bundled)).ShouldBe(await File.ReadAllBytesAsync(original));
        }
    }

    [Test]
    public async Task Legacy_browser_configuration_does_not_launch_a_renderer()
    {
        using var workspace = new TempDir();
        WriteDocs(workspace.Path, "01-requirements.md", "02-design.md", "03-api.md", "04-test.md");
        var browserLog = Path.Combine(workspace.Path, "browser-called.txt");
        var browser = Path.Combine(workspace.Path, OperatingSystem.IsWindows() ? "fake-browser.cmd" : "fake-browser.sh");
        await File.WriteAllTextAsync(browser, OperatingSystem.IsWindows()
            ? $"@echo off\r\necho invoked > \"{browserLog}\"\r\nexit /b 1\r\n"
            : $"#!/bin/sh\nprintf invoked > '{browserLog}'\nexit 1\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(browser, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Deliverables:Enabled"] = "true",
            ["Deliverables:BrowserPath"] = browser,
            ["Deliverables:RenderTimeoutSeconds"] = "1",
        }).Build();
        var settings = new DeliverablesSettings();
        config.GetSection(DeliverablesSettings.SectionName).Bind(settings);
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Worktree);

        await CreateService(settings).TryBuildAsync(task, """
            Wrote `docs/features/001-kalshi-ref-data-downloader/01-requirements.md`,
            `docs/features/001-kalshi-ref-data-downloader/02-design.md`,
            `docs/features/001-kalshi-ref-data-downloader/03-api.md`,
            `docs/features/001-kalshi-ref-data-downloader/04-test.md`.
            """, db: null, CancellationToken.None);

        task.DeliverableFileCount.ShouldBe(4);
        task.DeliverablePdfPath.ShouldBeNull();
        task.DeliverableRenderError.ShouldBeNull();
        File.Exists(browserLog).ShouldBeFalse();
        File.Exists(Path.Combine(task.DeliverableBundleDir!, "render.log")).ShouldBeFalse();
        DeliverableBundleService.FormatNoteBit(task).ShouldBe("4 md");
    }

    [Test]
    public async Task Docs_cards_and_antiphon_paths_are_never_included()
    {
        using var workspace = new TempDir();
        var features = Path.Combine(workspace.Path, "docs", "features", "one");
        Directory.CreateDirectory(features);
        await File.WriteAllTextAsync(Path.Combine(features, "ok.md"), "# ok");
        Directory.CreateDirectory(Path.Combine(workspace.Path, "docs", "cards"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, "docs", "cards", "CARD-0001.md"), "# card");
        Directory.CreateDirectory(Path.Combine(workspace.Path, ".antiphon"));
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, ".antiphon", "note.md"), "# note");
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Shared);
        var report = "`docs/features/one/ok.md` `docs/cards/CARD-0001.md` `.antiphon/note.md`";

        await CreateService().TryBuildAsync(task, report, db: null, CancellationToken.None);

        task.DeliverableFileCount.ShouldBe(1);
        File.Exists(Path.Combine(task.DeliverableBundleDir!, "ok.md")).ShouldBeTrue();
        Directory.GetFiles(task.DeliverableBundleDir!, "*.md").Length.ShouldBe(1);
    }

    [Test]
    public async Task More_than_five_sources_or_a_1mb_source_are_zipped()
    {
        using var workspace = new TempDir();
        var names = Enumerable.Range(1, 6).Select(i => $"{i:00}.md").ToArray();
        WriteDocs(workspace.Path, names);
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Shared);
        var report = string.Join(" ", names.Select(n => $"`docs/features/001-kalshi-ref-data-downloader/{n}`"));

        await CreateService().TryBuildAsync(task, report, db: null, CancellationToken.None);

        Directory.GetFiles(task.DeliverableBundleDir!, "*.md").ShouldBeEmpty();
        var zip = Directory.GetFiles(task.DeliverableBundleDir!, "*-sources.zip").ShouldHaveSingleItem();
        using var archive = ZipFile.OpenRead(zip);
        archive.Entries.Count.ShouldBe(6);
        archive.Entries.Select(e => e.FullName.Replace('\\', '/'))
            .ShouldContain("docs/features/001-kalshi-ref-data-downloader/01.md");
    }

    [Test]
    public async Task Source_bytes_survive_inline_copy_and_manifest_records_them()
    {
        using var workspace = new TempDir();
        var relative = "docs/features/one/unicode.md";
        var source = Path.Combine(workspace.Path, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("# Zażółć 😀\r\nlast  \r\n")).ToArray();
        await File.WriteAllBytesAsync(source, bytes);
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Shared);

        await CreateService().TryBuildAsync(task, $"`{relative}`", null, CancellationToken.None);

        var copy = DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem();
        (await File.ReadAllBytesAsync(copy)).ShouldBe(bytes);
        var manifest = await File.ReadAllTextAsync(Path.Combine(task.DeliverableBundleDir!, "source-manifest.json"));
        manifest.ShouldContain(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        manifest.ShouldContain(relative);
    }

    [Test]
    [Arguments("worktree")]
    [Arguments("working")]
    [Arguments("repo")]
    public async Task Source_bytes_survive_each_disk_read_root(string sourceRoot)
    {
        using var workspace = new TempDir();
        var worktree = Path.Combine(workspace.Path, "worktree");
        var working = Path.Combine(workspace.Path, "working");
        var repo = Path.Combine(workspace.Path, "repo");
        Directory.CreateDirectory(worktree);
        Directory.CreateDirectory(working);
        Directory.CreateDirectory(repo);
        var relative = Path.Combine("docs", "features", "source.md");
        var root = sourceRoot switch
        {
            "worktree" => worktree,
            "working" => working,
            "repo" => repo,
            _ => throw new ArgumentOutOfRangeException(nameof(sourceRoot)),
        };
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var expected = Encoding.Unicode.GetPreamble()
            .Concat(Encoding.Unicode.GetBytes("# source\r\nZażółć ✨  \r\n"))
            .ToArray();
        await File.WriteAllBytesAsync(path, expected);
        var task = NewTask(repo, AgentTaskRole.Docs, WorkspaceMode.Worktree);
        task.WorktreePath = worktree;
        task.WorkingDirectory = working;

        await CreateService().TryBuildAsync(task,
            "`docs/features/source.md`", db: null, CancellationToken.None);

        task.DeliverableFileCount.ShouldBe(1);
        var copy = DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem();
        (await File.ReadAllBytesAsync(copy)).ShouldBe(expected);
        var manifest = await File.ReadAllTextAsync(Path.Combine(task.DeliverableBundleDir!,
            DeliverableBundleService.SourceManifestName));
        manifest.ShouldContain(Convert.ToHexString(SHA256.HashData(expected)).ToLowerInvariant());
    }

    [Test]
    public async Task Source_bytes_from_all_disk_roots_survive_a_single_zip()
    {
        using var workspace = new TempDir();
        var worktree = Path.Combine(workspace.Path, "worktree");
        var working = Path.Combine(workspace.Path, "working");
        var repo = Path.Combine(workspace.Path, "repo");
        Directory.CreateDirectory(worktree);
        Directory.CreateDirectory(working);
        Directory.CreateDirectory(repo);
        var roots = new[] { worktree, working, repo };
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < 6; i++)
        {
            var relative = $"docs/features/source-{i}.md";
            var bytes = Encoding.Unicode.GetPreamble()
                .Concat(Encoding.Unicode.GetBytes($"# source {i}\r\nZażółć ✨  \r\n"))
                .ToArray();
            expected.Add(relative, bytes);
            var path = Path.Combine(roots[i % roots.Length],
                relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes);
        }

        var task = NewTask(repo, AgentTaskRole.Docs, WorkspaceMode.Worktree);
        task.WorktreePath = worktree;
        task.WorkingDirectory = working;
        await CreateService().TryBuildAsync(task,
            string.Join(' ', expected.Keys.Select(path => $"`{path}`")),
            db: null, CancellationToken.None);

        task.DeliverableFileCount.ShouldBe(6);
        var zip = DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem();
        DeliverableBundleService.FormatNoteBit(task).ShouldBe("6 md, sources zip");
        var manifest = JsonSerializer.Deserialize<DeliverableBundleService.SourceManifest>(
            await File.ReadAllTextAsync(Path.Combine(task.DeliverableBundleDir!,
                DeliverableBundleService.SourceManifestName)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        manifest.Complete.ShouldBeTrue();
        manifest.Omitted.ShouldBeEmpty();
        manifest.Sources.Count.ShouldBe(6);
        using var archive = ZipFile.OpenRead(zip);
        archive.Entries.Count.ShouldBe(6);
        foreach (var member in manifest.Sources)
        {
            var bytes = expected[member.OriginalRelativePath];
            member.StoredFile.ShouldBe(Path.GetFileName(zip));
            member.ZipEntry.ShouldBe(member.OriginalRelativePath);
            member.Length.ShouldBe(bytes.LongLength);
            member.Sha256.ShouldBe(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            await using var entry = archive.GetEntry(member.ZipEntry!)!.Open();
            using var copied = new MemoryStream();
            await entry.CopyToAsync(copied);
            copied.ToArray().ShouldBe(bytes);
        }
    }

    [Test]
    public async Task Forty_one_sources_are_all_preserved_and_stale_files_are_not_implicit()
    {
        using var workspace = new TempDir();
        var names = Enumerable.Range(1, 41).Select(i => $"{i:00}.md").ToArray();
        WriteDocs(workspace.Path, names);
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Shared);
        var report = string.Join(" ", names.Select(n => $"`docs/features/001-kalshi-ref-data-downloader/{n}`"));

        await CreateService().TryBuildAsync(task, report, null, CancellationToken.None);

        task.DeliverableFileCount.ShouldBe(41);
        var zip = DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem();
        using (var archive = ZipFile.OpenRead(zip)) archive.Entries.Count.ShouldBe(41);
        await File.WriteAllTextAsync(Path.Combine(task.DeliverableBundleDir!, "stale.pdf"), "stale");
        await File.WriteAllTextAsync(Path.Combine(task.DeliverableBundleDir!, "unlisted.md"), "unlisted");
        DeliverableBundleService.ListAttachableFiles(task).ShouldBe(new[] { zip });
    }

    [Test]
    public async Task Source_budget_records_omitted_inputs_without_claiming_completeness()
    {
        using var workspace = new TempDir();
        var root = Path.Combine(workspace.Path, "docs", "features", "budget");
        Directory.CreateDirectory(root);
        var exact = Path.Combine(root, "a.md");
        await using (var stream = File.Create(exact)) stream.SetLength(64L * 1024 * 1024);
        await File.WriteAllTextAsync(Path.Combine(root, "b.md"), "x");
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Shared);

        await CreateService().TryBuildAsync(task,
            "`docs/features/budget/a.md` `docs/features/budget/b.md`", null, CancellationToken.None);

        task.DeliverableFileCount.ShouldBe(1);
        var zip = DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem();
        using (var archive = ZipFile.OpenRead(zip))
            archive.Entries.Select(e => e.FullName).ShouldBe(new[] { "docs/features/budget/a.md" });
        var manifest = await File.ReadAllTextAsync(Path.Combine(task.DeliverableBundleDir!, "source-manifest.json"));
        manifest.ShouldContain("\"complete\": false");
        manifest.ShouldContain("docs/features/budget/b.md");
        DeliverableBundleService.FormatNoteBit(task).ShouldContain("sources incomplete");
    }

    [Test]
    public async Task A_code_task_with_a_mixed_diff_and_no_named_doc_gets_no_bundle()
    {
        using var repo = await GitRepo.CreateAsync();
        var baseSha = await repo.HeadAsync();
        Directory.CreateDirectory(Path.Combine(repo.Path, "src"));
        Directory.CreateDirectory(Path.Combine(repo.Path, "docs"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "src", "A.cs"), "class A;");
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "docs", "note.md"), "# n");
        var task = NewTask(repo.Path, AgentTaskRole.Code, WorkspaceMode.Worktree);
        task.WorktreeBaseSha = baseSha;

        await CreateService().TryBuildAsync(task, "rewrote A.cs and a note.", db: null, CancellationToken.None);

        task.DeliverableBundleDir.ShouldBeNull();
        task.DeliverableFileCount.ShouldBe(0);
    }

    [Test]
    public async Task A_code_task_whose_range_is_all_markdown_gets_a_bundle()
    {
        using var repo = await GitRepo.CreateAsync();
        var baseSha = await repo.HeadAsync();
        Directory.CreateDirectory(Path.Combine(repo.Path, "docs", "features", "one"));
        await File.WriteAllTextAsync(Path.Combine(repo.Path, "docs", "features", "one", "spec.md"), "# spec");
        var task = NewTask(repo.Path, AgentTaskRole.Code, WorkspaceMode.Worktree);
        task.WorktreeBaseSha = baseSha;

        await CreateService().TryBuildAsync(task, "docs only.", db: null, CancellationToken.None);

        task.DeliverableBundleDir.ShouldNotBeNull();
        task.DeliverableFileCount.ShouldBe(1);
        File.Exists(Path.Combine(task.DeliverableBundleDir!, "spec.md")).ShouldBeTrue();
    }

    [Test]
    public async Task A_plan_role_reads_a_branch_only_path_via_git()
    {
        using var repo = await GitRepo.CreateAsync();
        var relative = Path.Combine("docs", "superpowers", "plans", "plan.md");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(repo.Path, relative))!);
        var expected = Encoding.UTF8.GetPreamble()
            .Concat(Encoding.UTF8.GetBytes("# Plan on branch\r\nZażółć ✨  \r\n"))
            .ToArray();
        await File.WriteAllBytesAsync(Path.Combine(repo.Path, relative), expected);
        // Store the CRLF bytes verbatim; a host core.autocrlf=true would normalise the blob to LF.
        await repo.RunAsync("config", "core.autocrlf", "false");
        await repo.RunAsync("add", "-A");
        await repo.RunAsync("commit", "-m", "plan");
        await repo.RunAsync("branch", "feat/plan");
        File.Delete(Path.Combine(repo.Path, relative));
        var task = NewTask(repo.Path, AgentTaskRole.Plan, WorkspaceMode.Worktree);
        task.WorktreeBranch = "feat/plan";

        await CreateService().TryBuildAsync(
            task, "delivered `docs/superpowers/plans/plan.md`.", db: null, CancellationToken.None);

        task.DeliverableBundleDir.ShouldNotBeNull();
        task.DeliverableFileCount.ShouldBe(1);
        (await File.ReadAllBytesAsync(Path.Combine(task.DeliverableBundleDir!, "plan.md")))
            .ShouldBe(expected);
    }

    [Test]
    public async Task Branch_only_git_sources_survive_zip_with_exact_bytes_and_manifest_hashes()
    {
        using var repo = await GitRepo.CreateAsync();
        await repo.RunAsync("config", "core.autocrlf", "false");
        var expected = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < 6; i++)
        {
            var relative = $"docs/features/branch/source-{i}.md";
            var bytes = Encoding.Unicode.GetPreamble()
                .Concat(Encoding.Unicode.GetBytes($"# branch {i}\r\nZażółć ✨  \r\n"))
                .ToArray();
            expected.Add(relative, bytes);
            var path = Path.Combine(repo.Path, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes);
        }

        await repo.RunAsync("add", "-A");
        await repo.RunAsync("commit", "-m", "branch sources");
        await repo.RunAsync("branch", "feat/sources");
        foreach (var relative in expected.Keys)
            File.Delete(Path.Combine(repo.Path, relative.Replace('/', Path.DirectorySeparatorChar)));

        var task = NewTask(repo.Path, AgentTaskRole.Docs, WorkspaceMode.Worktree);
        task.WorktreeBranch = "feat/sources";
        await CreateService().TryBuildAsync(task,
            string.Join(' ', expected.Keys.Select(path => $"`{path}`")),
            db: null, CancellationToken.None);

        task.DeliverableFileCount.ShouldBe(6);
        DeliverableBundleService.FormatNoteBit(task).ShouldBe("6 md, sources zip");
        var zip = DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem();
        var manifest = JsonSerializer.Deserialize<DeliverableBundleService.SourceManifest>(
            await File.ReadAllTextAsync(Path.Combine(task.DeliverableBundleDir!,
                DeliverableBundleService.SourceManifestName)),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        manifest.Complete.ShouldBeTrue();
        manifest.Omitted.ShouldBeEmpty();
        manifest.Sources.Count.ShouldBe(expected.Count);
        using var archive = ZipFile.OpenRead(zip);
        archive.Entries.Count.ShouldBe(expected.Count);
        foreach (var member in manifest.Sources)
        {
            var bytes = expected[member.OriginalRelativePath];
            member.StoredFile.ShouldBe(Path.GetFileName(zip));
            member.ZipEntry.ShouldBe(member.OriginalRelativePath);
            member.Length.ShouldBe(bytes.LongLength);
            member.Sha256.ShouldBe(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
            await using var entry = archive.GetEntry(member.ZipEntry!)!.Open();
            using var copied = new MemoryStream();
            await entry.CopyToAsync(copied);
            copied.ToArray().ShouldBe(bytes);
        }
    }

    [Test]
    public async Task Enabled_false_is_a_no_op()
    {
        using var workspace = new TempDir();
        WriteDocs(workspace.Path, "01-requirements.md");
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Shared);
        var settings = new DeliverablesSettings
        {
            Enabled = false,
        };

        await CreateService(settings).TryBuildAsync(
            task, "`docs/features/001-kalshi-ref-data-downloader/01-requirements.md`", db: null,
            CancellationToken.None);

        task.DeliverableBundleDir.ShouldBeNull();
    }

    [Test]
    [Arguments(AgentTaskStatus.Failed)]
    [Arguments(AgentTaskStatus.Canceled)]
    public async Task Unsuccessful_source_tasks_do_not_create_bundles(AgentTaskStatus status)
    {
        using var workspace = new TempDir();
        WriteDocs(workspace.Path, "01-requirements.md");
        var task = NewTask(workspace.Path, AgentTaskRole.Docs, WorkspaceMode.Shared);
        task.Status = status;

        await CreateService().TryBuildAsync(task,
            "`docs/features/001-kalshi-ref-data-downloader/01-requirements.md`",
            db: null, CancellationToken.None);

        task.DeliverableBundleDir.ShouldBeNull();
        task.DeliverableFileCount.ShouldBe(0);
        Directory.Exists(Path.Combine(workspace.Path, ".antiphon", "deliverables")).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2137_Ref_only_bundle_checks_ignore_after_enclosing_repository_appears(bool ignored)
    {
        using var anchor = new RefOnlyPersistentRoot();
        using var identity = new TempDir();
        var storage = Directory.CreateDirectory(Path.Combine(anchor.Path, "bundles")).FullName;
        var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider());
        var service = new DeliverableBundleService(git, Options.Create(new DeliverablesSettings { StorageRoot = storage }),
            NullLogger<DeliverableBundleService>.Instance);
        var task = NewTask(identity.Path, AgentTaskRole.Docs, WorkspaceMode.Worktree);
        task.DesktopWorkspaceKind = DesktopWorkspaceKind.RefOnly;

        (await git.GetRepoToplevelAsync(storage, CancellationToken.None)).ShouldBeNull();
        var init = await ScratchGitRepo.GitInAsync(anchor.Path, "init", "-b", "main");
        init.Ok.ShouldBeTrue(init.StdErr);
        if (ignored) await File.WriteAllTextAsync(Path.Combine(anchor.Path, ".gitignore"), "/bundles/\n");
        (await git.GetRepoToplevelAsync(storage, CancellationToken.None)).ShouldBeNull("the discovery miss is still live");

        await service.TryBuildAsync(task, "Wrote `docs/design.md`.", db: null, CancellationToken.None);

        if (ignored)
        {
            var bundle = task.DeliverableBundleDir.ShouldNotBeNull();
            File.Exists(Path.Combine(bundle, DeliverableBundleService.SourceManifestName)).ShouldBeTrue();
        }
        else
        {
            task.DeliverableBundleDir.ShouldBeNull("the new enclosing repository does not ignore this bundle");
            Directory.EnumerateFileSystemEntries(storage).ShouldBeEmpty();
        }
    }

    [Test]
    public async Task C2137_Checkout_bundle_preserves_tracked_output_after_an_enclosing_init()
    {
        using var workspace = new TempDir();
        var checkout = Directory.CreateDirectory(Path.Combine(workspace.Path, "checkout")).FullName;
        WriteDocs(checkout, "01-requirements.md");
        var task = NewTask(checkout, AgentTaskRole.Docs, WorkspaceMode.Worktree);
        var bundle = Directory.CreateDirectory(Path.Combine(checkout, ".antiphon", "deliverables",
            DelegationReportFormatter.Short(task.Id))).FullName;
        var output = Path.Combine(bundle, "01-requirements.md");
        var indexedOutput = OperatingSystem.IsWindows()
            ? Path.Combine(bundle, "01-REQUIREMENTS.md") : output;
        await File.WriteAllTextAsync(indexedOutput, "tracked output");
        File.Exists(output).ShouldBeTrue("the generated name reaches the indexed file on this filesystem");

        var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, timeProvider: new FakeTimeProvider());
        var service = new DeliverableBundleService(git, Options.Create(new DeliverablesSettings()),
            NullLogger<DeliverableBundleService>.Instance);
        (await git.GetRepoToplevelAsync(bundle, CancellationToken.None)).ShouldBeNull();
        (await ScratchGitRepo.GitInAsync(workspace.Path, "init", "-b", "main")).Ok.ShouldBeTrue();
        await File.WriteAllTextAsync(Path.Combine(workspace.Path, ".gitignore"), "/checkout/.antiphon/\n");
        (await ScratchGitRepo.GitInAsync(workspace.Path, "add", "-f", "--",
            Path.GetRelativePath(workspace.Path, indexedOutput))).Ok.ShouldBeTrue();
        (await git.GetRepoToplevelAsync(bundle, CancellationToken.None)).ShouldBeNull("the cached miss is still live");

        const string report = "Wrote `docs/features/001-kalshi-ref-data-downloader/01-requirements.md`.";
        await service.TryBuildAsync(task, report, db: null, CancellationToken.None);

        (await File.ReadAllTextAsync(output)).ShouldBe("tracked output");
        task.DeliverableBundleDir.ShouldBeNull();
        File.Exists(Path.Combine(bundle, DeliverableBundleService.SourceManifestName)).ShouldBeFalse();

        (await ScratchGitRepo.GitInAsync(workspace.Path, "rm", "--cached", "-f", "--",
            Path.GetRelativePath(workspace.Path, indexedOutput))).Ok.ShouldBeTrue();
        await service.TryBuildAsync(task, report, db: null, CancellationToken.None);
        task.DeliverableBundleDir.ShouldBe(bundle);
        (await File.ReadAllTextAsync(output)).ShouldBe("# 01-requirements.md\n");
    }

    private static DeliverableBundleService CreateService(DeliverablesSettings? settings = null)
    {
        settings ??= new DeliverablesSettings();
        var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance);
        return new DeliverableBundleService(
            git, Options.Create(settings),
            NullLogger<DeliverableBundleService>.Instance);
    }

    private static AgentTask NewTask(string dir, AgentTaskRole role, WorkspaceMode workspace) => new()
    {
        Id = Guid.NewGuid(),
        Title = "Docs task",
        Goal = "Write the spec.",
        Role = role,
        Status = AgentTaskStatus.Succeeded,
        Workspace = workspace,
        WorkingDirectory = dir,
        RepoPath = dir,
        WorktreePath = workspace == WorkspaceMode.Worktree ? dir : null,
    };

    private static void WriteDocs(string root, params string[] names)
    {
        var dir = Path.Combine(root, "docs", "features", "001-kalshi-ref-data-downloader");
        Directory.CreateDirectory(dir);
        foreach (var name in names)
            File.WriteAllText(Path.Combine(dir, name), $"# {name}\n");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-bundle").FullName;
        public void Dispose() => GitFixtureCleanup.Delete(Path);
    }

    private sealed class GitRepo : IDisposable
    {
        public string Path { get; }
        private GitRepo(string path) => Path = path;

        public static async Task<GitRepo> CreateAsync()
        {
            try
            {
                var probe = Process.Start(new ProcessStartInfo
                {
                    FileName = "git",
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                if (probe is not null)
                    await probe.WaitForExitAsync();
            }
            catch (Exception ex)
            {
                throw new SkipTestException($"git is required for deliverable bundle tests: {ex.Message}");
            }

            var path = Directory.CreateTempSubdirectory("antiphon-bundle-git").FullName;
            var repo = new GitRepo(path);
            await repo.RunAsync("init");
            await File.AppendAllTextAsync(System.IO.Path.Combine(path, ".git", "info", "exclude"), "\n/.antiphon/\n");
            await repo.RunAsync("config", "user.email", "test@antiphon.dev");
            await repo.RunAsync("config", "user.name", "Antiphon Test");
            await File.WriteAllTextAsync(System.IO.Path.Combine(path, "README.md"), "# repo");
            await repo.RunAsync("add", "README.md");
            await repo.RunAsync("commit", "-m", "init");
            return repo;
        }

        public Task<string> HeadAsync() => RunAsync("rev-parse", "HEAD");

        public async Task<string> RunAsync(params string[] args)
        {
            var start = new ProcessStartInfo
            {
                FileName = "git",
                WorkingDirectory = Path,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("git failed to start");
            var stdout = await process.StandardOutput.ReadToEndAsync();
            var stderr = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {stderr}");
            return stdout.Trim();
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (Exception) { }
        }
    }
}
