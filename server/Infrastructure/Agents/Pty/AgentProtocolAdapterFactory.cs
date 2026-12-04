using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;

namespace Antiphon.Server.Infrastructure.Agents.Pty;

public sealed class AgentProtocolAdapterFactory : IAgentProtocolAdapterFactory
{
    private readonly IOptions<AgentRegistrySettings> _options;
    private readonly ISessionRunnerClient _sessionRunnerClient;
    private readonly ISessionRunnerDirectory? _directory;
    private readonly IOptions<SupervisionSettings>? _supervisionSettings;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly IOptions<Antiphon.SessionRunner.Contracts.GrokRulesSettings>? _rulesSettings;
    private readonly IAgentKindIntegrations _integrations;

    public AgentProtocolAdapterFactory(
        IOptions<AgentRegistrySettings> options,
        ISessionRunnerClient sessionRunnerClient,
        IOptions<SupervisionSettings>? supervisionSettings = null,
        ILoggerFactory? loggerFactory = null,
        IOptions<Antiphon.SessionRunner.Contracts.GrokRulesSettings>? rulesSettings = null,
        ISessionRunnerDirectory? directory = null,
        // Codex boundary: optional for hand-built harnesses, which get the registered runner registry
        // (AgentKindIntegrations.RunnerDefault, filled before first use; slice 13b).
        IAgentKindIntegrations? integrations = null)
    {
        _options = options;
        _sessionRunnerClient = sessionRunnerClient;
        _supervisionSettings = supervisionSettings;
        _loggerFactory = loggerFactory;
        _rulesSettings = rulesSettings;
        _directory = directory;
        _integrations = integrations ?? Antiphon.Server.Application.Services.AgentKindIntegrations.RunnerDefault;
    }

    public IAgentProtocolAdapter Create(AgentKind kind) => Create(kind, runnerId: null);

    public IAgentProtocolAdapter Create(AgentKind kind, string? runnerId)
    {
        var client = string.IsNullOrWhiteSpace(runnerId) || _directory is null
            ? _sessionRunnerClient
            : RemoteClient(_directory, runnerId);
        // Codex boundary: a kind with an integration creates its own adapter; the rest keep their arm.
        var integrated = _integrations.For(kind).CreateAdapter(
            new AgentAdapterContext(client, _options, _supervisionSettings, _loggerFactory, _rulesSettings));
        if (integrated is not null)
            return integrated;
        return kind switch
        {
            AgentKind.Raw => new RunnerRawAdapter(client),
            AgentKind.ClaudeCode => new RunnerClaudeAdapter(
                client, _options, _supervisionSettings,
                _loggerFactory?.CreateLogger<RunnerClaudeAdapter>()),
            AgentKind.OpenCode => new RunnerOpenCodeAdapter(client, _options),
            AgentKind.Grok => new RunnerGrokAdapter(
                client, _options, _supervisionSettings,
                _loggerFactory?.CreateLogger<RunnerGrokAdapter>(), _rulesSettings),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, $"No adapter is registered for AgentKind '{kind}'."),
        };
    }

    /// <summary>
    /// CARD-0679 D-6: a remote adapter routes every call to the runner's current connection, so it
    /// follows a reconnect. Resolving once here keeps today's refusal of an adapter for a runner
    /// that is unavailable at creation.
    /// </summary>
    private static ISessionRunnerClient RemoteClient(ISessionRunnerDirectory directory, string runnerId)
    {
        var resolved = directory.Resolve(runnerId);
        return ReferenceEquals(resolved, directory.Local)
            ? resolved
            : new RunnerScopedSessionRunnerClient(directory, runnerId);
    }
}
