using System.Security.Cryptography;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1446 V-6 (S4a): evidence-class ignored files are copied under
/// <c>&lt;root&gt;/&lt;task:N&gt;/&lt;attempt:N&gt;/&lt;relative&gt;</c> with a matching SHA-256; a budget or
/// conflict refusal names its reason and leaves the source untouched. Temp directories, no database.
/// </summary>
[Category("Unit")]
public sealed class FileSystemEvidenceRetentionTests
{
    [Test]
    public async Task C1446_copies_and_verifies()
    {
        using var temp = new TempTree();
        var tree = temp.Dir("tree");
        var load = Write(tree, ".antiphon/c820-s3-final/load.jsonl", RandomBytes(4096));
        var report = Write(tree, ".antiphon/task-ab12cd34.md", "# report\n"u8.ToArray());
        var root = Path.Combine(temp.Path, "retained");
        var task = Task();
        var attempt = Guid.NewGuid();

        var result = await Build(new WorktreeCleanupSettings { RetainedEvidenceRoot = root })
            .RetainAsync(task, tree, [".antiphon/c820-s3-final/load.jsonl", ".antiphon/task-ab12cd34.md"], attempt, CancellationToken.None);

        result.Reason.ShouldBeNull();
        var expectedRoot = Path.Combine(root, task.Id.ToString("N"), attempt.ToString("N"));
        result.Root.ShouldBe(expectedRoot);
        result.Files.Select(f => f.Relative).ToArray().ShouldBe([".antiphon/c820-s3-final/load.jsonl", ".antiphon/task-ab12cd34.md"]);
        foreach (var file in result.Files)
        {
            var source = Path.Combine(tree, file.Relative.Replace('/', Path.DirectorySeparatorChar));
            file.RetainedPath.ShouldBe(Path.Combine(expectedRoot, file.Relative.Replace('/', Path.DirectorySeparatorChar)));
            var sourceBytes = await File.ReadAllBytesAsync(source);
            (await File.ReadAllBytesAsync(file.RetainedPath)).ShouldBe(sourceBytes, file.Relative);
            file.Bytes.ShouldBe(sourceBytes.LongLength);
            file.Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(sourceBytes)), file.Relative);
        }
        // A copy, never a move: the gate's second reading requires the evidence set unchanged.
        File.Exists(load).ShouldBeTrue();
        File.Exists(report).ShouldBeTrue();
    }

    [Test]
    [Arguments("bytes")]
    [Arguments("files")]
    [Arguments("conflict")]
    public async Task C1446_refusals(string kind)
    {
        using var temp = new TempTree();
        var tree = temp.Dir("tree");
        var first = RandomBytes(64);
        var second = RandomBytes(64);
        Write(tree, ".antiphon/a/one.jsonl", first);
        Write(tree, ".antiphon/a/two.jsonl", second);
        var root = Path.Combine(temp.Path, "retained");
        var settings = new WorktreeCleanupSettings { RetainedEvidenceRoot = root };
        var task = Task();
        var attempt = Guid.NewGuid();
        var destinationRoot = Path.Combine(root, task.Id.ToString("N"), attempt.ToString("N"));
        var conflicting = RandomBytes(64);
        string expected;
        switch (kind)
        {
            case "bytes":
                settings.MaxRetainedEvidenceBytes = 100; // two 64-byte files
                expected = "evidence_retention_budget_bytes";
                break;
            case "files":
                settings.MaxRetainedEvidenceFiles = 1;
                expected = "evidence_retention_budget_files";
                break;
            default:
                Write(destinationRoot, ".antiphon/a/one.jsonl", conflicting);
                expected = "evidence_retention_conflict";
                break;
        }

        var result = await Build(settings)
            .RetainAsync(task, tree, [".antiphon/a/one.jsonl", ".antiphon/a/two.jsonl"], attempt, CancellationToken.None);

        result.Reason.ShouldBe(expected);
        result.Files.ShouldBeEmpty();
        result.Root.ShouldBeNull();
        (await File.ReadAllBytesAsync(Path.Combine(tree, ".antiphon", "a", "one.jsonl"))).ShouldBe(first, "source untouched");
        (await File.ReadAllBytesAsync(Path.Combine(tree, ".antiphon", "a", "two.jsonl"))).ShouldBe(second, "source untouched");
        if (kind == "conflict")
            (await File.ReadAllBytesAsync(Path.Combine(destinationRoot, ".antiphon", "a", "one.jsonl"))).ShouldBe(conflicting, "the existing copy is never overwritten");
        else
            Directory.Exists(destinationRoot).ShouldBeFalse("a budget refusal copies nothing");
    }

    [Test]
    public async Task C1468_verify_failed_removes_the_half_copy_and_a_later_retain_succeeds()
    {
        using var temp = new TempTree();
        var tree = temp.Dir("tree");
        var bytes = RandomBytes(128);
        Write(tree, ".antiphon/a/one.jsonl", bytes);
        var root = Path.Combine(temp.Path, "retained");
        var task = Task();
        var attempt = Guid.NewGuid();
        var destination = Path.Combine(root, task.Id.ToString("N"), attempt.ToString("N"), ".antiphon", "a", "one.jsonl");
        var broken = Build(new WorktreeCleanupSettings { RetainedEvidenceRoot = root },
            destinationDigest: (staged, _) =>
            {
                Path.GetDirectoryName(staged).ShouldBe(Path.GetDirectoryName(destination));
                File.Exists(destination).ShouldBeFalse("unverified bytes must never appear at the final path");
                File.ReadAllBytes(staged).ShouldBe(bytes);
                return System.Threading.Tasks.Task.FromResult("00");
            });

        var failed = await broken.RetainAsync(task, tree, [".antiphon/a/one.jsonl"], attempt, CancellationToken.None);

        failed.Reason.ShouldBe("evidence_retention_verify_failed");
        failed.Root.ShouldBeNull();
        failed.Files.ShouldBeEmpty();
        Directory.GetFiles(Path.GetDirectoryName(destination)!).ShouldBeEmpty();
        File.Exists(destination).ShouldBeFalse("the half copy is removed so the next retain is not a conflict");
        (await File.ReadAllBytesAsync(Path.Combine(tree, ".antiphon", "a", "one.jsonl"))).ShouldBe(bytes);

        var recovered = await Build(new WorktreeCleanupSettings { RetainedEvidenceRoot = root })
            .RetainAsync(task, tree, [".antiphon/a/one.jsonl"], attempt, CancellationToken.None);
        recovered.Reason.ShouldBeNull();
        (await File.ReadAllBytesAsync(destination)).ShouldBe(bytes);
    }

    [Test]
    [Arguments("prefix")]
    [Arguments("different")]
    [Arguments("empty")]
    [Arguments("longer")]
    public async Task C1468_retry_recognises_only_a_nonempty_exact_prefix(string previous)
    {
        using var temp = new TempTree();
        var tree = temp.Dir("tree");
        var root = Path.Combine(temp.Path, "retained");
        var task = Task();
        var attempt = Guid.NewGuid();
        var bytes = RandomBytes(128);
        const string relative = ".antiphon/a/one.jsonl";
        var source = Write(tree, relative, bytes);
        var partial = previous == "empty" ? Array.Empty<byte>() : bytes[..64];
        if (previous == "different") partial[^1] ^= 1;
        if (previous == "longer") partial = [.. bytes, 1];
        var destination = Write(Path.Combine(root, task.Id.ToString("N"), attempt.ToString("N")), relative, partial);
        var retention = Build(new WorktreeCleanupSettings { RetainedEvidenceRoot = root });
        var result = await retention.RetainAsync(task, tree, [relative], attempt, CancellationToken.None);

        File.ReadAllBytes(source).ShouldBe(bytes);
        if (previous != "prefix")
        {
            result.Reason.ShouldBe("evidence_retention_conflict");
            File.ReadAllBytes(destination).ShouldBe(partial);
            return;
        }

        result.Reason.ShouldBeNull();
        File.ReadAllBytes(destination).ShouldBe(bytes);
        result.Files.Single().Sha256.ShouldBe(Convert.ToHexStringLower(SHA256.HashData(bytes)));
        var retry = await retention.RetainAsync(task, tree, [relative], attempt, CancellationToken.None);
        retry.Files.Single().ShouldBe(result.Files.Single());
    }

    [Test]
    [Arguments("other")]
    [Arguments("slot")]
    [Arguments("linked")]
    [Arguments("case")]
    [Arguments("default")]
    [Arguments("blank")]
    public async Task C1468_root_respects_managed_worktrees_and_platform_case(string kind)
    {
        using var temp = new TempTree();
        var tree = temp.Dir("tree");
        var other = temp.Dir("card-task-cd123456");
        var linked = temp.Dir("linked");
        Write(linked, ".git", "gitdir: elsewhere"u8.ToArray());
        var git = new GitSettings { WorktreeBasePath = temp.Path };
        var root = kind switch
        {
            "other" => Path.Combine(tree, "..", Path.GetFileName(other), "kept"),
            "slot" => Path.Combine(temp.Dir("ws-12-d3"), "kept"),
            "linked" => Path.Combine(linked, "kept"),
            "case" => Path.Combine(temp.Path, Path.GetFileName(tree).ToUpperInvariant(), "kept"),
            "blank" => " ",
            _ => null,
        };
        const string relative = ".antiphon/file";
        Write(tree, relative, RandomBytes(32));
        var result = await Build(new WorktreeCleanupSettings { RetainedEvidenceRoot = root }, git)
            .RetainAsync(Task(), tree, [relative], Guid.NewGuid(), CancellationToken.None);

        if (kind is "other" or "slot" or "linked" || (kind == "case" && OperatingSystem.IsWindows()))
        {
            result.Reason.ShouldBe("evidence_retention_root_inside_worktree");
            Directory.Exists(root).ShouldBeFalse();
        }
        else
        {
            result.Reason.ShouldBeNull();
            var expected = kind == "case" ? root! : Path.Combine(temp.Path, ".retained");
            result.Files.Single().RetainedPath.ShouldStartWith(expected + Path.DirectorySeparatorChar);
        }
    }

    [Test]
    [Arguments("empty")]
    [Arguments("relative")]
    [Arguments("drive-relative")]
    [Arguments("inside")]
    public async Task C1468_retained_root_is_refused_before_any_copy(string kind)
    {
        using var temp = new TempTree();
        var tree = temp.Dir("tree");
        var bytes = RandomBytes(32);
        Write(tree, ".antiphon/a/one.jsonl", bytes);
        WorktreeCleanupSettings settings;
        GitSettings git = new();
        string? stray = null;
        switch (kind)
        {
            case "empty":
                settings = new WorktreeCleanupSettings { RetainedEvidenceRoot = "  " };
                git = new GitSettings { WorktreeBasePath = "" };
                break;
            case "relative":
            case "drive-relative":
                stray = "c1468-rel-" + Guid.NewGuid().ToString("N");
                if (kind == "drive-relative") stray = "C:" + stray;
                settings = new WorktreeCleanupSettings { RetainedEvidenceRoot = stray };
                break;
            default:
                settings = new WorktreeCleanupSettings { RetainedEvidenceRoot = Path.Combine(tree, "kept") };
                break;
        }

        try
        {
            var result = await Build(settings, git)
                .RetainAsync(Task(), tree, [".antiphon/a/one.jsonl"], Guid.NewGuid(), CancellationToken.None);
            result.Reason.ShouldBe(kind switch
            {
                "empty" => "evidence_retention_root_empty",
                "relative" or "drive-relative" => "evidence_retention_root_relative",
                _ => "evidence_retention_root_inside_worktree",
            });
            result.Files.ShouldBeEmpty();
            (await File.ReadAllBytesAsync(Path.Combine(tree, ".antiphon", "a", "one.jsonl"))).ShouldBe(bytes);
            if (kind == "inside")
                Directory.Exists(Path.Combine(tree, "kept")).ShouldBeFalse();
            if (stray is not null)
                Directory.Exists(Path.Combine(Directory.GetCurrentDirectory(), stray)).ShouldBeFalse();
        }
        finally
        {
            if (stray is not null)
            {
                var created = Path.Combine(Directory.GetCurrentDirectory(), stray);
                if (Directory.Exists(created))
                    Directory.Delete(created, recursive: true);
            }
        }
    }

    private static FileSystemEvidenceRetention Build(WorktreeCleanupSettings settings, GitSettings? git = null,
        Func<string, CancellationToken, System.Threading.Tasks.Task<string>>? destinationDigest = null) =>
        new(Options.Create(settings), Options.Create(git ?? new GitSettings()), NullLogger<FileSystemEvidenceRetention>.Instance,
            destinationDigest);

    private static AgentTask Task() => new()
    {
        Id = Guid.NewGuid(), Title = "C1446", Goal = "C1446", Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Code,
        Workspace = WorkspaceMode.Worktree, WorkingDirectory = "/tree", Status = AgentTaskStatus.Succeeded,
        ReplyTo = AgentTaskReplyTo.None, CreatedAt = DateTime.UtcNow,
    };

    private static byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static string Write(string root, string relative, byte[] bytes)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private sealed class TempTree : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("c1446-retention-").FullName;

        public string Dir(string name)
        {
            var path = System.IO.Path.Combine(Path, name);
            Directory.CreateDirectory(path);
            return path;
        }

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
