using System.Diagnostics;
using Antiphon.RepoCommands;
using Antiphon.Tests.TestHelpers;
using LibGit2Sharp;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.RepoCommands;

/// <summary>
/// GitHub #257: the executor the server and runners share, on a real scratch git repo. The definition is read from the checkout at
/// the named commit (not its current head), the command runs in a scratch worktree at that commit which is removed afterwards, its
/// last stdout line is read as the report, and a command for another machine is refused before anything runs. Only git runs.
/// </summary>
[Category("Integration")]
[Timeout(60_000)]
public sealed class RepoCommandExecutorTests
{
    private const string OtherOs = "macos";

    [Test]
    [Arguments("config --local --bool --get core.longpaths")]
    [Arguments("config --local core.longpaths true")]
    [Arguments("cat-file -e HEAD^{commit}")]
    [Arguments("fetch --quiet origin abc1234")]
    [Arguments("fetch --quiet origin")]
    [Arguments("show abc1234:.antiphon/commands.yaml")]
    [Arguments("worktree add --detach --quiet scratch abc1234")]
    [Arguments("worktree remove --force scratch")]
    [Arguments("worktree prune")]
    public void Git_enables_long_paths_before_the_subcommand(string command)
    {
        var args = command.Split(' ');
        var argv = RepoCommandExecutor.GitStartInfo("commands checkout", args).ArgumentList;

        argv.Take(2).ShouldBe(["-c", "core.longpaths=true"]);
        argv.TakeLast(args.Length).ShouldBe(args);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task A_command_runs_at_the_named_commit_in_a_scratch_worktree_and_its_report_is_read(CancellationToken ct)
    {
        await using var repo = await ScratchRepo.CreateAsync(ct);
        var first = await repo.CommitAsync($$"""
            commands:
              report:
                run: [git, log, -1, '--format={"status":"changed","summary":"at %H"}']
              fails:
                run: [git, log, --not-an-option]
            """, ct);
        await repo.CommitAsync("commands: {}\n", ct);

        using (var checkout = new Repository(repo.Checkout))
            checkout.Config.Get<bool>("core.longpaths", ConfigurationLevel.Local).ShouldBeNull();
        var run = await RepoCommandExecutor.RunAsync(repo.Job(first, "report"), ct);
        run.Error.ShouldBeNull();
        using (var checkout = new Repository(repo.Checkout))
            checkout.Config.Get<bool>("core.longpaths", ConfigurationLevel.Local).ShouldNotBeNull().Value.ShouldBeTrue();
        (run.ExitCode, run.Verdict).ShouldBe((0, RepoCommandReport.Changed));
        run.Report.ShouldNotBeNull().Summary.ShouldBe($"at {first}", "it ran in a worktree at the named commit, not the checkout's head");
        run.Display.ShouldStartWith("git log -1");
        Directory.EnumerateFileSystemEntries(repo.Scratch).ShouldBeEmpty("the scratch worktree is removed");
        (await repo.GitAsync(ct, "worktree", "list", "--porcelain")).Split('\n').Count(l => l.StartsWith("worktree ")).ShouldBe(1);

        var failed = await RepoCommandExecutor.RunAsync(repo.Job(first, "fails"), ct);
        failed.ExitCode.ShouldNotBe(0);
        failed.Verdict.ShouldBe(RepoCommandReport.Failed);
        failed.LogTail.ShouldContain("not-an-option");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Undeclared_other_machine_and_missing_commit_are_refused_before_anything_runs(CancellationToken ct)
    {
        await using var repo = await ScratchRepo.CreateAsync(ct);
        var sha = await repo.CommitAsync($$"""
            commands:
              elsewhere:
                run: [git, status]
                os: {{(RepoCommandPlatform.Current == OtherOs ? "windows" : OtherOs)}}
              needs-herdr:
                run: [git, status]
                needs: [herdr]
            """, ct);

        (await RepoCommandExecutor.RunAsync(repo.Job(sha, "deploy"), ct)).Error!.ShouldContain("'deploy' is not declared");
        (await RepoCommandExecutor.RunAsync(repo.Job(sha, "elsewhere"), ct)).Error!.ShouldContain("Nothing ran.");
        (await RepoCommandExecutor.RunAsync(repo.Job(sha, "needs-herdr"), ct)).Error!.ShouldContain("needs herdr");
        using (var checkout = new Repository(repo.Checkout))
            checkout.Config.Set("core.longpaths", false, ConfigurationLevel.Local);
        (await RepoCommandExecutor.RunAsync(repo.Job(sha, "needs-herdr") with { Tags = ["herdr"] }, ct)).Error.ShouldBeNull();
        using (var checkout = new Repository(repo.Checkout))
            checkout.Config.Get<bool>("core.longpaths", ConfigurationLevel.Local).ShouldNotBeNull().Value.ShouldBeTrue();
        (await RepoCommandExecutor.RunAsync(repo.Job(new string('d', 40), "needs-herdr"), ct)).Error!.ShouldContain("does not have commit dddddddddd");
        (await RepoCommandExecutor.RunAsync(repo.Job("main", "needs-herdr"), ct)).Error!.ShouldContain("is not a commit SHA");
        (Directory.Exists(repo.Scratch) ? Directory.EnumerateFileSystemEntries(repo.Scratch).Count() : 0).ShouldBe(0, "no worktree is left behind");
    }

    private sealed class ScratchRepo : IAsyncDisposable
    {
        private ScratchRepo(string root)
        {
            Root = root;
            Checkout = Path.Combine(root, "checkout");
            Scratch = Path.Combine(root, "scratch");
        }

        public string Root { get; }
        public string Checkout { get; }
        public string Scratch { get; }

        public static async Task<ScratchRepo> CreateAsync(CancellationToken ct)
        {
            var repo = new ScratchRepo(Path.Combine(Path.GetTempPath(), "antiphon-repo-commands-" + Guid.NewGuid().ToString("N")[..12]));
            Directory.CreateDirectory(repo.Checkout);
            await repo.GitAsync(ct, "init", "-q", "-b", "main");
            await repo.GitAsync(ct, "config", "user.email", "test@example.test");
            await repo.GitAsync(ct, "config", "user.name", "test");
            await repo.GitAsync(ct, "config", "commit.gpgsign", "false");
            return repo;
        }

        public RepoCommandJob Job(string sha, string name) =>
            new("acme/tools", sha, name, "server", Checkout, Scratch, []);

        public async Task<string> CommitAsync(string commandsYaml, CancellationToken ct)
        {
            var path = Path.Combine(Checkout, ".antiphon", "commands.yaml");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, commandsYaml.ReplaceLineEndings("\n"), ct);
            await GitAsync(ct, "add", "-A");
            await GitAsync(ct, "commit", "-q", "-m", "commands");
            return (await GitAsync(ct, "rev-parse", "HEAD")).Trim();
        }

        public async Task<string> GitAsync(CancellationToken ct, params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = Checkout, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            process.ExitCode.ShouldBe(0, $"git {string.Join(' ', args)}: {await error}");
            return await output;
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
                // Best effort: a scratch folder under temp.
            }
            catch (UnauthorizedAccessException)
            {
                // Best effort.
            }

            return ValueTask.CompletedTask;
        }
    }
}
