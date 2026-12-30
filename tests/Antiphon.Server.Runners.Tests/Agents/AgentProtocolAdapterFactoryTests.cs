using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Tests.Agents;

[Category("Unit")]
public class AgentProtocolAdapterFactoryTests
{
    private static AgentProtocolAdapterFactory NewFactory()
        => new(Options.Create(new AgentRegistrySettings
        {
            DefaultDefinition = "claude",
            Definitions = { ["claude"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "cl.bat" } },
            CodexReadyQuietPeriodMs = 250,
            CodexReadyMaxWaitMs = 5_000,
            CodexDoneQuietPeriodMs = 250,
            CodexDoneMaxWaitMs = 5_000,
        }),
        new ThrowingSessionRunnerClient());

    [Test]
    public async Task Create_returns_RunnerRawAdapter_for_Raw()
    {
        var factory = NewFactory();
        await using var adapter = factory.Create(AgentKind.Raw);
        adapter.ShouldBeOfType<RunnerRawAdapter>();
    }

    [Test]
    public async Task Create_returns_RunnerClaudeAdapter_for_ClaudeCode()
    {
        var factory = NewFactory();
        await using var adapter = factory.Create(AgentKind.ClaudeCode);
        adapter.ShouldBeOfType<RunnerClaudeAdapter>();
    }

    [Test]
    public async Task Create_returns_RunnerCodexAdapter_for_Codex()
    {
        var factory = NewFactory();
        await using var adapter = factory.Create(AgentKind.Codex);
        adapter.ShouldBeOfType<RunnerCodexAdapter>();
    }

    [Test]
    public async Task Create_returns_RunnerOpenCodeAdapter_for_OpenCode()
    {
        var factory = NewFactory();
        await using var adapter = factory.Create(AgentKind.OpenCode);
        adapter.ShouldBeOfType<RunnerOpenCodeAdapter>();
    }

    [Test]
    public async Task Create_returns_RunnerGrokAdapter_for_Grok()
    {
        var factory = NewFactory();
        await using var adapter = factory.Create(AgentKind.Grok);
        adapter.ShouldBeOfType<RunnerGrokAdapter>();
    }

    [Test]
    public void Create_throws_on_unmapped_kind()
    {
        var factory = NewFactory();
        Should.Throw<ArgumentOutOfRangeException>(() => factory.Create((AgentKind)999));
    }

    // Codex boundary: the Codex adapter comes from the kind integration, not a factory arm.
    [Test]
    public async Task Create_takes_the_adapter_from_the_injected_kind_integration()
    {
        var sentinel = new RunnerRawAdapter(new ThrowingSessionRunnerClient());
        var factory = new AgentProtocolAdapterFactory(
            Options.Create(new AgentRegistrySettings()), new ThrowingSessionRunnerClient(),
            integrations: new Antiphon.Server.Application.Services.AgentKindIntegrations([new FixedIntegration(AgentKind.Codex, sentinel)]));

        await using var adapter = factory.Create(AgentKind.Codex);
        adapter.ShouldBeSameAs(sentinel);
    }

    [Test]
    public void Create_has_no_codex_arm_without_a_codex_integration()
    {
        var factory = new AgentProtocolAdapterFactory(
            Options.Create(new AgentRegistrySettings()), new ThrowingSessionRunnerClient(),
            integrations: new Antiphon.Server.Application.Services.AgentKindIntegrations([]));

        Should.Throw<ArgumentOutOfRangeException>(() => factory.Create(AgentKind.Codex));
    }

    private sealed class FixedIntegration(AgentKind kind, IAgentProtocolAdapter adapter) : IAgentKindIntegration
    {
        public AgentKind Kind => kind;
        public IAgentProtocolAdapter? CreateAdapter(AgentAdapterContext context) => adapter;
        public string MergeStartupFailureReason(string? existing, string outcome, int? exitCode) => outcome;
        public AgentKindLaunchContribution ComposeLaunch(AgentKindLaunchContext context) => AgentKindLaunchContribution.None;
        public IReadOnlyList<string>? InstructionArgs(string instructions) => null;
        public string? LaunchEffort(AgentModelLevel level) => null;
        public bool RequiresProviderKeyName => false;
        public Antiphon.Server.Application.Services.ProviderEndpointProjection.Projected? ProjectProviderEndpoint(string url, string? keyPlaceholder) => null;
        public IAgentKindDeliveryEvidence DeliveryEvidence => Antiphon.Server.Application.Services.NeutralDeliveryEvidence.Instance;
        public string CleanUsageScreen(string? rawBuffer) => rawBuffer ?? string.Empty;
        public AgentUsagePanel? ReadUsagePanel(string stripped) => null;
        public string? CliVersionDisplayError(Antiphon.SessionRunner.Contracts.RunnerCodexCliVersionDto? sample, DateTimeOffset now) => null;
        public bool? CliVersionDisplayStale(Antiphon.SessionRunner.Contracts.RunnerCodexCliVersionDto? sample, DateTimeOffset now) => null;
        public string? LevelModel(AgentModelLevel level) => null;
        public Antiphon.SessionRunner.Contracts.CodexCliVersion? MinimumCliVersionForModel(string? model) => null;
        public bool PinsWarmModel(AgentModelLevel level) => false;
        public AgentKindRunnerAdmission RunnerAdmission => AgentKindRunnerAdmission.None;
        public bool SupportsPinnedInstructions => false;
        public AgentTuiRunnerProfile? TuiRunnerProfile(IReadOnlyList<string>? profileArguments) => null;
        public AgentKindSpecialistSupport Specialist => AgentKindSpecialistSupport.None;
        public string? RunnerAuthProvider => null;
        public bool RunnerAuthProbeEnabled(Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry entry) => false;
        public Antiphon.Server.Application.Exceptions.ProviderSignInRequiredException? RunnerSignInRequired(
            Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry entry, string runnerId) => null;
        public IReadOnlyList<string> RunnerRefusedCredentialEnvNames => [];
        public AgentKindRunnerHome? RunnerHome(Antiphon.Server.Application.Settings.PhoneHomeRunnerEntry entry) => null;
        public string? TranscriptFormat => null;
        public AgentKindRunnerVersionLine? RunnerVersionLine => null;
    }

    private sealed class ThrowingSessionRunnerClient : ISessionRunnerClient
    {
        public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SessionRunnerSessionDto>>([]);

        public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task SendInputAsync(Guid sessionId, string input, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid sessionId, DateTime expectedAcceptedStartedAt, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(sessionId, false, KillGenerationOutcomes.Missing, null));

        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId, RunnerTranscriptRangeRequest request, CancellationToken ct) =>
            Task.FromResult<RunnerTranscriptRangePage?>(null);

        public Task<HerdrPlacementCheckResult> CheckHerdrPlacementAsync(HerdrPlacementCheckRequest request, CancellationToken ct) =>
            Task.FromResult(new HerdrPlacementCheckResult("create"));
    }
}
