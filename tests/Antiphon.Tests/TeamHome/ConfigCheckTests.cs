using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TeamHome;

/// <summary>
/// GitHub #242: <see cref="ConfigCheckService"/> reads a configuration file from its text with the reader Antiphon reads it with at a
/// commit, so an agent can check a file before it pushes. Flows (with their environments), screens.yaml and the review policy file
/// (triggers, policy, policyPaths, then the policy layering over the instance policy) each say what they read and what they refuse.
/// GitHub #257 adds .antiphon/commands.yaml, the commands a Command schedule may run.
/// </summary>
[Category("Unit")]
public sealed class ConfigCheckTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);

    private static ConfigCheckDto Check(string file, string text, ReviewPolicySettings? instance = null, string? repo = null) =>
        ConfigCheckService.Check(new ConfigCheckRequest(file, text, repo), instance ?? new ReviewPolicySettings(), Now);

    [Test]
    public void A_good_flow_is_ok_and_says_which_stages_and_environments_it_read()
    {
        var result = Check(".antiphon/flows/default.yaml", """
            name: default
            default: true
            stages:
              - build
              - id: architecture
                review: architecture
                require-person:
                  paths: ["src/Payments/**"]
                approvers:
                  team: payments-core
              - id: code
                review: code
              - merge
              - id: production
                environment:
                  production: true
            """);

        result.Ok.ShouldBeTrue(string.Join("; ", result.Problems));
        result.Kind.ShouldBe(ConfigCheckKinds.Flow);
        result.File.ShouldBe(".antiphon/flows/default.yaml");
        result.Problems.ShouldBeEmpty();
        result.Read.ShouldContain("flow default (default): stages build, architecture (architecture), code (code), merge, production.");
        result.Read.ShouldContain(r => r.StartsWith("environments ") && r.Contains("production (production)"));
    }

    [Test]
    public void A_broken_flow_lists_every_problem_the_catalog_would()
    {
        var result = Check(".antiphon/flows/hotfix.yml", """
            name: fast
            colour: red
            stages:
              - id: code
                review: kode
            """);

        result.Ok.ShouldBeFalse();
        result.Problems.ShouldContain(p => p.StartsWith("unknown key 'colour'"));
        result.Problems.ShouldContain("name 'fast' must match the file name 'hotfix'.");
        result.Problems.ShouldContain(p => p.Contains("review 'kode' is not one of"));
        result.Read.ShouldBeEmpty();
    }

    [Test]
    public void Bad_yaml_and_an_oversized_flow_are_problems_not_errors()
    {
        Check(".antiphon/flows/default.yaml", "name: [default").Problems.ShouldContain(p => p.StartsWith("not valid YAML"));
        var big = Check(".antiphon/flows/default.yaml", "name: default\n#" + new string('x', 64_001));
        big.Ok.ShouldBeFalse();
        big.Problems.ShouldContain(p => p.Contains("a flow file is at most 64000"));
    }

    [Test]
    public void Screens_yaml_is_read_by_the_screens_reader()
    {
        var good = Check(".antiphon/screens.yaml", "workdir: web\nbook: true\nviewports:\n  - { name: desktop, width: 1280, height: 800 }\n");
        good.Ok.ShouldBeTrue(string.Join("; ", good.Problems));
        good.Kind.ShouldBe(ConfigCheckKinds.Screens);
        good.Read.ShouldContain(r => r.StartsWith("workdir web;") && r.Contains("desktop 1280x800"));
        good.Read.ShouldContain("book src/scenarios/**/*.stories.{ts,tsx}.");

        var bad = Check(".antiphon/screens.yaml", "max-stories: 9000\n");
        bad.Ok.ShouldBeFalse();
        bad.Problems.ShouldContain(".antiphon/screens.yaml: max-stories must be a number from 1 to 200.");
    }

    [Test]
    public void A_policy_file_is_layered_over_the_instance_policy_as_a_review_would()
    {
        var good = Check(".antiphon/review/policy.yaml", """
            policy:
              approval:
                blockAtLeast: major
            policyPaths:
              - match: ["services/payments/**"]
                name: payments
                policy:
                  approval:
                    blockAtLeast: minor
            """);
        good.Ok.ShouldBeTrue(string.Join("; ", good.Problems));
        good.Kind.ShouldBe(ConfigCheckKinds.ReviewPolicy);
        good.Read.ShouldContain("policy: approval.");
        good.Read.ShouldContain(r => r.StartsWith("policyPaths: [0] 'payments' (services/payments/**)"));

        // The readers accept it, but a review leaves the layer out: the check says so.
        var badValue = Check(".antiphon/review/policy.yaml", "policy:\n  approval:\n    blockAtLeast: majr\n");
        badValue.Ok.ShouldBeFalse();
        badValue.Problems.ShouldContain(p => p.StartsWith("repo .antiphon/review/policy.yaml was left out:") && p.Contains("'majr'"));

        var unknownKey = Check(".antiphon/review/policy.yaml", "policy:\n  approvall: {}\n");
        unknownKey.Ok.ShouldBeFalse();
        unknownKey.Problems.ShouldContain(p => p.Contains("was left out"));
    }

    [Test]
    public void A_policy_file_reports_reader_problems_and_warnings_separately()
    {
        var notMapping = Check(".antiphon/review/policy.yaml", "- just\n- a list\n");
        notMapping.Ok.ShouldBeFalse();
        notMapping.Problems.ShouldBe(["The policy must be one YAML mapping."]);

        var readPast = Check(".antiphon/review/policy.yaml", """
            policyPaths:
              - match: ["docs/**"]
                colour: blue
                policy:
                  approval:
                    blockAtLeast: minor
            """);
        readPast.Ok.ShouldBeTrue(string.Join("; ", readPast.Problems));
        readPast.Warnings.ShouldContain("policyPaths[0]: ignored the unknown key \"colour\".");

        var badTriggers = Check(".antiphon/review/policy.yaml", "triggers:\n  pathMatch: some\n");
        badTriggers.Ok.ShouldBeFalse();
        badTriggers.Problems.ShouldContain("Expected pathMatch to be any or all.");

        var empty = Check(".antiphon/review/policy.yaml", "");
        empty.Ok.ShouldBeTrue();
        empty.Read.ShouldContain("no policy, policyPaths or triggers section: the file changes nothing.");
    }

    [Test]
    public void Commands_yaml_lists_each_command_and_refuses_a_shell_string_or_a_secret()
    {
        var good = Check(".antiphon/commands.yaml", """
            commands:
              herdr-upstream-check:
                run: [scripts/antiphon.cmd, herdr-upstream-check, --repo-root, .]
                os: windows
                needs: [herdr]
                timeout: 45m
            """);
        good.Ok.ShouldBeTrue(string.Join("; ", good.Problems));
        good.Kind.ShouldBe(ConfigCheckKinds.Commands);
        good.Read.ShouldBe(["command herdr-upstream-check: scripts/antiphon.cmd herdr-upstream-check --repo-root . (windows, needs herdr, timeout 45m00s)."]);

        var bad = Check(".antiphon/commands.yaml", "commands:\n  x:\n    run: \"make && deploy\"\n  y:\n    run: [make]\n    env:\n      NPM_TOKEN: abc\n");
        bad.Ok.ShouldBeFalse();
        bad.Problems.ShouldContain(p => p.Contains("commands.x.run: is a string"));
        bad.Problems.ShouldContain(p => p.Contains("commands.y.env.NPM_TOKEN: looks like a secret"));
        Check(".antiphon/commands.yaml", "").Read.ShouldBe(["no commands: a Command schedule has nothing to run."]);
    }

    [Test]
    public void The_file_is_named_by_its_path_in_the_repo_and_anything_else_is_refused()
    {
        Check("./.antiphon\\flows\\default.yaml", "name: default\nstages: [build]\n").File.ShouldBe(".antiphon/flows/default.yaml");
        Check("/.antiphon/screens.yaml", "").Kind.ShouldBe(ConfigCheckKinds.Screens);
        // A checkout's CRLF reads the same.
        Check(".antiphon/flows/default.yaml", "name: default\r\nstages:\r\n  - build\r\n").Ok.ShouldBeTrue();

        foreach (var file in new[] { "default.yaml", ".antiphon/flows/team/x.yaml", ".antiphon/flows/x.json", ".antiphon/review/triggers.yaml", "" })
            Should.Throw<ValidationException>(() => Check(file, "x: 1")).Errors.Keys.ShouldContain("file", file);

        Should.Throw<ValidationException>(() => ConfigCheckService.Check(new ConfigCheckRequest(".antiphon/screens.yaml", null), new ReviewPolicySettings(), Now))
            .Errors.Keys.ShouldContain("text");
        Should.Throw<ValidationException>(() => Check(".antiphon/screens.yaml", new string('#', ConfigCheckService.MaxTextChars + 1)))
            .Errors.Keys.ShouldContain("text");
    }
}
