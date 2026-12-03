namespace Antiphon.FakeLlmApi;

/// <summary>
/// The ONLY sanctioned env/args builder for pointing a real CLI at FakeLlmApi.
/// Committed tests must not hand-roll stub env — safety decisions live here.
/// </summary>
public static class RealCliStubEnv
{
    public sealed record LaunchOverlay(
        IReadOnlyDictionary<string, string> Env,
        IReadOnlyList<string> Args);

    /// <summary>
    /// Claude: ANTHROPIC_BASE_URL + ANTHROPIC_API_KEY (x-api-key on the wire), isolated
    /// CLAUDE_CONFIG_DIR, plus ApplyClaudeEnvironmentDefaults values pre-applied.
    /// </summary>
    public static LaunchOverlay ForClaude(string baseUrl, string syntheticKey, string configDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(syntheticKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(configDir);

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANTHROPIC_BASE_URL"] = TrimTrailingSlash(baseUrl),
            ["ANTHROPIC_API_KEY"] = syntheticKey,
            ["CLAUDE_CONFIG_DIR"] = Path.GetFullPath(configDir),
            ["DISABLE_AUTOUPDATER"] = "1",
            ["CLAUDE_CODE_DISABLE_ALTERNATE_SCREEN"] = "1",
            // Nesting markers emptied so a canary launched under an Antiphon session does not
            // inherit a "already nested" refusal from the parent Claude.
            ["CLAUDECODE"] = "",
            ["CLAUDE_CODE_CHILD_SESSION"] = "",
            ["CLAUDE_CODE_SESSION_ID"] = "",
            ["CLAUDE_CODE_BRIDGE_SESSION_ID"] = "",
            ["CLAUDE_CODE_ENTRYPOINT"] = "",
        };

        return new LaunchOverlay(env, Array.Empty<string>());
    }

    /// <summary>
    /// Grok: BOTH base-URL vars at the stub. Chat redirect is GROK_CLI_CHAT_PROXY_BASE_URL
    /// (canonical). GROK_XAI_API_BASE_URL is defense-in-depth for the /api-key credential oracle
    /// ONLY — it is NOT a safe chat redirect (CARD-0168 decision 4). Never touches GROK_AUTH_PATH.
    /// </summary>
    public static LaunchOverlay ForGrok(string baseUrl, string syntheticKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(syntheticKey);

        var trimmed = TrimTrailingSlash(baseUrl);

        // Executable form of the GROK_XAI_API_BASE_URL ban: the chat-proxy var is mandatory.
        // A caller cannot construct a "safe-looking" overlay that omits it.
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["GROK_CLI_CHAT_PROXY_BASE_URL"] = trimmed,
            ["GROK_XAI_API_BASE_URL"] = trimmed,
            ["GROK_CODE_XAI_API_KEY"] = syntheticKey,
            ["GROK_TELEMETRY_ENABLED"] = "0",
            ["GROK_FEEDBACK_ENABLED"] = "0",
        };

        if (!env.ContainsKey("GROK_CLI_CHAT_PROXY_BASE_URL")
            || string.IsNullOrWhiteSpace(env["GROK_CLI_CHAT_PROXY_BASE_URL"]))
        {
            throw new InvalidOperationException(
                "GROK_CLI_CHAT_PROXY_BASE_URL is required. GROK_XAI_API_BASE_URL alone is a false " +
                "safety (redirects only /api-key; chat still hits real xAI). See CARD-0168.");
        }

        return new LaunchOverlay(env, Array.Empty<string>());
    }

    public sealed class CodexLaunchOverlay : IDisposable
    {
        private readonly CodexTestHome.OwnedHome _home;

        internal CodexLaunchOverlay(CodexTestHome.OwnedHome home, Dictionary<string, string> env, List<string> args)
        {
            _home = home;
            Env = env.AsReadOnly();
            Args = args.AsReadOnly();
        }

        public IReadOnlyDictionary<string, string> Env { get; }

        public IReadOnlyList<string> Args { get; }

        internal void WriteFixtureMarker(string nonce) => _home.WriteSeed("fixture-owner.txt", nonce, beforeSeedCreate: null);

        public void Dispose() => _home.Dispose();

        internal void Dispose(Action beforeDirectoryRemove) => _home.Dispose(beforeDirectoryRemove);
    }

    /// <summary>
    /// Creates and owns a unique disposable Codex home and the corresponding launch overlay.
    /// Keep the overlay alive until the child exits.
    /// </summary>
    public static CodexLaunchOverlay ForCodex(string baseUrl, string syntheticKey)
        => BuildCodexOverlay(baseUrl, syntheticKey, candidate: null, fixtureRoot: null,
            CodexTestHome.RuntimeInputs(), beforeSeedCreate: null, beforeHomeCreate: null);

    /// <summary>
    /// Codex: OPENAI_API_KEY plus the FIVE <c>-c</c> launch arguments
    /// (model_providers.stub.{{name,base_url,env_key,wire_api}} + model_provider=stub).
    /// Base URL for the provider includes <c>/v1</c> — Codex hits <c>/v1/models</c> and
    /// <c>/v1/responses</c> relative to that.
    /// </summary>
    /// <param name="baseUrl">The stub server base URL.</param>
    /// <param name="syntheticKey">The key the stub expects on the wire.</param>
    /// <param name="codexHome">A missing home leaf beneath the fixture root with an existing parent.</param>
    /// <param name="fixtureRoot">The existing temporary directory owned by this fixture.</param>
    public static CodexLaunchOverlay ForCodex(
        string baseUrl, string syntheticKey, string codexHome, DirectoryInfo fixtureRoot)
        => ForCodex(baseUrl, syntheticKey, codexHome, fixtureRoot, inputs: null);

    internal static CodexLaunchOverlay ForCodex(
        string baseUrl, string syntheticKey, string codexHome, DirectoryInfo fixtureRoot,
        CodexTestHomeInputs? inputs, Action<string>? beforeSeedCreate = null, Action? beforeHomeCreate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(codexHome);
        ArgumentNullException.ThrowIfNull(fixtureRoot);
        return BuildCodexOverlay(baseUrl, syntheticKey, codexHome, fixtureRoot,
            inputs ?? CodexTestHome.RuntimeInputs(), beforeSeedCreate, beforeHomeCreate);
    }

    private static CodexLaunchOverlay BuildCodexOverlay(
        string baseUrl, string syntheticKey, string? candidate, DirectoryInfo? fixtureRoot,
        CodexTestHomeInputs inputs, Action<string>? beforeSeedCreate, Action? beforeHomeCreate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(syntheticKey);
        candidate ??= Path.Combine(inputs.TempRoot, "antiphon-codex-stub-" + Guid.NewGuid().ToString("N"));

        var providerBase = TrimTrailingSlash(baseUrl);
        if (!providerBase.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            providerBase += "/v1";

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OPENAI_API_KEY"] = syntheticKey,
        };

        // Five -c overrides. Quoted values match the probe-confirmed launch line.
        var args = new List<string>
        {
            "-c", "model_providers.stub.name=\"Stub\"",
            "-c", $"model_providers.stub.base_url=\"{providerBase}\"",
            "-c", "model_providers.stub.env_key=\"OPENAI_API_KEY\"",
            "-c", "model_providers.stub.wire_api=\"responses\"",
            "-c", "model_provider=stub",
        };

        CodexTestHome.OwnedHome? home = null;
        try
        {
            home = CodexTestHome.OwnedHome.Create(candidate, fixtureRoot, inputs, beforeHomeCreate);
            SeedCodexHome(home, beforeSeedCreate);
            home.RequireNamedSeeds();
            home.RequireLaunchPath();
            env["CODEX_HOME"] = home.Path;
            var overlay = new CodexLaunchOverlay(home, env, args);
            home = null; // The returned overlay now owns the only cleanup authority.
            return overlay;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException("Could not exclusively seed the disposable test CODEX_HOME.");
        }
        finally
        {
            home?.Dispose();
        }
    }

    private static void SeedCodexHome(CodexTestHome.OwnedHome home, Action<string>? beforeSeedCreate)
    {
        const string auth = "auth.json", config = "config.toml";
        home.PreflightSeed(auth);
        home.PreflightSeed(config);

        // This unsigned fixture state enables Codex's ChatGPT-mode /models refresh.
        // The provider wire authorization still comes from the synthetic OPENAI_API_KEY.
        const string authContents = """
            {
              "auth_mode": "chatgpt",
              "tokens": {
                "id_token": "eyJhbGciOiJub25lIiwidHlwIjoiSldUIn0.eyJleHAiOjQxMDI0NDQ4MDAsImh0dHBzOi8vYXBpLm9wZW5haS5jb20vYXV0aCI6eyJjaGF0Z3B0X3BsYW5fdHlwZSI6InBybyIsImNoYXRncHRfdXNlcl9pZCI6InN0dWItdXNlciIsImNoYXRncHRfYWNjb3VudF9pZCI6InN0dWItYWNjb3VudCJ9fQ.stub-signature",
                "access_token": "eyJhbGciOiJub25lIiwidHlwIjoiSldUIn0.eyJleHAiOjQxMDI0NDQ4MDB9.stub-signature",
                "refresh_token": "stub-refresh-token",
                "account_id": "stub-account"
              },
              "last_refresh": "2026-01-01T00:00:00Z"
            }
            """;

        // CARD-0133 S0 (measured 2026-08-30, codex-cli 0.151.0): an isolated CODEX_HOME carries no
        // Windows sandbox decision, so the interactive TUI shows the "Set up the Codex agent sandbox"
        // prompt right after the trust decision (codex-rs/tui/src/lib.rs:
        // trust_decision_was_made && level == Disabled). Its default choice runs the ELEVATED setup
        // in-process — "Setting up sandbox... Input disabled until setup completes." — and the
        // composer never becomes usable. "unelevated" is a decision that needs no setup; the harness
        // launches with --dangerously-bypass-approvals-and-sandbox anyway. The operator's real
        // ~/.codex has `[windows] sandbox = "elevated"` with setup already completed, which is why
        // production sessions never see this.
        //
        // features.apps=false keeps the built-in `codex_apps` MCP client off: with the synthetic
        // ChatGPT auth above it would otherwise call the REAL ChatGPT backend and fail 401
        // ("Could not parse your authentication token"), printing "MCP startup incomplete" on the
        // boot screen. The /v1/models refresh the auth exists for is gated on auth mode, not apps.
        //
        // Codex edits this file in place when the trust prompt is accepted (adds [projects.*]);
        // the keys below survive that.
        const string configContents = """
            [windows]
            sandbox = "unelevated"

            [features]
            apps = false
            """;

        home.WriteSeed(auth, authContents, beforeSeedCreate);
        home.WriteSeed(config, configContents, beforeSeedCreate);
    }

    private static string TrimTrailingSlash(string url)
        => url.TrimEnd('/');
}
