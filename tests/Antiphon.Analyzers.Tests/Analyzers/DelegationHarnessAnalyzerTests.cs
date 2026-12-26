using Antiphon.Analyzers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Analyzers;

/// <summary>
/// ANT1030 (<see cref="DelegationHarnessAnalyzer"/>, CARD-0244/CARD-0475) on test-source fragments. The rule reads syntax,
/// so the fragments need not bind. Ported from DelegationHarnessCensusTests' rules and its C475 vectors.
/// </summary>
[Category("Unit")]
public sealed class DelegationHarnessAnalyzerTests
{
    private static Task<string[]> Reported(params (string Path, string Source)[] files) =>
        AnalyzerRun.Reported(new DelegationHarnessAnalyzer(), "Antiphon.Tests", AnalyzerRun.Framework, files, mayNotCompile: true);

    private static string Body(string statements) => "class Harness { void Build(IServiceCollection services) { " + statements + " } }";

    [Test]
    public async Task RuleA_a_scoped_worktree_service_is_reported_and_try_add_is_not()
    {
        (await Reported(("tests/Antiphon.Tests/A.cs", Body("services.AddScoped<DelegationWorktreeService>(); services.TryAddScoped<DelegationWorktreeService>();"))))
            .ShouldBe(["ANT1030 tests/Antiphon.Tests/A.cs: AddScoped<DelegationWorktreeService> hand-builds the worktree graph; call AddDelegationWorktreeGraph"]);
    }

    [Test]
    public async Task RuleB_a_bare_dispatcher_is_reported_unless_the_file_registers_or_constructs_the_graph()
    {
        (await Reported(
            ("tests/Antiphon.Tests/Bare.cs", Body("var s = new ServiceCollection(); s.AddScoped<AgentTaskDispatcher>();")),
            ("tests/Antiphon.Tests/Mentions.cs", """
                class Mentions
                {
                    // new LandingSafetyHarness(), and LandingProtocolHarness owns the graph
                    string name = "LandingSafetyHarness";
                    System.Type type = typeof(LandingSafetyHarness);
                    void Build(IServiceCollection services) => services.AddScoped<AgentTaskDispatcher>(); // AddDelegationWorktreeGraph(
                }
                """),
            ("tests/Antiphon.Tests/Graph.cs", Body("services.AddDelegationWorktreeGraph(); services.AddScoped<AgentTaskDispatcher>();")),
            ("tests/Antiphon.Tests/Owner.cs", Body("using var harness = new LandingSafetyHarness(); services.AddScoped<AgentTaskDispatcher>();")),
            ("tests/Antiphon.Tests/GenericOwner.cs", Body("var harness = new LandingProtocolHarness<int>(); services.AddScoped<Antiphon.Server.AgentTaskDispatcher>();"))))
            .ShouldBe(
            [
                "ANT1030 tests/Antiphon.Tests/Bare.cs: AddScoped<AgentTaskDispatcher> needs AddDelegationWorktreeGraph( or a constructed LandingSafetyHarness or LandingProtocolHarness in this file",
                "ANT1030 tests/Antiphon.Tests/Mentions.cs: AddScoped<AgentTaskDispatcher> needs AddDelegationWorktreeGraph( or a constructed LandingSafetyHarness or LandingProtocolHarness in this file",
            ]);
    }

    [Test]
    public async Task RuleC_a_reply_service_needs_a_git_registration_in_its_file()
    {
        (await Reported(
            ("tests/Antiphon.Tests/Reply.cs", Body("services.AddSingleton<AgentTaskReplyService>(); // AddGitWorkspaceService")),
            ("tests/Antiphon.Tests/ReplyHelper.cs", Body("services.AddGitWorkspaceService(); services.AddSingleton<AgentTaskReplyService>();")),
            ("tests/Antiphon.Tests/ReplyBridge.cs", Body("var bridge = new BridgeQueueHarness(); services.AddSingleton<AgentTaskReplyService>();"))))
            .ShouldBe(["ANT1030 tests/Antiphon.Tests/Reply.cs: AddSingleton<AgentTaskReplyService> needs AddDelegationWorktreeGraph, AddGitWorkspaceService or BridgeQueueHarness in this file"]);
    }

    [Test]
    public async Task RuleD_the_git_workspace_one_liner_belongs_to_the_helper_and_its_pin()
    {
        const string OneLiner = "services.AddSingleton<GitWorkspaceService>(); services.TryAddSingleton<GitWorkspaceService>();";
        (await Reported(
            ("tests/Antiphon.Tests.Support/TestHelpers/DelegationTestServices.cs", Body(OneLiner)),
            ("tests/Antiphon.Tests/TestHelpers/DelegationTestServicesTests.cs", Body(OneLiner)),
            ("tests/Antiphon.Server.Delegation.Tests/Hand.cs", Body(OneLiner))))
            .ShouldBe(["ANT1030 tests/Antiphon.Server.Delegation.Tests/Hand.cs: AddSingleton<GitWorkspaceService> belongs only in DelegationTestServices.cs and DelegationTestServicesTests.cs; call AddGitWorkspaceService"]);
    }

    [Test]
    public async Task An_exempt_file_is_not_checked_until_it_no_longer_breaks_a_rule()
    {
        var exempt = DelegationHarnessAnalyzer.ExemptFiles.Single().Path;
        (await Reported((exempt, Body("services.AddScoped<DelegationWorktreeService>(); services.AddScoped<AgentTaskDispatcher>();")))).ShouldBeEmpty();
        (await Reported((exempt, Body("services.AddDelegationWorktreeGraph(); services.AddScoped<AgentTaskDispatcher>();"))))
            .ShouldBe([$"ANT1036 {exempt} no longer hand-builds the delegation graph; delete its row from DelegationHarnessAnalyzer.ExemptFiles"]);
    }

    [Test]
    public async Task Sources_outside_tests_are_not_checked()
    {
        (await Reported(("server/Program.cs", Body("services.AddScoped<DelegationWorktreeService>();")))).ShouldBeEmpty();
    }
}
