using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class LandClientLintTests
{
    // Keep the real pins, verifier, verification window and scratch remote. Only the build and npm children are fakes.
    [Test]
    [Arguments("lint-red")]
    [Arguments("lint-green")]
    [Arguments("unrelated")]
    [Arguments("offline")]
    public async Task Publication_depends_on_the_candidate_lint(string outcome)
    {
        var phases = new List<string>();
        var directories = new List<string>();
        var verifier = new LandingVerifier(artifacts: new() { SdkIdentity = "fixture" })
        {
            RunProcess = (cwd, observer, token, file, args) =>
            {
                var phase = file == "dotnet" ? "build" : args.Contains("lint") ? "lint" : "install";
                phases.Add(phase);
                if (phase != "build")
                {
                    directories.Add(cwd);
                    token.CanBeCanceled.ShouldBeTrue();
                    observer.ShouldNotBeNull();
                }
                var error = (phase, outcome) switch
                {
                    ("install", "offline") => "npm error code ENETUNREACH",
                    ("lint", "lint-red") => "unused variable",
                    _ => "",
                };
                return Task.FromResult(new AgentTaskLandService.ProcessResult(error == "", "", error)
                    { ExitCode = error == "" ? 0 : 1 });
            },
        };
        await using var h = new LandingSafetyHarness();
        h.ConfigureServices = services => services.AddSingleton<ILandingVerifier>(verifier);
        await h.InitializeAsync();
        var f = h.Fixture;
        Directory.CreateDirectory(Path.Combine(f.Source, "client"));
        var name = outcome == "unrelated" ? "theme.css" : "worker.js";
        await File.WriteAllTextAsync(Path.Combine(f.Source, "client", name), "candidate");
        await f.RequiredAsync(f.Source, "add", ".");
        await f.RequiredAsync(f.Source, "commit", "-m", "candidate change");
        // An input already on the target must not select lint for the unrelated candidate.
        var before = outcome == "unrelated"
            ? await f.PushIndependentAsync("target", "client/other.js", "target") : f.SeedSha;
        f.Git.Trace.Clear();
        await h.RequestAsync();
        await h.RunQueuedAsync();

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        var publishes = outcome is "lint-green" or "unrelated";
        op.Publication.ShouldBe(publishes ? LandPublicationOutcome.Landed : LandPublicationOutcome.Refused, op.LastReason);
        op.VerificationPassed.ShouldBe(publishes);
        if (!publishes) f.Git.Trace.ShouldNotContain(a => a[0] == "push");
        (await f.RequiredAsync(f.Remote, "rev-parse", f.TargetRef)).Trim().ShouldBe(publishes ? op.RebasedSourceSha : before);
        phases.ShouldBe(outcome switch
        {
            "unrelated" => new[] { "build" },
            "offline" => ["build", "install"],
            _ => ["build", "install", "lint"],
        });
        foreach (var directory in directories) directory.ShouldBe(Path.Combine(op.LandWorktreePath!, "client"));
        if (publishes) return;
        await using var db = h.CreateContext();
        var verify = await db.StageOutcomes.SingleAsync(o => o.SubjectTaskId == f.TaskId && o.Stage == OrchestrationStage.Verify);
        if (outcome == "offline")
        {
            op.LastReason.ShouldBe("client_lint_infrastructure");
            verify.Outcome.ShouldBe(StageOutcomeKind.Failed);
        }
        else
        {
            op.LastReason.ShouldBe("verification_failed");
            op.VerificationFailureStep.ShouldBe("client-lint");
            op.VerificationFailureOutput.ShouldNotBeNull().ShouldContain("unused variable");
            verify.Outcome.ShouldBe(StageOutcomeKind.Found);
        }
    }
}

[Category("Unit")]
public sealed class LandClientLintSelectionTests
{
    [Test]
    [Arguments("client/src/file.ts", true)]
    [Arguments("client/src/View.tsx", true)]
    [Arguments("client/public/sw.js", true)]
    [Arguments("client/scripts/serve.mjs", true)]
    [Arguments("client/postcss.config.cjs", true)]
    [Arguments("client/eslint.config.js", true)]
    [Arguments("client/eslint.config.mts", true)]
    [Arguments("client/package.json", true)]
    [Arguments("client/package-lock.json", true)]
    [Arguments("client/src/theme.css", false)]
    [Arguments("outside/client/app.js", false)]
    [Arguments("server/package.json", false)]
    public async Task Selects_each_input_independently(string path, bool expected)
    {
        (await DecideAsync(Row(path))).LintClient.ShouldBe(expected);
    }

    [Test]
    [Arguments("client/old.js", "other.txt", "refs/heads/master", null, false)]
    [Arguments("other.txt", "client/new.ts", "refs/heads/master", "/*/*/Selected/*", false)]
    [Arguments("other.txt", "client/new.ts", "refs/heads/master", null, true)]
    [Arguments("other.txt", "client/new.ts", "refs/heads/rc/fixture", null, false)]
    public async Task Both_rename_paths_count_after_other_changes_even_when_build_is_required(
        string oldPath, string newPath, string target, string? filter, bool force)
    {
        var raw = Row("app.cs") + Row(oldPath + "\0" + newPath, "R100");
        (await DecideAsync(raw, target, filter, force)).LintClient.ShouldBeTrue();
    }

    [Test]
    public async Task A_truncated_diff_cannot_clear_the_gate() =>
        (await DecideAsync(Row("app.cs") + Row("client/main.js")[..^1])).LintClient.ShouldBeNull();

    private static string Row(string path, string status = "M") =>
        $":100644 100644 {new string('1', 40)} {new string('2', 40)} {status}\0{path}\0";

    private static Task<LandVerificationPolicy.Decision> DecideAsync(string raw, string target = "refs/heads/master",
        string? filter = null, bool force = false) =>
        new LandVerificationPolicy(new Diff(raw)).DecideAsync("repo", target, new string('a', 40),
            new string('b', 40), filter, force, CancellationToken.None);

    private sealed class Diff(string raw) : LandingGit
    {
        public override Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
            => Task.FromResult(new LandingGitResult(0, raw, ""));
    }
}
