using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.AgentTui;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentSessionLaunchComposer"/> over an in-memory <see cref="IAgentSessionLaunchComposerStore"/> (CARD-1729 Phase 9):
/// an orchestrator launch reads the fleet instructions version, a composed Claude Code launch reads the agent's bound channels,
/// and the profile kind comes from the agent's profile, else the default profile only when a launch resolver is wired, else the
/// registry. Phase9AgentSessionLaunchComposerStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class AgentSessionLaunchComposerUnitTests
{
    [Test]
    public async Task An_orchestrator_launch_reads_the_version_and_names_the_bound_channels()
    {
        var profileId = Guid.NewGuid();
        var agent = new Agent { Id = Guid.NewGuid(), Name = "orc", Slug = "orc", TuiProfileId = profileId, SystemPromptAppend = "Be brief." };
        var store = new FakeStore(agent.Id, [InstructionBundles.Orchestrator]) { ProfileKind = AgentKind.ClaudeCode, Version = "v9" };
        store.Channels.Add(new AgentLaunchChannelRow { Provider = "telegram", Title = null, ExternalId = "chat-42" });
        var settings = new DelegationSettings();
        settings.OrchestratorInstructions.Enabled = true;

        var composition = await Composer(store, settings).ComposeForAgentAsync(agent, default);

        composition.OrchestratorInstructionsVersion.ShouldBe("v9");
        composition.ExtraEnv["ANTIPHON_ORCHESTRATOR"].ShouldBe("1");
        composition.ExtraArgs.ShouldContain("--append-system-prompt");
        store.Calls.ShouldBe(["version", $"profile {profileId}", $"channels {agent.Id}"]);
    }

    [Test]
    public async Task The_default_profile_is_read_only_with_a_launch_resolver_and_the_registry_decides_otherwise()
    {
        var agent = new Agent { Id = Guid.NewGuid(), Name = "a", Slug = "a" };
        var store = new FakeStore(agent.Id, []) { DefaultKind = AgentKind.Grok };

        (await Composer(store, new DelegationSettings()).PeekProfileKindAsync(agent, default)).ShouldBe(AgentKind.Raw);

        store.Calls.ShouldBeEmpty();
    }

    private static AgentSessionLaunchComposer Composer(FakeStore store, DelegationSettings settings) => new(
        store, Options.Create(settings),
        new AgentRegistry(new OptionsMonitorStub<AgentRegistrySettings>(new AgentRegistrySettings
        {
            DefaultDefinition = "fake",
            Definitions = { ["fake"] = new AgentDefinition { Kind = "Raw", Exe = "cmd.exe" } },
        })),
        NullLogger<AgentSessionLaunchComposer>.Instance);

    private sealed class FakeStore(Guid agentId, string[] bundles) : IAgentSessionLaunchComposerStore, IAgentBundleAttachmentStore
    {
        public List<string> Calls { get; } = [];
        public List<AgentLaunchChannelRow> Channels { get; } = [];
        public AgentKind? ProfileKind { get; init; }
        public AgentKind? DefaultKind { get; init; }
        public string? Version { get; init; }

        public IAgentBundleAttachmentStore Attachments => this;

        public Task<string?> OrchestratorInstructionsVersionAsync(CancellationToken ct) { Calls.Add("version"); return Task.FromResult(Version); }
        public Task<List<AgentLaunchChannelRow>> BoundChannelsAsync(Agent agent, CancellationToken ct) { Calls.Add($"channels {agent.Id}"); return Task.FromResult(Channels); }
        public Task<AgentKind?> ProfileKindAsync(Guid profileId, CancellationToken ct) { Calls.Add($"profile {profileId}"); return Task.FromResult(ProfileKind); }
        public Task<AgentKind?> DefaultProfileKindAsync(CancellationToken ct) { Calls.Add("default"); return Task.FromResult(DefaultKind); }

        public Task<List<AgentBundleKey>> ReadKeysAsync(IReadOnlyCollection<Guid> agentIds, CancellationToken ct) =>
            Task.FromResult(bundles.Select(b => new AgentBundleKey(agentId, b)).ToList());
        public Task<List<AgentBundleAttachment>> ListTrackedAsync(Agent agent, CancellationToken ct) => throw new NotSupportedException();
        public void RemoveRange(IEnumerable<AgentBundleAttachment> attachments) => throw new NotSupportedException();
        public void Add(AgentBundleAttachment attachment) => throw new NotSupportedException();
    }
}
