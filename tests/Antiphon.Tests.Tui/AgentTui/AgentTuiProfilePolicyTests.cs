using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests;

[Category("Unit")]
public sealed class AgentTuiProfilePolicyTests
{
    [Test]
    public void Secret_write_contract_cannot_supply_an_audit_actor()
    {
        typeof(AgentTuiSecretWriteRequest).GetProperties()
            .ShouldNotContain(property => property.Name == "ActorId");
        typeof(AgentTuiSecretClearRequest).GetProperties()
            .ShouldNotContain(property => property.Name == "ActorId");
    }

    [Test]
    public async Task Profile_validation_rejects_undefined_enums_and_all_bounded_fields()
    {
        var service = CreateService();
        var valid = NewRequest(UniqueName("Validation"));
        AgentTuiProfileWriteRequest[] invalidRequests =
        [
            valid with { Kind = (AgentKind)999 },
            valid with { AuthenticationMode = (AgentTuiAuthenticationMode)999 },
            valid with { WorkingDirectory = new string('w', 1001) },
            valid with { ModelArgumentName = new string('m', 101) },
            valid with { Arguments = [new string('a', 2001)] },
            valid with { DiscoveryArguments = [new string('d', 2001)] },
            valid with { VersionArguments = [new string('v', 2001)] },
            valid with
            {
                NonSecretEnvironment = new Dictionary<string, string>
                {
                    ["NORMAL_SETTING"] = new string('e', 4001)
                }
            },
            valid with { Guidance = new string('g', 4001) },
            valid with
            {
                Models = [new AgentTuiModelWriteDto("model", "Model", new string('f', 201))]
            }
        ];

        foreach (var request in invalidRequests)
        {
            await Should.ThrowAsync<ValidationException>(() =>
                service.CreateAsync(request, CancellationToken.None));
        }
    }

    [Test]
    public async Task Profile_environment_validation_uses_host_platform_name_equivalence()
    {
        var service = CreateService();
        var request = NewRequest(UniqueName("Environment comparer")) with
        {
            AuthenticationMode = AgentTuiAuthenticationMode.ManagedEnvironment,
            NonSecretEnvironment = new Dictionary<string, string> { ["SERVICE_TOKEN"] = "ordinary" },
            SecretEnvironmentNames = ["service_token"]
        };

        if (OperatingSystem.IsWindows())
        {
            await Should.ThrowAsync<ValidationException>(() =>
                service.CreateAsync(request, CancellationToken.None));
        }
        else
        {
            (await service.CreateAsync(request, CancellationToken.None)).Revision.ShouldBe(1);
        }
    }

    [Test]
    public void Runner_catalogue_is_curated_and_truthful_without_probing()
    {
        var catalog = new AgentTuiRunnerCatalog();

        catalog.Get(AgentKind.ClaudeCode).CuratedModels.Select(model => model.Identifier)
            .ShouldBe(["fable", "opus", "sonnet", "haiku"]);
        catalog.Get(AgentKind.Codex).CuratedModels.Select(model => model.Identifier)
            .ShouldBe(["gpt-6.2-sol", "gpt-6-astra", "gpt-6.2-astra", "gpt-6.3-astra", "gpt-6.1-sol", "gpt-6-sol", "gpt-5.6-sol", "gpt-5.6-terra", "gpt-5.6-luna"]);

        var grok = catalog.Get(AgentKind.Grok, ["--always-approve", "--no-alt-screen"]);
        grok.CuratedModels.Select(model => model.Identifier).ShouldBe(["grok-4.7", "grok-4.6", "grok-4.5"]);
        Capability(grok, "modelArgument").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(grok, "modelDiscovery").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(grok, "structuredActivity").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(grok, "sessionResume").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(grok, "remoteControl").State.ShouldBe(AgentTuiCapabilityState.Unsupported);
        catalog.SupportsRemoteControl(AgentKind.Grok).ShouldBeFalse();
        Capability(grok, "systemPromptAppend").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(grok, "permissionBypass").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(catalog.Get(AgentKind.Grok, ["--no-alt-screen"]), "permissionBypass").State
            .ShouldBe(AgentTuiCapabilityState.Unsupported);

        var openCode = catalog.Get(AgentKind.OpenCode, ["--auto", "--mini"]);
        openCode.CuratedModels.Select(model => model.Identifier).ShouldBe(["llmgateway/grok-4-5"]);
        Capability(openCode, "modelArgument").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(openCode, "modelDiscovery").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(openCode, "structuredActivity").State.ShouldBe(AgentTuiCapabilityState.Degraded);
        Capability(openCode, "structuredActivity").Reason.ShouldBe(
            ProviderContractCatalog.For(AgentKind.OpenCode).TurnCompletion.Reason);
        Capability(openCode, "sessionResume").State.ShouldBe(AgentTuiCapabilityState.Unknown);
        Capability(openCode, "remoteControl").State.ShouldBe(AgentTuiCapabilityState.Unsupported);
        catalog.SupportsRemoteControl(AgentKind.OpenCode).ShouldBeFalse();
        Capability(openCode, "systemPromptAppend").State.ShouldBe(AgentTuiCapabilityState.Unsupported);
        Capability(openCode, "permissionBypass").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(catalog.Get(AgentKind.OpenCode, ["--mini"]), "permissionBypass").State
            .ShouldBe(AgentTuiCapabilityState.Unsupported);

        var claude = catalog.Get(AgentKind.ClaudeCode);
        Capability(claude, "structuredActivity").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(claude, "sessionResume").State.ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(claude, "remoteControl").State.ShouldBe(AgentTuiCapabilityState.Supported);
        catalog.SupportsRemoteControl(AgentKind.ClaudeCode).ShouldBeTrue();
        Capability(catalog.Get(AgentKind.Codex), "remoteControl").State
            .ShouldBe(AgentTuiCapabilityState.Unsupported);
        catalog.SupportsRemoteControl(AgentKind.Codex).ShouldBeFalse();
        Capability(catalog.Get(AgentKind.Raw), "remoteControl").State
            .ShouldBe(AgentTuiCapabilityState.Unsupported);
        catalog.SupportsRemoteControl(AgentKind.Raw).ShouldBeFalse();
        Capability(claude, "systemPromptAppend").State.ShouldBe(AgentTuiCapabilityState.Supported);
        // CARD-0099 S1: Codex's rollout tailer makes task_complete a real structured turn end, so
        // this row is now Supported — derived from TurnCompletion, like every other kind's.
        Capability(catalog.Get(AgentKind.Codex), "structuredActivity").State
            .ShouldBe(AgentTuiCapabilityState.Supported);
        Capability(catalog.Get(AgentKind.Codex), "structuredActivity").Reason.ShouldBe(
            ProviderContractCatalog.For(AgentKind.Codex).TurnCompletion.Reason);
    }

    [Test]
    public async Task T10_blank_model_argument_name_reports_modelArgument_unsupported()
    {
        var service = CreateService();
        var blank = await service.CreateAsync(
            NewRequest(UniqueName("Blank arg")) with
            {
                Kind = AgentKind.Grok,
                ModelArgumentName = null
            },
            CancellationToken.None);
        var blankCaps = await service.GetCapabilitiesAsync(blank.Id, CancellationToken.None);
        var blankRow = blankCaps.Capabilities.Single(c => c.Name == "modelArgument");
        blankRow.State.ShouldBe(AgentTuiCapabilityState.Unsupported);
        blankRow.Reason.ShouldBe("The active revision declares no model argument.");
        blank.Capabilities.Single(c => c.Name == "modelArgument").State
            .ShouldBe(AgentTuiCapabilityState.Unsupported);

        var declared = await service.CreateAsync(
            NewRequest(UniqueName("Declared arg")) with
            {
                Kind = AgentKind.Grok,
                ModelArgumentName = "--model"
            },
            CancellationToken.None);
        var declaredCaps = await service.GetCapabilitiesAsync(declared.Id, CancellationToken.None);
        declaredCaps.Capabilities.Single(c => c.Name == "modelArgument").State
            .ShouldBe(AgentTuiCapabilityState.Supported);
    }

    private static AgentTuiCapabilityDto Capability(AgentTuiRunnerTypeDto runner, string name) =>
        runner.Capabilities.Single(capability => capability.Name == name);

    private static AgentTuiProfileWriteRequest NewRequest(string displayName) => new(
        DisplayName: displayName,
        Kind: AgentKind.ClaudeCode,
        IsEnabled: true,
        IsDefault: false,
        Executable: "synthetic-claude-wrapper",
        Arguments: ["--synthetic"],
        DiscoveryArguments: [],
        VersionArguments: ["--version"],
        WorkingDirectory: null,
        AuthenticationMode: AgentTuiAuthenticationMode.WrapperManaged,
        NonSecretEnvironment: new Dictionary<string, string>(),
        SecretEnvironmentNames: [],
        ModelArgumentName: "--model",
        Guidance: "Synthetic test profile",
        Models: []);

    private static string UniqueName(string prefix) => $"{prefix} {Guid.NewGuid():N}";

    private static AgentTuiProfileService CreateService() =>
        new(new SingleWriterProfileStore(), new InMemoryDatabase().OpenUnitOfWork(),
            secretProtector: null!, auditService: null!, new AgentTuiRunnerCatalog(),
            TimeProvider.System, currentUser: null!);

    // These policy cases use only successful single-writer creates and static capabilities.
    // Active revisions are linked by the service. Provider constraints and rollback stay in the integration suite.
    private sealed class SingleWriterProfileStore : IAgentTuiProfileStore
    {
        private readonly List<AgentTuiProfile> profiles = [];

        public Task<List<AgentTuiProfile>> ListProfilesAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiProfile?> ReadProfileAsync(Guid profileId, CancellationToken cancellationToken) =>
            Task.FromResult(profiles.FirstOrDefault(profile => profile.Id == profileId));

        public Task<AgentTuiProfile?> ReadProfileModelsAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiProfile?> ReadProfileRevisionAsync(Guid profileId, CancellationToken cancellationToken) =>
            ReadProfileAsync(profileId, cancellationToken);

        public Task<AgentTuiProfile?> LoadProfileForUpdateAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiProfile?> LoadProfileForDuplicateAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiProfile?> LoadProfileForDeleteAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiProfile?> LoadProfileSecretsAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiProfile?> ReadOperationProfileAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Guid?> ReadActiveRevisionIdAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiValidationRun?> ReadLatestDiscoveryAsync(Guid profileId, Guid activeRevisionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<TuiProfileCachedCapabilities?> ReadCachedCapabilitiesAsync(Guid profileId, Guid revisionId, CancellationToken cancellationToken) =>
            Task.FromResult<TuiProfileCachedCapabilities?>(null);

        public Task<AgentTuiValidationRun?> LoadValidationRunAsync(Guid runId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<AgentTuiValidationRun?> LoadRunningValidationRunAsync(Guid runId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<List<Guid>> ListRunningIdsAsync(Guid profileId, string operation, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> ProfileNameExistsAsync(string displayName, CancellationToken cancellationToken) =>
            Task.FromResult(profiles.Any(profile => profile.DisplayName == displayName));

        public Task<bool> OtherProfileNameExistsAsync(Guid profileId, string displayName, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> HasDefaultAsync(CancellationToken cancellationToken) =>
            Task.FromResult(profiles.Any(profile => profile.IsDefault));

        public Task<bool> HasAssignedAgentsAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<bool> HasHistoricalSessionsAsync(Guid[] revisionIds, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<List<AgentTuiModel>> LoadModelsAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<List<AgentTuiModel>> LoadModelsToMarkStaleAsync(Guid profileId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<string?> ReadLatestRunnerVersionAsync(Guid profileId, Guid revisionId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<List<TuiProfileValidationSummary>> ReadCompletedValidationRunsAsync(IReadOnlyCollection<Guid> profileIds, CancellationToken cancellationToken) =>
            Task.FromResult(new List<TuiProfileValidationSummary>());

        public Task<Dictionary<Guid, Guid?>> ReadActiveRevisionIdsAsync(IReadOnlyCollection<Guid> profileIds, CancellationToken cancellationToken) =>
            Task.FromResult(profiles.Where(profile => profileIds.Contains(profile.Id))
                .ToDictionary(profile => profile.Id, profile => profile.ActiveRevisionId));

        public Task<List<AgentTuiProfile>> LoadOtherDefaultsAsync(Guid? exceptProfileId, CancellationToken cancellationToken) =>
            Task.FromResult(profiles.Where(profile => profile.IsDefault && profile.Id != exceptProfileId).ToList());

        public void AddProfile(AgentTuiProfile entity) =>
            profiles.Add(entity);

        public void AddRevision(AgentTuiProfileRevision entity) { }

        public void AddModel(AgentTuiModel entity) =>
            throw new NotSupportedException();

        public void AddSecret(AgentTuiSecret entity) =>
            throw new NotSupportedException();

        public void AddValidationRun(AgentTuiValidationRun entity) =>
            throw new NotSupportedException();

        public void RemoveProfile(AgentTuiProfile entity) =>
            throw new NotSupportedException();

        public void RemoveSecret(AgentTuiSecret entity) =>
            throw new NotSupportedException();

        public void RemoveModels(IEnumerable<AgentTuiModel> entity) =>
            throw new NotSupportedException();

        public void RemoveValidationRuns(IEnumerable<AgentTuiValidationRun> entity) =>
            throw new NotSupportedException();

        public Task ResyncAssignedAgentKindsAsync(Guid profileId, AgentKind kind, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public bool IsWriteConflict(Exception exception) =>
            false;
    }
}
