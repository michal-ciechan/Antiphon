using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

public sealed class PhoneHomeLaunchPolicy
{
    private readonly PhoneHomeRunnerSettings _settings;
    private readonly IAgentKindIntegrations _kindIntegrations;

    public PhoneHomeLaunchPolicy(IOptions<PhoneHomeRunnerSettings> settings, IAgentKindIntegrations? kindIntegrations = null)
    {
        _settings = settings.Value;
        _kindIntegrations = kindIntegrations ?? AgentKindIntegrations.Default;
    }

    /// <summary>
    /// CARD-0490's one pinned cardless agent. Kept as its own predicate because that agent keeps
    /// its exact projection (grok at <see cref="PhoneHomeRunnerSettings.RunnerWorkspace"/>, no
    /// worktree, no task) even on a runner that now also carries a pool.
    /// </summary>
    public bool IsPinnedAgent(Guid agentId) =>
        agentId != Guid.Empty && PhoneHomeRunnerCatalog.Resolve(_settings)
            .Any(runner => runner.Entry.StandingAgentId == agentId);

    /// <summary>
    /// CARD-0604 D-2/D-14. Any agent whose row names the allowed runner: the pinned agent, an
    /// operator-created named agent with <c>RunnerId</c> set, or a pool delegate the dispatcher
    /// created for a runner-bound task. Everything the runner refuses is refused for all of them.
    /// </summary>
    public bool IsRunnerBound(Agent agent) =>
        IsPinnedAgent(agent.Id) || IsRunnerBound(agent.RunnerId);

    public bool IsRunnerBound(string? runnerId) =>
        _settings.Enabled
        && !string.IsNullOrWhiteSpace(runnerId)
        && PhoneHomeRunnerCatalog.Resolve(_settings)
            .Any(runner => string.Equals(runner.Id, runnerId.Trim(), StringComparison.Ordinal));

    /// <summary>The configured entry for a pinned agent, or the agent's own runner id.</summary>
    public string? BoundRunnerId(Agent agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.RunnerId) && IsRunnerBound(agent.RunnerId))
            return agent.RunnerId.Trim();
        return PhoneHomeRunnerCatalog.Resolve(_settings)
            .FirstOrDefault(runner => runner.Entry.StandingAgentId == agent.Id && agent.Id != Guid.Empty)?.Id;
    }

    /// <summary>
    /// CARD-2781. Why <paramref name="agent"/> cannot resume <paramref name="session"/>: the session is
    /// routed to the runner it recorded, while the launch carries the settings of the runner the agent is
    /// bound to now, and the conversation's transcript and provider state exist only on the first. Null
    /// when both are the same place, and for a recorded id that is not configured (that launch reaches no runner).
    /// An agent's runner changes only through configuration, so the text says that and not "move the agent".
    /// <paramref name="earlierOnCurrent"/>: the agent has another conversation that can be resumed where it is now.
    /// </summary>
    public string? RunnerMoveRefusal(Agent agent, AgentSession session, bool earlierOnCurrent = false)
    {
        var recorded = RecordedRunnerId(session);
        if (recorded is not null && !IsRunnerBound(recorded))
            return null;
        var current = BoundRunnerId(agent);
        if (string.Equals(recorded, current, StringComparison.Ordinal))
            return null;
        var from = recorded ?? RunnerPlatformWire.DesktopId;
        var to = current ?? RunnerPlatformWire.DesktopId;
        return $"Conversation {session.Id:D} is on runner '{from}', but the agent now launches on runner '{to}'. "
            + $"It was not resumed and is kept. Start fresh on '{to}'"
            + (earlierOnCurrent ? $", or select an earlier conversation from '{to}'. " : ". ")
            + $"To use this one again, restore the agent's runner configuration (pin or runner entry) to '{from}', then retry.";
    }

    public bool RecordedOnCurrentRunner(Agent agent, AgentSession session) =>
        string.Equals(RecordedRunnerId(session), BoundRunnerId(agent), StringComparison.Ordinal);

    private static string? RecordedRunnerId(AgentSession session) =>
        string.IsNullOrWhiteSpace(session.RunnerId) ? null : session.RunnerId.Trim();

    public bool AllowsDelegatedTasks(string? runnerId) =>
        IsRunnerBound(runnerId) && EntryFor(runnerId).AllowDelegatedTasks;

    public string AllowedRunnerId => _settings.AllowedRunnerId;
    public bool AllowDelegatedTasks =>
        PhoneHomeRunnerCatalog.Resolve(_settings) is { Count: 1 } one
            ? one[0].Entry.AllowDelegatedTasks
            : _settings.Enabled && _settings.AllowDelegatedTasks;

    /// <summary>
    /// CARD-0744. The entry of the runner a task or session is bound to. A kind's runner sign-in
    /// preflight reads it (<see cref="IAgentKindIntegration.RunnerAuthProbeEnabled"/>). An id that is
    /// no longer configured gives the same entry as no id: the single
    /// resolved runner, else the legacy flat settings.
    /// </summary>
    public PhoneHomeRunnerEntry RunnerEntryFor(string? runnerId) => EntryFor(runnerId);

    public string ChildGrokHomeFor(string? runnerId) => EntryFor(runnerId).ChildGrokHome;
    public string ChildClaudeHomeFor(string? runnerId) => EntryFor(runnerId).ChildClaudeHome;
    public string ChildCodexHomeFor(string? runnerId) => EntryFor(runnerId).ChildCodexHome;
    public string RunnerWorkspaceFor(string? runnerId) => EntryFor(runnerId).RunnerWorkspace;
    public string RunnerRepositoryFor(string? runnerId) => EntryFor(runnerId).RunnerRepository;
    public bool ClaudeAuthProbeEnabledFor(string? runnerId) => EntryFor(runnerId).ClaudeAuthProbeEnabled;

    private PhoneHomeRunnerEntry EntryFor(string? runnerId)
    {
        var resolved = PhoneHomeRunnerCatalog.Resolve(_settings);
        if (!string.IsNullOrWhiteSpace(runnerId))
        {
            var match = resolved.FirstOrDefault(runner =>
                string.Equals(runner.Id, runnerId.Trim(), StringComparison.Ordinal));
            if (match is not null)
                return match.Entry;
        }

        if (resolved.Count == 1)
            return resolved[0].Entry;
        return PhoneHomeRunnerCatalog.FromLegacy(_settings);
    }

    /// <summary>
    /// The kinds a runner takes without anyone having named it: default placement (CARD-0659) and
    /// every automatic or rerouted kind move onto a runner-bound task. Named agents stay here.
    /// Codex workers use <see cref="IsWorkerAdmittedKind"/> and are not named agents.
    /// </summary>
    public static bool IsAdmittedKind(AgentKind kind) => kind is AgentKind.Grok or AgentKind.ClaudeCode;

    /// <summary>
    /// CARD-0710 D-10. Worker tasks of these kinds may be placed on a runner. Named agents stay on
    /// <see cref="IsAdmittedKind"/>; this helper does not admit a Codex named agent.
    /// </summary>
    public static bool IsWorkerAdmittedKind(AgentKind kind) =>
        // Static: the integration's runner admission (Codex) comes from the Default registry.
        IsAdmittedKind(kind) || AgentKindIntegrations.Default.For(kind).RunnerAdmission.AdmitsWorkerTasks;

    /// <summary>
    /// Kinds a delegated Worktree task may run on a runner. Codex workers are included; named
    /// agents, orchestrators and SourceLanding keep their own gates.
    /// </summary>
    public static bool IsExplicitRunnerTaskKind(AgentKind kind) => IsWorkerAdmittedKind(kind);

    public void RefuseUnsupportedStart(
        Agent agent,
        bool cardStart,
        bool delegatedTask,
        bool worktree,
        bool sourceLanding,
        bool onAgent,
        SessionBackend backend,
        AgentKind kind,
        string? customWrapper,
        bool remoteControl = false)
    {
        if (!IsRunnerBound(agent))
            return;
        if (!_settings.Enabled)
            throw new ConflictException("Phone-home runner is disabled.", "phone_home_disabled");

        var pinned = IsPinnedAgent(agent.Id);

        // Refused for every runner-bound agent, pinned or pooled. A card start binds the session
        // to board work with a desktop working directory; OnAgent hands an existing process work
        // it was not launched for; a custom wrapper is a host path the image does not own.
        if (cardStart)
            throw new ConflictException("A runner-bound agent cannot start card work.", "phone_home_card_refused");
        if (onAgent)
            throw new ConflictException("A runner-bound agent cannot accept OnAgent work.", "phone_home_onagent_refused");
        if (!string.IsNullOrWhiteSpace(customWrapper))
            throw new ConflictException("Custom wrappers are refused for the phone-home projection.", "phone_home_wrapper_refused");
        if (backend != SessionBackend.PtyHost)
            throw new ConflictException("A runner-bound agent must use PtyHost.", "phone_home_backend_refused");
        if (kind == AgentKind.ClaudeCode && remoteControl)
            throw new ConflictException("Remote control is refused for runner-bound Claude Code.", "phone_home_remote_control_refused");

        if (pinned)
        {
            // CARD-0490's pinned agent keeps its narrower shape exactly as it was: one cardless
            // Grok session at /work, no tasks, no worktree, no SourceLanding.
            if (delegatedTask)
                throw new ConflictException("The pinned phone-home agent cannot run delegated tasks.", "phone_home_task_refused");
            if (worktree)
                throw new ConflictException("The pinned phone-home agent cannot use worktrees.", "phone_home_worktree_refused");
            if (sourceLanding)
                throw new ConflictException("The pinned phone-home agent cannot use SourceLanding.", "phone_home_sourcelanding_refused");
            if (agent.IsPoolDelegate || agent.AlwaysOn)
                throw new ConflictException("The pinned phone-home agent must be named, non-pool, and not AlwaysOn.", "phone_home_pool_refused");
            if (kind != AgentKind.Grok)
                throw new ConflictException("The pinned phone-home agent must be Grok.", "phone_home_kind_refused");
            EnsureExactHostRoot(agent.WorkingDirectory, BoundRunnerId(agent));
            return;
        }

        // CARD-0604: a runner-bound named or pool agent.
        if (delegatedTask)
        {
            if (!EntryFor(agent.RunnerId).AllowDelegatedTasks)
                throw new ConflictException("Delegated tasks are not enabled for the phone-home runner.", "phone_home_task_refused");
            if (!worktree)
                throw new ConflictException("A runner-bound task must use a Worktree workspace.", "phone_home_worktree_refused");
            if (!IsExplicitRunnerTaskKind(kind))
                throw new ConflictException("A runner-bound task must be Grok, Claude Code or Codex.", "phone_home_kind_refused");
            // CARD-0660: Codex runs ordinary Worker tasks on the runner; runner-side SourceLanding
            // custody is not part of its admission.
            if (sourceLanding && _kindIntegrations.For(kind).RunnerAdmission.RefusesSourceLanding)
                throw new ConflictException($"A runner-bound {kind} task cannot use SourceLanding.", "phone_home_kind_refused");
            // CARD-0604 D-19 (Cut B) / CARD-0659: a runner-bound SourceLanding Mutation is a
            // supported shape. Create admits it only as a Mutation after asking THIS runner for
            // custody (SourceLandingAdmission.RequireSupportAsync), the dispatcher launches it into
            // the runner-side snapshot with its binding, and Project keeps that binding. Refusing
            // it here too left every admitted remote Mutation to fail at launch.
            if (agent.AlwaysOn)
                throw new ConflictException("A runner-bound task agent cannot be AlwaysOn.", "phone_home_pool_refused");
            return;
        }

        // A runner-bound NAMED agent: Grok, or Raw with an image-owned executable (D-2). This is
        // the shape the server2 acceptance cases use.
        if (!IsAdmittedKind(kind) && kind != AgentKind.Raw)
            throw new ConflictException("A runner-bound named agent must be Grok, Claude Code or Raw.", "phone_home_kind_refused");
        if (worktree)
            throw new ConflictException("A runner-bound named agent cannot use worktrees.", "phone_home_worktree_refused");
        if (sourceLanding)
            throw new ConflictException("A runner-bound named agent cannot use SourceLanding.", "phone_home_sourcelanding_refused");
        if (agent.IsPoolDelegate || agent.AlwaysOn)
            throw new ConflictException("A runner-bound named agent must be named, non-pool, and not AlwaysOn.", "phone_home_pool_refused");
    }

    /// <summary>The host root is the one of <paramref name="runnerId"/>, the runner the agent launches on (CARD-0744).</summary>
    public void EnsureExactHostRoot(string hostCwd, string? runnerId)
    {
        var configured = CanonicalHost(EntryFor(runnerId).HostWorkspaceRoot);
        var actual = CanonicalHost(hostCwd);
        if (!string.Equals(configured, actual, StringComparison.OrdinalIgnoreCase))
            throw new ConflictException("Only the configured host workspace root maps to /work.", "phone_home_cwd_refused");
    }

    public AgentLaunchSpec Project(AgentLaunchSpec spec, Agent agent) => Project(spec, agent, null);

    /// <summary>
    /// Projects a desktop launch spec onto the runner. <paramref name="runnerCwd"/> is the mirror
    /// worktree for a runner-bound task (CARD-0604 D-15); a named agent projects to
    /// <see cref="PhoneHomeRunnerSettings.RunnerWorkspace"/>.
    /// </summary>
    public AgentLaunchSpec Project(AgentLaunchSpec spec, Agent agent, string? runnerCwd)
    {
        if (!IsRunnerBound(agent))
            return spec;

        var pinned = IsPinnedAgent(agent.Id);
        var runnerId = BoundRunnerId(agent);
        if (pinned)
            EnsureExactHostRoot(agent.WorkingDirectory, runnerId);

        if (spec.Kind == AgentKind.ClaudeCode)
        {
            foreach (var name in new[] { "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN_FILE_DESCRIPTOR", "CCR_OAUTH_TOKEN_FILE" })
            {
                if (spec.Env.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)))
                    throw new ConflictException($"Credential environment name {name} is refused for runner-bound Claude Code.", "phone_home_env_refused");
            }
        }

        // A kind's own credential names (Codex, CARD-0660 D-8: IAgentKindIntegration) are refused
        // by name whatever the value, including empty. The value never enters the message.
        var integration = _kindIntegrations.For(spec.Kind);
        foreach (var name in integration.RunnerRefusedCredentialEnvNames)
        {
            if (spec.Env.Keys.Any(key => string.Equals(key, name, StringComparison.OrdinalIgnoreCase)))
                throw new ConflictException($"Credential environment name {name} is refused for runner-bound {spec.Kind}.", "phone_home_env_refused");
        }

        var entry = EntryFor(runnerId);
        var env = new Dictionary<string, string>(spec.Env, StringComparer.Ordinal)
        {
            ["GROK_HOME"] = entry.ChildGrokHome,
            ["CLAUDE_CONFIG_DIR"] = entry.ChildClaudeHome,
            ["ANTIPHON_API"] = entry.CallbackOrigin,
        };
        if (integration.RunnerHome(entry) is { } home)
        {
            // CARD-0660 D-3: the runner's own home, never a desktop one in any spelling.
            foreach (var key in env.Keys.Where(key => string.Equals(key, home.Variable, StringComparison.OrdinalIgnoreCase)).ToArray())
                env.Remove(key);
            env[home.Variable] = home.Path;
        }

        var exe = ProjectExe(spec.Exe, agent, pinned, entry);
        var cwd = string.IsNullOrWhiteSpace(runnerCwd) ? entry.RunnerWorkspace : runnerCwd;

        return spec with
        {
            Exe = exe,
            Cwd = cwd,
            Env = env,
            MemoryLimitMb = 0,
            Backend = SessionBackend.PtyHost,
            Herdr = null,
            // CARD-0604 D-19 (Cut B). The runner now holds a binding, so a projected launch keeps
            // the one the reservation made. It is not re-created or adjusted here: the runner
            // admits it only when its backend and store are the runner's own (G-37), and a
            // projection that quietly dropped it would turn a tracked Mutation into an untracked
            // session with a reserved execution nothing can resolve.
        };
    }

    private string ProjectExe(string specExe, Agent agent, bool pinned, PhoneHomeRunnerEntry entry)
    {
        // The desktop spells its paths with backslashes; take the file name the same way on any host.
        var fileName = Path.GetFileName(specExe.Replace('\\', '/'));
        if (string.Equals(fileName, "grok.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "grok", StringComparison.OrdinalIgnoreCase))
            return "grok";
        if (!pinned && (string.Equals(fileName, "claude.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "claude", StringComparison.OrdinalIgnoreCase)))
            return "claude";
        // CARD-0660 D-7: the desktop's standard Codex (the npm codex.cmd shim, codex.exe or a bare
        // codex) is the image's native /usr/local/bin/codex. A different file name is not Codex.
        if (!pinned && (string.Equals(fileName, "codex.cmd", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "codex.exe", StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, "codex", StringComparison.OrdinalIgnoreCase)))
            return "codex";
        if (pinned)
            throw new ConflictException("Only the standard grok.exe definition may project to Linux.", "phone_home_wrapper_refused");

        // A runner-bound Raw agent may name an image-owned executable, and only one: the allow
        // list is the image's own, not the desktop's, and a host path that happens to end in the
        // same file name is not the same program.
        // A native Windows runner's allow list is drive-rooted; compare it slash-normalized and
        // case-insensitively (its filesystem folds case) and project the runner's own spelling.
        var posix = specExe.Replace('\\', '/');
        var match = entry.RawExeAllowList.FirstOrDefault(allowed =>
            RunnerPathForm.IsWindowsAbsolute(allowed)
                ? string.Equals(allowed.Replace('\\', '/'), posix, StringComparison.OrdinalIgnoreCase)
                : string.Equals(allowed, posix, StringComparison.Ordinal));
        if (match is not null)
            return match;
        throw new ConflictException(
            "Only an image-owned executable may project to the phone-home runner.",
            "phone_home_wrapper_refused");
    }

    public static string CanonicalHost(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";
        try
        {
            return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path.TrimEnd('/', '\\');
        }
    }
}
