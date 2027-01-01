using System.Text.Json;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-0612. A client file in a landing diff selects the whole-client lint gate. A server or docs path does not.
/// </summary>
public sealed partial class ImpactedClassesSelectorTests
{
    [Test]
    [Arguments("client/src/main.tsx")]
    [Arguments("client/src/lint.gate.test.ts")]
    [Arguments("client/eslint.config.js")]
    [Arguments("client/package.json")]
    [Arguments("client/package-lock.json")]
    public async Task C0612_client_lint_inputs_select_the_lint_gate(string path)
    {
        var ran = await RunAsync(Root(), "--path", path, "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var json = JsonDocument.Parse(ran.Stdout);
        Strings(json.RootElement, "kinds").ShouldContain("client-lint-gate", path);
        Strings(json.RootElement, "classes").ShouldContain("ClientLintGateTests", path);
        AssertProjectOf(FilterRows(json.RootElement, "filters"), "ClientLintGateTests", "tests/Antiphon.Desktop.Tests");
        FilterRows(json.RootElement, "windowsFilters")
            .ShouldNotContain(row => row.Filter.Contains("ClientLintGateTests", StringComparison.Ordinal), path);
    }

    [Test]
    [Arguments("server/Application/Services/AgentTaskLandService.cs")]
    [Arguments("docs/testing-and-build.md")]
    [Arguments("README.md")]
    public async Task C0612_other_paths_do_not_select_the_lint_gate(string path)
    {
        var ran = await RunAsync(Root(), "--path", path, "--json");
        ran.Exit.ShouldBe(0, ran.Text);
        using var json = JsonDocument.Parse(ran.Stdout);
        Strings(json.RootElement, "kinds").ShouldNotContain("client-lint-gate", path);
        Strings(json.RootElement, "classes").ShouldNotContain("ClientLintGateTests", path);
    }
}
