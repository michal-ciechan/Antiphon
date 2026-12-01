using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>CARD-0415 V-03 tool-policy preparation. Agent rows live in an in-memory store per test (CARD-1729 Phase 9).</summary>
[Category("Unit")]
public class SpecialistToolPolicyTests
{
    [Test]
    public async Task Card0415_V03_failed_hook_preparation_refuses_new_Check_seat()
    {
        using var workspace = new Workspace();
        var spec = workspace.Spec;
        File.WriteAllText(Path.Combine(workspace.Root, ".claude"), "obstruct directory creation");
        var service = workspace.Provisioner();

        var failure = await Should.ThrowAsync<ConflictException>(() => service.EnsureAsync(spec, CancellationToken.None));

        failure.Code.ShouldBe("specialist_tool_policy_unavailable");
        workspace.Store.Agents.Any(a => a.Slug == spec.Slug).ShouldBeFalse();
        File.Exists(workspace.TrustPath).ShouldBeFalse("failure must precede trust seeding and launch");
    }

    [Test]
    public async Task Card0415_V03_failed_rearming_refuses_existing_Check_seat()
    {
        using var workspace = new Workspace();
        var service = workspace.Provisioner();
        var agent = await service.EnsureAsync(workspace.Spec, CancellationToken.None);
        var settingsPath = Path.Combine(workspace.Root, ".claude", "settings.json");
        File.Delete(settingsPath);
        Directory.CreateDirectory(settingsPath);

        var failure = await Should.ThrowAsync<ConflictException>(() => service.EnsureAsync(workspace.Spec, CancellationToken.None));

        failure.Code.ShouldBe("specialist_tool_policy_unavailable");
        agent.PersistentSessionId.ShouldBeNull();
        workspace.Store.Agents.Snapshot().Count(a => a.Slug == workspace.Spec.Slug).ShouldBe(1);
    }

    [Test]
    public async Task Card0415_V03_successful_preparation_repairs_policy_before_returning_seat()
    {
        using var workspace = new Workspace();
        var service = workspace.Provisioner();
        var first = await service.EnsureAsync(workspace.Spec, CancellationToken.None);
        var settingsPath = Path.Combine(workspace.Root, ".claude", "settings.json");
        File.WriteAllText(settingsPath, "{}");

        var second = await service.EnsureAsync(workspace.Spec, CancellationToken.None);

        second.Id.ShouldBe(first.Id);
        File.ReadAllText(settingsPath).ShouldBe(workspace.Spec.DenyAllToolsSettingsJson);
    }

    [Test]
    [Arguments(AgentTaskRole.Diagnose)]
    [Arguments(AgentTaskRole.Distill)]
    public async Task Card0415_V03_other_specialists_keep_existing_preparation_behavior(AgentTaskRole role)
    {
        using var workspace = new Workspace();
        File.WriteAllText(Path.Combine(workspace.Root, ".claude"), "obstruct directory creation");

        // A second standing specialist declares its own seat properties; it is not the Check spec
        // wearing another role label. Without ToolPolicyRequired, failed preparation warns and continues.
        var other = workspace.Spec with { Role = role, OwnsStandingSeat = false, ToolPolicyRequired = false };
        var agent = await workspace.Provisioner().EnsureAsync(other, CancellationToken.None);

        agent.ShouldNotBeNull();
    }

    private sealed class Workspace : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("c415-policy-").FullName;
        public string TrustPath => Path.Combine(Root, "isolated-claude.json");
        public SpecialistSpec Spec => CheckInterpreterProvisioner.Spec(new DelegationSettings
        {
            CheckInterpreterAgentSlug = Path.GetFileName(Root),
            CheckInterpreterWorkingDirectory = Root,
        });
        public InMemoryStandingSpecialistStore Store { get; } = new();
        public StandingSpecialistProvisioner Provisioner() =>
            new(Store, TimeProvider.System, NullLogger.Instance, claudeConfigJsonPath: TrustPath);
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
