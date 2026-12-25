using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Abf;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2424 (GitHub #81 point 4): a <c>kind: command</c> node over a fake runner, checkout and process. The flags start
/// nothing, stdout becomes findings (SARIF on the diff and capped, one findings object, JSON lines), failures continue without
/// findings, collate reads a succeeded node only, and the checkout and <c>{headSha}</c> are the iteration's pinned head.
/// No process starts here; the child contract is <c>ScriptReviewExtensionBackendTests</c>.
/// </summary>
[Category("Unit")]
[Timeout(5_000)] // Provisional CARD-1563 exception: proxy p95 0.40 s; ceil(2 * p95) would sit inside server2 scheduling stalls.
public sealed class ReviewCommandNodeTests
{
    private const string Executable = "/usr/bin/analyzer";
    private static readonly string PinnedHead = new('a', 40);
    private static readonly string LiveHead = new('b', 40);
    private static readonly string BaseSha = new('c', 40);

    /// <summary>One changed file whose right side has <c>src/a.cs:3</c> as an added line.</summary>
    private const string Diff = """
        diff --git a/src/a.cs b/src/a.cs
        --- a/src/a.cs
        +++ b/src/a.cs
        @@ -1,3 +1,3 @@
         line one
         line two
        -old three
        +new three

        """;

    [Test]
    public async Task Disabled_flags_start_no_process()
    {
        // Arm A: the command flag off refuses before the runner.
        var runner = new FakeRunner();
        var a = await RunStepAsync(new ReviewCommandSettings { CommandNodesEnabled = false }, runner: runner);
        a.Kind.ShouldBe(NodeResultKind.Failed);
        a.Summary.ShouldContain("command-nodes-disabled");
        a.Output.ShouldBeNull();
        runner.Calls.ShouldBeEmpty("command flag off calls no runner");

        // Arm B: the command flag on, the real runner with no script backend: no checkout.
        var checkout = new FakeCheckout();
        var on = new ReviewCommandSettings { CommandNodesEnabled = true };
        var b = await RunStepAsync(on, runner: Runner(checkout, on, process: null));
        b.Kind.ShouldBe(NodeResultKind.Failed);
        b.Summary.ShouldContain("script-extensions-disabled");
        b.Output.ShouldBeNull();
        checkout.Adds.ShouldBeEmpty("no script backend means no checkout");

        // Arm C (reachability control): both flags on, sandbox, a registered process: one checkout and one start.
        var enabledCheckout = new FakeCheckout();
        var process = new FakeProcess(new ReviewCommandResult("ok", """{"version":"2.1.0","runs":[]}""", 0, "linux-bubblewrap"));
        var c = await RunStepAsync(on, runner: Runner(enabledCheckout, on, process));
        c.Kind.ShouldBe(NodeResultKind.Succeeded, c.Summary);
        enabledCheckout.Adds.Count.ShouldBe(1);
        process.Calls.Count.ShouldBe(1);
        process.Calls[0].Isolation.ShouldBe("sandbox");
    }

    [Test]
    public async Task Sarif_findings_and_jsonl_stdout_become_findings()
    {
        var on = new ReviewCommandSettings { CommandNodesEnabled = true };

        // SARIF: one result on the changed line and one on an unchanged line (off the diff, runs first).
        var offDiff = await RunStepAsync(on, output: "sarif", runner: Ok(Sarif(("src/a.cs", 3), ("src/a.cs", 40))));
        offDiff.Kind.ShouldBe(NodeResultKind.Succeeded, offDiff.Summary);
        var sarif = offDiff.Output.ShouldBeOfType<ReviewerOutput>();
        sarif.Findings.Count.ShouldBe(1);
        sarif.Findings[0].File.ShouldBe("src/a.cs");
        sarif.Findings[0].Lines.ShouldNotBeNull().Start.ShouldBe(3);
        offDiff.Summary.ShouldContain("1 off the diff");

        // SARIF: 21 results on changed lines keep MaxFindings (20) and count one over the cap.
        var capped = await RunStepAsync(on, output: "sarif",
            runner: Ok(Sarif(Enumerable.Repeat(("src/a.cs", 3), 21).ToArray())));
        capped.Kind.ShouldBe(NodeResultKind.Succeeded, capped.Summary);
        capped.Output.ShouldBeOfType<ReviewerOutput>().Findings.Count.ShouldBe(20);
        capped.Summary.ShouldContain("1 over the cap of 20");

        // findings: one valid object.
        var findings = await RunStepAsync(on, output: "findings", runner: Ok("""
            {"findings":[{"severity":"major","file":"src/a.cs","line":3,"message":"Null dereference.","ruleId":"CA1001"}]}
            """));
        findings.Kind.ShouldBe(NodeResultKind.Succeeded, findings.Summary);
        var one = findings.Output.ShouldBeOfType<ReviewerOutput>().Findings.ShouldHaveSingleItem();
        one.Check.ShouldBe("CA1001");
        one.Severity.ShouldBe("major");

        // jsonl: one valid line.
        var jsonl = await RunStepAsync(on, output: "jsonl", runner: Ok("""
            {"severity":"minor","file":"src/a.cs","line":3,"message":"Unused value.","ruleId":"IDE0059"}

            """));
        jsonl.Kind.ShouldBe(NodeResultKind.Succeeded, jsonl.Summary);
        jsonl.Output.ShouldBeOfType<ReviewerOutput>().Findings.ShouldHaveSingleItem().Check.ShouldBe("IDE0059");

        // 33 findings, one bad line among good ones, and a body that is not SARIF store nothing.
        var finding = """{"severity":"minor","file":"src/a.cs","line":3,"message":"m","ruleId":"R1"}""";
        var tooMany = "{\"findings\":[" + string.Join(",", Enumerable.Repeat(finding, 33)) + "]}";
        var badLine = finding + "\n" + """{"file":""" + "\n";
        foreach (var (output, stdout, name) in new[]
        {
            ("findings", tooMany, "33 findings"),
            ("jsonl", badLine, "one bad line"),
            ("sarif", "not json", "not SARIF"),
        })
        {
            var result = await RunStepAsync(on, output: output, runner: Ok(stdout));
            result.Kind.ShouldBe(NodeResultKind.Failed, name);
            result.Summary.ShouldContain("invalid-output", Case.Sensitive, name);
            result.Output.ShouldBeNull(name);
        }
    }

    [Test]
    public async Task Rejected_exit_timeout_and_oversize_continue_without_findings()
    {
        var on = new ReviewCommandSettings { CommandNodesEnabled = true };
        foreach (var status in new[] { "process-error", "timeout", "response-too-large" })
        {
            var runner = new FakeRunner { Result = new ReviewCommandResult(status, ExitCode: status == "process-error" ? 2 : null) };
            var (result, node) = await RunStepWithNodeAsync(on, runner: runner);
            result.Kind.ShouldBe(NodeResultKind.Failed, status);
            result.Summary.ShouldContain($"({status})", Case.Sensitive, status);
            result.Output.ShouldBeNull(status);
            runner.Calls.Count.ShouldBe(1, status);
            ReviewWorkflowPolicy.OnFailure(new ReviewPolicySettings(), node).Value.ShouldBe("continue", status);
        }
    }

    [Test]
    public async Task Collate_joins_a_succeeded_command_node_only()
    {
        var workflow = Workflow(("analyse", "sarif"), ("lint", "jsonl"));
        var finding = new AbfFinding("S1", "CA1001", "major", 1, "src/a.cs", "new three", "Null dereference.",
            "CA1001: Null dereference", ["static-analysis"], new AbfLineRange(3, 3), null, 0);
        var output = new ReviewerOutput([finding], [], "1 finding", []);
        var stale = new ReviewerOutput([finding with { Id = "S9", Check = "STALE" }], [], "stale", []);
        var run = new ReviewRun { Subject = Subject() };
        run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "analyse", Iteration = 1, Sequence = 1, Kind = ReviewNodeKind.Command,
            Status = ReviewNodeStatus.Succeeded, OutputJson = ReviewWalk.ToJson(output),
        });
        run.Nodes.Add(new ReviewNodeExecution
        {
            Id = Guid.NewGuid(), NodeId = "lint", Iteration = 1, Sequence = 2, Kind = ReviewNodeKind.Command,
            Status = ReviewNodeStatus.Failed, OutputJson = ReviewWalk.ToJson(stale),
        });
        using var services = new ServiceCollection().BuildServiceProvider();
        var walk = new ReviewWalk(services, null!, null!, run, new ReviewIteration { Iteration = 1 }, workflow, TimeProvider.System);

        var evidence = ReviewCommandSteps.Evidence(walk).ToList();

        var (group, joined) = evidence.ShouldHaveSingleItem();
        group.ShouldBe("command:analyse");
        joined.Findings.ShouldHaveSingleItem().Check.ShouldBe("CA1001");
        await Task.CompletedTask;
    }

    [Test]
    public async Task Checkout_uses_the_pinned_head_and_a_fork_pull_ref()
    {
        var on = new ReviewCommandSettings { CommandNodesEnabled = true };

        // The pinned iteration head (not the run's live head) reaches the checkout and {headSha}; PR 42 is the fork pull ref.
        var checkout = new FakeCheckout();
        var process = new FakeProcess(new ReviewCommandResult("ok", """{"version":"2.1.0","runs":[]}""", 0, "linux-bubblewrap"));
        var ok = await RunStepAsync(on, runner: Runner(checkout, on, process));
        ok.Kind.ShouldBe(NodeResultKind.Succeeded, ok.Summary);
        var add = checkout.Adds.ShouldHaveSingleItem();
        add.RepoPath.ShouldBe(CliReviewAgentRunner.MirrorPath(MirrorRoot, "acme/widgets"));
        add.PrNumber.ShouldBe(42);
        add.HeadSha.ShouldBe(PinnedHead);
        add.Remote.ShouldNotBeNull().Repo.ShouldBe("acme/widgets");
        var call = process.Calls.ShouldHaveSingleItem();
        call.Arguments.ShouldContain($"--sha={PinnedHead}");
        call.Arguments.ShouldNotContain(argument => argument.Contains(LiveHead, StringComparison.Ordinal));
        call.Arguments.ShouldContain("{checkout}", "the launcher, not the step, expands {checkout}");
        call.Checkout.ShouldBe(add.Directory);
        call.TimeoutSeconds.ShouldBe(10);
        call.AcceptExit.ShouldBe([0, 1]);
        checkout.Removes.ShouldBe(1, "removed after ok");

        // process-error still removes the worktree once.
        var failedCheckout = new FakeCheckout();
        var failed = await RunStepAsync(on, runner: Runner(failedCheckout, on,
            new FakeProcess(new ReviewCommandResult("process-error", ExitCode: 3))));
        failed.Summary.ShouldContain("(process-error)");
        failedCheckout.Removes.ShouldBe(1, "removed after process-error");

        // A thrown checkout starts no child and removes the directory it created.
        var thrown = new FakeCheckout { Throw = new ReviewAgentRunnerException("The PR moved.") };
        var thrownProcess = new FakeProcess(new ReviewCommandResult("ok", "{}", 0));
        (await Runner(thrown, on, thrownProcess).RunAsync(Request(), CancellationToken.None)).Status.ShouldBe("checkout-failed");
        thrownProcess.Calls.ShouldBeEmpty("a failed checkout starts no child");
        thrown.Removes.ShouldBe(1, "the directory the checkout created is removed");

        // No repository path, isolation none and a timeout setting of 31 each refuse before any checkout.
        foreach (var (settings, root, expected) in new[]
        {
            (on, (string?)null, "checkout-unavailable"),
            (new ReviewCommandSettings { CommandNodesEnabled = true, CommandIsolation = "none" }, MirrorRoot, "isolation-unavailable"),
            (new ReviewCommandSettings { CommandNodesEnabled = true, CommandTimeoutSeconds = 31 }, MirrorRoot, "invalid-configuration"),
        })
        {
            var refused = new FakeCheckout();
            var refusedProcess = new FakeProcess(new ReviewCommandResult("ok", "{}", 0));
            var result = await Runner(refused, settings, refusedProcess, root).RunAsync(Request(), CancellationToken.None);
            result.Status.ShouldBe(expected);
            refused.Adds.ShouldBeEmpty(expected);
            refusedProcess.Calls.ShouldBeEmpty(expected);
        }

        // Structural: the request carries no credential, remote or environment, and the runner takes no git credentials.
        typeof(ReviewCommandRequest).GetProperties().Select(property => property.Name)
            .ShouldNotContain(name => new[] { "Credential", "Token", "Remote", "Environment" }
                .Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)));
        typeof(ReviewCommandRunner).GetConstructors().SelectMany(constructor => constructor.GetParameters())
            .ShouldNotContain(parameter => parameter.ParameterType == typeof(IReviewGitCredentials));
    }

    private const string MirrorRoot = "/srv/antiphon-review-mirrors";

    private static ReviewCommandRequest Request() => new("analyse", ReviewHost.GitHub, "acme/widgets", null, 42, PinnedHead, Executable,
        ["--sha=" + PinnedHead, "{checkout}"], [0], null);

    private static ReviewCommandRunner Runner(FakeCheckout checkout, ReviewCommandSettings settings, IReviewCommandProcess? process,
        string? mirrorRoot = MirrorRoot) =>
        new(checkout, new Monitor<ReviewCommandSettings>(settings), Options.Create(new ReviewAgentSettings { MirrorRoot = mirrorRoot }), process);

    private static FakeRunner Ok(string stdout) => new() { Result = new ReviewCommandResult("ok", stdout, 0, "linux-bubblewrap") };

    private static string Sarif(params (string File, int Line)[] results) =>
        """{"version":"2.1.0","runs":[{"tool":{"driver":{"name":"analyzer"}},"results":["""
        + string.Join(",", results.Select((result, index) =>
            "{\"ruleId\":\"R" + index + "\",\"level\":\"warning\",\"message\":{\"text\":\"Finding " + index
            + ".\"},\"locations\":[{\"physicalLocation\":{\"artifactLocation\":{\"uri\":\"" + result.File
            + "\"},\"region\":{\"startLine\":" + result.Line + "}}}]}"))
        + "]}]}";

    private static ReviewSubject Subject() =>
        new() { Host = ReviewHost.GitHub, Repo = "acme/widgets", PrNumber = 42, BaseSha = BaseSha, HeadSha = LiveHead };

    private static WorkflowDefinition Workflow(params (string Id, string Output)[] nodes)
    {
        var body = string.Join("\n", nodes.Select(node => $$"""
              {{node.Id}}:
                kind: command
                description: Run the allowlisted analyzer on the pinned head.
                executable: {{Executable}}
                arguments: ["--sha={headSha}", "{checkout}"]
                output: {{node.Output}}
                acceptExit: [0, 1]
            """));
        var edges = string.Join("\n", nodes.Select(node => $"  - {node.Id} -> done"));
        return ReviewWorkflowYaml.Parse($"""
            workflow: command
            version: 1
            nodes:
            {body}
              done:
                kind: wait
                on: [merge, close]
                description: Holds the run until the PR is merged or closed.
            edges:
            {edges}
            """);
    }

    private static async Task<NodeResult> RunStepAsync(ReviewCommandSettings settings, string output = "sarif",
        IReviewCommandRunner? runner = null) => (await RunStepWithNodeAsync(settings, output, runner)).Result;

    private static async Task<(NodeResult Result, WorkflowNode Node)> RunStepWithNodeAsync(ReviewCommandSettings settings,
        string output = "sarif", IReviewCommandRunner? runner = null)
    {
        var host = new ScriptedCodeHost();
        host.Open(42, "Add the analyzer", "dana", BaseSha, LiveHead,
            [new CodeHostChangedFile("src/a.cs", CodeHostFileStatus.Modified, 1, 1)], Diff);
        var hosts = new ReviewCodeHostSettings();
        hosts.ApplyDefaults();
        var collection = new ServiceCollection()
            .AddSingleton<IOptionsMonitor<ReviewCommandSettings>>(new Monitor<ReviewCommandSettings>(settings))
            .AddSingleton(Options.Create(new ReviewPolicySettings()))
            .AddSingleton(new CodeHostRouter([host], Options.Create(hosts)));
        if (runner is not null)
            collection.AddSingleton(runner);
        using var services = collection.BuildServiceProvider();
        var workflow = Workflow(("analyse", output));
        var run = new ReviewRun { Subject = Subject() };
        var iteration = new ReviewIteration { Iteration = 1, BaseSha = BaseSha, HeadSha = PinnedHead };
        var walk = new ReviewWalk(services, null!, null!, run, iteration, workflow, TimeProvider.System);
        var node = workflow.Node("analyse").ShouldNotBeNull();
        return (await ReviewCommandSteps.RunAsync(walk, node, new ReviewNodeExecution(), CancellationToken.None), node);
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private sealed class FakeRunner : IReviewCommandRunner
    {
        public List<ReviewCommandRequest> Calls { get; } = [];
        public ReviewCommandResult Result { get; init; } = new("ok", "{}", 0);

        public Task<ReviewCommandResult> RunAsync(ReviewCommandRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            return Task.FromResult(Result);
        }
    }

    private sealed class FakeProcess(ReviewCommandResult result) : IReviewCommandProcess
    {
        public List<ReviewCommandProcessRequest> Calls { get; } = [];

        public Task<ReviewCommandResult> RunCommandAsync(ReviewCommandProcessRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            return Task.FromResult(result);
        }
    }

    private sealed class FakeCheckout : IReviewCheckout
    {
        public List<(string RepoPath, ReviewCheckoutRemote? Remote, int? PrNumber, string HeadSha, string Directory)> Adds { get; } = [];
        public int Removes { get; private set; }
        public Exception? Throw { get; init; }

        public Task AddAsync(string repoPath, ReviewCheckoutRemote? remote, int? prNumber, string headSha, string directory, CancellationToken ct)
        {
            Adds.Add((repoPath, remote, prNumber, headSha, directory));
            Directory.CreateDirectory(directory);
            if (Throw is not null)
                throw Throw;
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string repoPath, string directory, CancellationToken ct)
        {
            Removes++;
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
            return Task.CompletedTask;
        }
    }
}
