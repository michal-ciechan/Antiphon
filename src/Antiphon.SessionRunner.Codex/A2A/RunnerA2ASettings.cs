namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// SessionRunner:A2A. An optional Agent2Agent endpoint backed by headless Grok (<c>grok -p</c>), Codex
/// (<c>codex exec</c>) and Claude Code (<c>claude -p</c>) turns. Off by default; nothing else in the runner reads these
/// settings.
/// </summary>
public sealed class RunnerA2ASettings
{
    public const string SectionName = "SessionRunner:A2A";
    public const string GrokAgent = "grok";
    public const string CodexAgent = "codex";
    public const string ClaudeAgent = "claude";
    public static readonly string[] Sandboxes = ["read-only", "workspace-write", "danger-full-access"];
    public static readonly string[] KnownAgents = [GrokAgent, CodexAgent, ClaudeAgent];

    /// <summary>The <c>--effort</c> levels Claude Code 2.1.354 accepts. It ignores any other value without a warning.</summary>
    public static readonly string[] ClaudeEfforts = ["low", "medium", "high", "xhigh", "max"];

    public bool Enabled { get; set; }

    /// <summary>JSON-RPC route. The agent card is served at /.well-known/agent-card.json.</summary>
    public string Path { get; set; } = "/a2a";

    /// <summary>Base URL advertised in the agent card. Defaults to the first --urls entry.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>Default working directory for new contexts, and the root that antiphon.cwd must stay under.</summary>
    public string? WorkspaceRoot { get; set; }

    /// <summary>
    /// The agents this endpoint serves, comma-separated (<c>grok</c>, <c>codex</c>, <c>claude</c>). A message picks one
    /// with the <c>antiphon.agent</c> metadata key; without it a new context gets <see cref="DefaultAgent"/>.
    /// </summary>
    public string Agents { get; set; } = "grok,codex,claude";

    /// <summary>The agent of a new context whose first message names none.</summary>
    public string DefaultAgent { get; set; } = GrokAgent;

    /// <summary>
    /// What the agent may do: <c>read-only</c>, <c>workspace-write</c> or <c>danger-full-access</c>. Codex takes it as its
    /// <c>sandbox_mode</c>; Grok maps it to a permission mode and sandbox profile (<see cref="GrokSandbox"/>); Claude maps
    /// it to a permission mode.
    /// </summary>
    public string Sandbox { get; set; } = "read-only";

    /// <summary>Codex model (<c>-m</c>). Unset uses Codex's default.</summary>
    public string? Model { get; set; }
    public string CodexExecutable { get; set; } = "codex";

    /// <summary>CODEX_HOME for the turns. Unset keeps the runner's own environment (the signed-in user's Codex home).</summary>
    public string? CodexHome { get; set; }

    /// <summary>The grok CLI (native grok.exe on Windows).</summary>
    public string GrokExecutable { get; set; } = "grok";

    /// <summary>Grok model (<c>-m</c>). Unset uses Grok's default.</summary>
    public string? GrokModel { get; set; }

    /// <summary>Grok <c>--reasoning-effort</c>. Unset uses Grok's default.</summary>
    public string? GrokReasoningEffort { get; set; }

    /// <summary>
    /// GROK_HOME for the turns and the sign-in check (<c>auth.json</c> there). Unset keeps the runner's own environment:
    /// GROK_HOME if set, else <c>~/.grok</c>.
    /// </summary>
    public string? GrokHome { get; set; }

    /// <summary>
    /// Grok <c>--sandbox</c> profile (<c>off</c>, <c>workspace</c>, <c>read-only</c>, <c>strict</c> or a custom one).
    /// Unset derives it from <see cref="Sandbox"/>: none for read-only (the permission mode already refuses writes),
    /// <c>workspace</c> for workspace-write, <c>off</c> for danger-full-access.
    /// </summary>
    public string? GrokSandbox { get; set; }

    /// <summary>Grok <c>--max-turns</c> per A2A task. Unset leaves Grok's own limit.</summary>
    public int? GrokMaxTurns { get; set; }

    /// <summary>The claude CLI (native claude.exe on Windows).</summary>
    public string ClaudeExecutable { get; set; } = "claude";

    /// <summary>Claude <c>--model</c> (<c>opus</c>, <c>sonnet</c>, a full model id). Unset uses Claude Code's default.</summary>
    public string? ClaudeModel { get; set; }

    /// <summary>Claude <c>--effort</c>, one of <see cref="ClaudeEfforts"/>. Unset uses Claude Code's default.</summary>
    public string? ClaudeEffort { get; set; }

    /// <summary>Claude <c>--max-turns</c> per A2A task. Unset leaves Claude Code without a limit.</summary>
    public int? ClaudeMaxTurns { get; set; }

    /// <summary>
    /// CLAUDE_CONFIG_DIR for the turns: where Claude Code keeps its sign-in, settings and sessions. Unset keeps the
    /// runner's own environment (CLAUDE_CONFIG_DIR if set, else <c>~/.claude</c>).
    /// </summary>
    public string? ClaudeConfigDir { get; set; }

    public int MaxConcurrentTurns { get; set; } = 2;
    public int TurnTimeoutMinutes { get; set; } = 30;

    /// <summary>Idle contexts beyond this are forgotten, least recently used first (per agent).</summary>
    public int MaxContexts { get; set; } = 1000;

    /// <summary>
    /// Lets a new context continue an existing Codex thread (antiphon.codex.threadId), Grok session
    /// (antiphon.grok.sessionId) or Claude session (antiphon.claude.sessionId), including the user's own interactive
    /// sessions. Off by default.
    /// </summary>
    public bool AllowThreadAttach { get; set; }

    /// <summary>File holding a bearer token. Set, every A2A request must carry it; unset, only loopback callers are served.</summary>
    public string? BearerTokenFile { get; set; }

    /// <summary>The configured agents, lower case, in order, without duplicates.</summary>
    public IReadOnlyList<string> AgentNames =>
        Agents.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(name => name.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary><see cref="DefaultAgent"/>, lower case.</summary>
    public string DefaultAgentName => (DefaultAgent ?? "").Trim().ToLowerInvariant();

    public bool Serves(string agent) => AgentNames.Contains(agent, StringComparer.Ordinal);

    public void Validate()
    {
        if (!Enabled) return;
        if (string.IsNullOrWhiteSpace(Path) || !Path.StartsWith('/'))
            throw new InvalidOperationException($"{SectionName}:Path must start with '/'.");
        if (string.IsNullOrWhiteSpace(WorkspaceRoot) || !System.IO.Path.IsPathFullyQualified(WorkspaceRoot))
            throw new InvalidOperationException($"{SectionName}:WorkspaceRoot must be a fully qualified directory.");
        if (!Directory.Exists(WorkspaceRoot))
            throw new InvalidOperationException($"{SectionName}:WorkspaceRoot '{WorkspaceRoot}' does not exist.");
        if (!Sandboxes.Contains(Sandbox, StringComparer.Ordinal))
            throw new InvalidOperationException($"{SectionName}:Sandbox must be one of {string.Join(", ", Sandboxes)}.");
        if (AgentNames.Count == 0 || AgentNames.Any(name => !KnownAgents.Contains(name, StringComparer.Ordinal)))
            throw new InvalidOperationException($"{SectionName}:Agents must list one or more of {string.Join(", ", KnownAgents)}.");
        if (!Serves(DefaultAgentName))
            throw new InvalidOperationException($"{SectionName}:DefaultAgent '{DefaultAgent}' must be one of Agents ({string.Join(", ", AgentNames)}).");
        if (Serves(CodexAgent) && string.IsNullOrWhiteSpace(CodexExecutable))
            throw new InvalidOperationException($"{SectionName}:CodexExecutable is required.");
        if (Serves(GrokAgent) && string.IsNullOrWhiteSpace(GrokExecutable))
            throw new InvalidOperationException($"{SectionName}:GrokExecutable is required.");
        if (GrokMaxTurns is < 1)
            throw new InvalidOperationException($"{SectionName}:GrokMaxTurns must be at least 1.");
        if (Serves(ClaudeAgent) && string.IsNullOrWhiteSpace(ClaudeExecutable))
            throw new InvalidOperationException($"{SectionName}:ClaudeExecutable is required.");
        if (ClaudeEffort is not null && !ClaudeEfforts.Contains(ClaudeEffort, StringComparer.Ordinal))
            throw new InvalidOperationException($"{SectionName}:ClaudeEffort must be one of {string.Join(", ", ClaudeEfforts)}.");
        if (ClaudeMaxTurns is < 1)
            throw new InvalidOperationException($"{SectionName}:ClaudeMaxTurns must be at least 1.");
        if (MaxConcurrentTurns < 1)
            throw new InvalidOperationException($"{SectionName}:MaxConcurrentTurns must be at least 1.");
        if (TurnTimeoutMinutes < 1)
            throw new InvalidOperationException($"{SectionName}:TurnTimeoutMinutes must be at least 1.");
        if (MaxContexts < 1)
            throw new InvalidOperationException($"{SectionName}:MaxContexts must be at least 1.");
        if (BearerTokenFile is not null && !File.Exists(BearerTokenFile))
            throw new InvalidOperationException($"{SectionName}:BearerTokenFile '{BearerTokenFile}' does not exist.");
    }

    public string? ReadBearerToken()
    {
        if (BearerTokenFile is null) return null;
        var token = File.ReadAllText(BearerTokenFile).Trim();
        if (token.Length < 16)
            throw new InvalidOperationException($"{SectionName}:BearerTokenFile must hold a token of at least 16 characters.");
        return token;
    }
}
