using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Workflows;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2424 (GitHub #81 point 4): a <c>kind: command</c> node parses, its omitted <c>onFailure</c> continues, and the
/// validator refuses a shell string, a runner label and malformed arguments. Pure parse, validation and policy: no process.
/// </summary>
[Category("Unit")]
[Timeout(5_000)] // Provisional CARD-1563 exception: proxy p95 0.40 s; ceil(2 * p95) would sit inside server2 scheduling stalls.
public sealed class ReviewCommandAdmissionTests
{
    /// <summary>The getting-started sentence that replaces "A custom command node is still not built."</summary>
    internal const string GettingStartedSentence =
        "A `kind: command` node runs an allowlisted executable against the pinned head; it starts nothing unless "
        + "`Review:CommandNodesEnabled` and `Review:ScriptExtensionsEnabled` are both true (both default off), and an omitted "
        + "`onFailure` continues.";

    private const string Executable = "executable: /usr/bin/analyzer";
    private const string Arguments = "arguments: [\"--format\", \"sarif\", \"{checkout}\"]";
    private const string Output = "output: sarif";

    [Test]
    public async Task Command_kind_parses_and_omitted_onFailure_continues()
    {
        var workflow = Document(Executable, Arguments, Output);
        var node = workflow.Node("analyse")!;
        node.Kind.ToString().ShouldBe("Command");
        ReviewWorkflowValidator.Validate(workflow).Diagnostics.ShouldBeEmpty();

        var omitted = ReviewWorkflowPolicy.OnFailure(new ReviewPolicySettings(), node);
        omitted.Value.ShouldBe("continue");
        omitted.Source.ShouldBe(WorkflowPolicySource.StepDefault);

        var authored = Document(Executable, Arguments, Output, "onFailure: stop");
        ReviewWorkflowValidator.Validate(authored).Diagnostics.ShouldBeEmpty();
        var kept = ReviewWorkflowPolicy.OnFailure(new ReviewPolicySettings(), authored.Node("analyse")!);
        kept.Value.ShouldBe("stop");
        kept.Source.ShouldBe(WorkflowPolicySource.WorkflowRevision);

        var policy = new ReviewPolicySettings();
        policy.OnFailure["analyse"] = "stop";
        var overridden = ReviewWorkflowPolicy.OnFailure(policy, node);
        overridden.Value.ShouldBe("stop");
        overridden.Source.ShouldBe(WorkflowPolicySource.InstanceOverride);
        await Task.CompletedTask;
    }

    [Test]
    public async Task Shell_string_runner_label_and_bad_arguments_are_rejected()
    {
        // Control: the V-1 document validates, so a validator that rejects every command node fails here.
        ReviewWorkflowValidator.Validate(Document(Executable, Arguments, Output)).Diagnostics.ShouldBeEmpty();

        var argument512 = new string('a', 512);
        var cases = new (string Name, string Code, string[] Lines, bool Edge)[]
        {
            ("command string", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "command: \"x\""], true),
            ("shell string", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "shell: \"x\""], true),
            ("runner", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "runner: r"], true),
            ("label", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "label: l"], true),
            ("relative executable", ReviewWorkflowValidator.Codes.InvalidParameter, ["executable: bin/analyzer", Arguments, Output], true),
            ("no executable", ReviewWorkflowValidator.Codes.InvalidParameter, [Arguments, Output], true),
            ("output xml", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, "output: xml"], true),
            ("no output", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments], true),
            ("timeout 31", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "timeout: 31"], true),
            ("timeout 0", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "timeout: 0"], true),
            ("timeout string", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "timeout: \"10\""], true),
            ("unknown placeholder", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, "arguments: [\"{token}\"]", Output], true),
            ("17 arguments", ReviewWorkflowValidator.Codes.InvalidParameter,
                [Executable, $"arguments: [{string.Join(", ", Enumerable.Range(0, 17).Select(i => $"\"a{i}\""))}]", Output], true),
            ("513-character argument", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, $"arguments: [\"{new string('a', 513)}\"]", Output], true),
            ("4,608 UTF-8 bytes", ReviewWorkflowValidator.Codes.InvalidParameter,
                [Executable, $"arguments: [{string.Join(", ", Enumerable.Repeat($"\"{argument512}\"", 9))}]", Output], true),
            ("no arguments", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Output], true),
            ("acceptExit 256", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "acceptExit: [256]"], true),
            ("acceptExit duplicate", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "acceptExit: [0, 0]"], true),
            ("acceptExit five", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "acceptExit: [0, 1, 2, 3, 4]"], true),
            ("acceptExit empty", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "acceptExit: []"], true),
            ("unknown param", ReviewWorkflowValidator.Codes.InvalidParameter, [Executable, Arguments, Output, "colour: red"], true),
            ("run named", ReviewWorkflowValidator.Codes.KindMismatch, [Executable, Arguments, Output, "run: AnalyseSarif"], true),
            ("onFailure default", ReviewWorkflowValidator.Codes.OnFailure, [Executable, Arguments, Output, "onFailure: default"], true),
            ("no failure route", ReviewWorkflowValidator.Codes.MissingFailureRoute, [Executable, Arguments, Output], false),
        };

        foreach (var (name, code, lines, edge) in cases)
        {
            var diagnostics = ReviewWorkflowValidator.Validate(Document(edge, lines)).Diagnostics;
            diagnostics.ShouldNotContain(d => d.Code == ReviewWorkflowValidator.Codes.InvalidKind, name);
            diagnostics.ShouldContain(d => d.Code == code && d.NodeIds.Contains("analyse"), $"{name}: expected {code}");
        }
        await Task.CompletedTask;
    }

    [Test]
    public async Task Getting_started_names_the_command_node()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        dir.ShouldNotBeNull();
        var text = await File.ReadAllTextAsync(Path.Combine(dir!.FullName, "docs", "features", "012-review-engine", "getting-started.md"));
        text.ShouldContain(GettingStartedSentence);
        text.ShouldNotContain("custom command node is still not built");
        text.ShouldNotContain("A custom command node is not built yet");
    }

    private static WorkflowDefinition Document(params string[] lines) => Document(true, lines);

    /// <summary>
    /// <c>analyse</c> (the command node, with <paramref name="lines"/>) then, when <paramref name="edge"/>, <c>done</c>: a wait whose
    /// events all end the run, so it needs no route of its own.
    /// </summary>
    private static WorkflowDefinition Document(bool edge, params string[] lines)
    {
        var body = string.Join("\n", lines.Select(line => "    " + line));
        return ReviewWorkflowYaml.Parse($"""
            workflow: command
            version: 1
            nodes:
              analyse:
                kind: command
                description: Run the allowlisted analyzer on the pinned head.
            {body}
              done:
                kind: wait
                on: [merge, close]
                description: Holds the run until the PR is merged or closed.
            {(edge ? "edges:\n  - analyse -> done" : "edges: []")}
            """);
    }
}
