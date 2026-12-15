using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.FakeCodex;

/// <summary>
/// Herdr/Codex extraction slice 18: a deterministic stand-in for the interactive Codex TUI, NOT a visual emulator. It
/// models only what the Codex contract suite (Antiphon.Agents.Codex.Tests, <c>CodexContractTests</c> and
/// <c>CodexComposerContractTests</c>) asserts, and the same rows run against the real CLI, so a red real row means this
/// fake (and every test written against it) models a Codex that no longer exists.
///
/// CLI modelled:
///  * <c>--version</c> / <c>-V</c> prints <c>codex-cli 0.170.0</c>, the measured banner shape
///    <c>CodexCliVersion.ParseBanner</c> reads (the same shape CodexVersionChild prints).
///  * <c>-c key=value</c> / <c>--config key=value</c> overrides: <c>model_provider</c> and
///    <c>model_providers.&lt;name&gt;.{base_url,env_key}</c> (the RealCliStubEnv.ForCodex and endpoint-projection shape),
///    <c>disable_paste_burst</c> and <c>model_reasoning_effort</c>. Every other key is accepted and ignored.
///  * <c>--model</c> / <c>-m</c>, <c>--cd</c> / <c>-C</c>; <c>--no-alt-screen</c> and
///    <c>--dangerously-bypass-approvals-and-sandbox</c> are accepted and ignored. Any other argument is ignored with
///    <c>fakecodex: ignoring unknown argument &lt;x&gt;</c> on stderr and in a sidecar beside the rollout, so a flag
///    production adds cannot fail a main-suite test with a usage error. Limitation: the fake cannot tell whether an
///    unknown flag takes a value, so a separate value token is ignored (and logged) as one more unknown argument.
///  * <c>CODEX_HOME</c> is required: the fake refuses to start without it rather than touch a real Codex home.
///
/// TUI modelled (CodexComposerCanaryTests' measured list, codex-cli 0.147.0, and CARD-0133):
///  * A per-cwd trust dialog (v0.156 wording) on a cwd CODEX_HOME/config.toml does not trust; Enter or "1" trusts and
///    records <c>[projects.'&lt;cwd&gt;'] trust_level = "trusted"</c>, "2" or Esc quits.
///  * The idle frame CodexStartupScreen classifies Ready: banner, composer row, footer <c>GPT-x effort · cwd</c>. As in
///    codex-cli 0.177 (CARD-2437), the composer is drawn between two full-width U+2500 rules, the lower one directly
///    over the footer.
///  * Paste burst (on unless <c>disable_paste_burst=true</c>): a CR within 120 ms of typed text is folded to a newline
///    and extends the window, so a same-write trailing CR is not Enter and a raw CRLF doubles to LF LF. A typed burst of
///    1024 characters or more holds the first Enter after it (that Enter only commits the burst); the next submits.
///    With <c>disable_paste_burst=true</c> every CR is Enter.
///  * A typed LF is a literal newline; a bracketed paste lands whole with its newlines.
///  * Enter on an empty composer submits nothing; the composer is trimmed on submit.
///  * The composer renders its text wrapped (continuation rows indented two spaces), so a typed pointer is readable
///    whole on screen before Enter (CodexPointerComposerEvidence).
///  * While a turn runs, <c>Working (Ns • esc to interrupt)</c> is on screen and Enter submits nothing.
///
/// Rollout modelled (the thread-item dialect CodexTranscriptNormalizer and CodexRolloutProbe read): created lazily at
/// the first submit under <c>CODEX_HOME/sessions/YYYY/MM/DD/rollout-&lt;local-ts&gt;-&lt;uuid&gt;.jsonl</c>, held open
/// with shared read and delete, a <c>session_meta</c> (cwd, originator codex-tui) first, then per turn
/// <c>task_started</c>, <c>item_completed{UserMessage}</c>, <c>item_completed{AgentMessage, phase final_answer}</c> and
/// <c>task_complete</c> (with <c>error</c> and no message when the provider fails).
///
/// Model: with a configured provider it calls <c>GET {base_url}/models</c> at startup and
/// <c>POST {base_url}/responses</c> per turn (Bearer from the provider's env_key, the user prompt as an
/// <c>input_text</c>), and the reply is the text the provider streamed back (FakeLlmApiServer's Responses SSE). With no
/// provider the reply is <c>ANTIPHON_FAKE_CODEX_REPLY</c> or <c>ok</c>, so the fake is scriptable without any model.
///
/// Known differences from real codex-cli 0.177.4 (CARD-2502; no test may require the fake-only side of any of them):
///  * Model list: the fake reads <c>GET {base_url}/models</c> at startup; the real CLI reads no provider model list
///    (0.170.0 and 0.177.4, measured 2026-12-15 on Linux for <c>codex exec</c> and an interactive turn, and on Windows
///    for the interactive TUI in Review 925f943b). The stub-proxy rows record the read and only check its Bearer.
///  * Trust dialog: the fake shows it on every cwd CODEX_HOME/config.toml does not trust; the real CLI shows none for a
///    bare non-git folder (CARD-2500), so the contract target's cwd is a git repository.
///  * Composer rules: the fake always draws the two full-width rules; real 0.177.4 on Windows draws them or blank rows
///    depending on the environment the launching shell passes down (Review 925f943b, CARD-2500).
/// </summary>
internal static class Program
{
    internal const string Version = "0.170.0";

    private static int Main(string[] args)
    {
        CodexOptions options;
        try
        {
            options = CodexOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine("fakecodex: " + ex.Message);
            return 2;
        }

        if (options.ShowVersion)
        {
            Console.Out.WriteLine("codex-cli " + Version);
            return 0;
        }

        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome) || !Directory.Exists(codexHome))
        {
            Console.Error.WriteLine("fakecodex: CODEX_HOME must name an existing directory; refusing to use a real Codex home.");
            return 2;
        }

        var cwd = Path.GetFullPath(options.Cwd ?? Environment.CurrentDirectory);
        Console.Error.Flush();
        ConsoleIo.EnableRaw();
        var app = new CodexApp(options, codexHome, cwd);
        return app.Run();
    }
}

/// <summary>The parsed command line.</summary>
internal sealed class CodexOptions
{
    public bool ShowVersion { get; private set; }
    public string Model { get; private set; } = "gpt-6.2-sol";
    public string? Cwd { get; private set; }
    public Dictionary<string, string> Config { get; } = new(StringComparer.Ordinal);

    public bool PasteBurst => !(Config.TryGetValue("disable_paste_burst", out var v)
        && string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));

    public string Effort => Config.TryGetValue("model_reasoning_effort", out var v) && v.Length > 0 ? v : "medium";

    /// <summary>(base url, bearer) when <c>model_provider</c> names a provider with a base URL.</summary>
    public (string BaseUrl, string? Bearer)? Provider
    {
        get
        {
            if (!Config.TryGetValue("model_provider", out var name) || name.Length == 0)
                return null;
            if (!Config.TryGetValue($"model_providers.{name}.base_url", out var baseUrl) || baseUrl.Length == 0)
                return null;
            string? bearer = null;
            if (Config.TryGetValue($"model_providers.{name}.env_key", out var envKey) && envKey.Length > 0)
                bearer = Environment.GetEnvironmentVariable(envKey);
            return (baseUrl.TrimEnd('/'), bearer);
        }
    }

    public static CodexOptions Parse(string[] args)
    {
        var o = new CodexOptions();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            switch (a)
            {
                case "--version":
                case "-V":
                    o.ShowVersion = true;
                    break;
                case "-c":
                case "--config":
                    o.AddConfig(Next(args, ref i, a));
                    break;
                case "-m":
                case "--model":
                    o.Model = Next(args, ref i, a);
                    break;
                case "-C":
                case "--cd":
                    o.Cwd = Next(args, ref i, a);
                    break;
                case "--no-alt-screen":
                case "--dangerously-bypass-approvals-and-sandbox":
                    break;
                default:
                    // Lenient on purpose: a flag production adds to the Codex launch must not turn a main-suite test
                    // on this fake (CodexProviderEndpointProjectionTests) red with a usage error. The fake cannot know
                    // whether an unknown flag takes a value, so each token is ignored on its own: a separate value
                    // ("--flag value") is logged and ignored as one more unknown argument, never consumed or parsed.
                    o.Ignored.Add(a);
                    Console.Error.WriteLine(IgnoredLine(a));
                    break;
            }
        }
        return o;
    }

    /// <summary>The arguments the parser did not model, in order (see <see cref="Parse"/>).</summary>
    public List<string> Ignored { get; } = new();

    public static string IgnoredLine(string argument) => "fakecodex: ignoring unknown argument " + argument;

    private void AddConfig(string pair)
    {
        var eq = pair.IndexOf('=');
        if (eq <= 0)
            throw new ArgumentException($"-c expects key=value, got '{pair}'");
        var value = pair[(eq + 1)..].Trim();
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];
        Config[pair[..eq].Trim()] = value;
    }

    private static string Next(string[] args, ref int i, string name)
    {
        if (i + 1 >= args.Length)
            throw new ArgumentException($"{name} needs a value");
        return args[++i];
    }
}

/// <summary>The session: trust gate, composer, turns, screen and rollout.</summary>
internal sealed class CodexApp
{
    private readonly CodexOptions _options;
    private readonly string _codexHome;
    private readonly string _cwd;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly System.Collections.Concurrent.BlockingCollection<(long AtMs, string Text)> _input = new();
    private readonly List<string> _history = new();
    private readonly Composer _composer;
    private readonly ModelClient? _model;
    private Rollout? _rollout;
    private Task<TurnResult>? _turn;
    private string? _turnId;
    private long _turnStartedMs;
    private long _lastWorkingSecond = -1;
    private volatile bool _eof;

    public CodexApp(CodexOptions options, string codexHome, string cwd)
    {
        _options = options;
        _codexHome = codexHome;
        _cwd = cwd;
        _composer = new Composer(options.PasteBurst);
        if (options.Provider is { } provider)
            _model = new ModelClient(provider.BaseUrl, provider.Bearer, options.Model);
    }

    public int Run()
    {
        StartReader();
        _model?.StartModelsProbe();

        if (!TrustStore.IsTrusted(_codexHome, _cwd) && !RunTrustDialog())
        {
            Screen.Write("\r\n");
            return 0;
        }

        Render();
        while (!_eof || _input.Count > 0)
        {
            if (_input.TryTake(out var chunk, 50))
            {
                foreach (var submitted in _composer.Feed(chunk.Text, chunk.AtMs, turnRunning: _turn is not null))
                    StartTurn(submitted);
                Render();
            }

            if (_turn is { IsCompleted: true } done)
            {
                FinishTurn(done.Result);
                Render();
            }
            else if (_turn is not null)
            {
                var second = (_clock.ElapsedMilliseconds - _turnStartedMs) / 1000;
                if (second != _lastWorkingSecond)
                {
                    _lastWorkingSecond = second;
                    Render();
                }
            }
        }

        _turn?.Wait(TimeSpan.FromSeconds(5));
        _rollout?.Dispose();
        return 0;
    }

    /// <summary>Returns true when the folder was trusted, false when the user quit.</summary>
    private bool RunTrustDialog()
    {
        Screen.Paint(Screen.TrustFrame(_cwd));
        while (!_eof || _input.Count > 0)
        {
            if (!_input.TryTake(out var chunk, 50))
                continue;
            foreach (var c in chunk.Text)
            {
                if (c is '\r' or '1')
                {
                    TrustStore.Trust(_codexHome, _cwd);
                    return true;
                }
                if (c is '2' or '\x1b')
                    return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Leaves the ignored arguments where a test that keeps the CODEX_HOME can read them after the pty screen has been
    /// redrawn: <c>fakecodex-&lt;rollout name&gt;.unknown-args.txt</c> beside the rollout (a name the Codex tailer's
    /// <c>rollout-*.jsonl</c> discovery never matches), one <see cref="CodexOptions.IgnoredLine"/> per argument.
    /// </summary>
    private void WriteIgnoredArgumentsSidecar(string rolloutPath)
    {
        if (_options.Ignored.Count == 0)
            return;
        var sidecar = Path.Combine(
            Path.GetDirectoryName(rolloutPath)!,
            "fakecodex-" + Path.GetFileNameWithoutExtension(rolloutPath) + ".unknown-args.txt");
        try
        {
            File.WriteAllLines(sidecar, _options.Ignored.Select(CodexOptions.IgnoredLine));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Diagnostic only: the stderr lines already carried the same text.
        }
    }

    private void StartTurn(string prompt)
    {
        if (_rollout is null)
        {
            _rollout = Rollout.Create(_codexHome, _cwd, _options.Model, Program.Version, _options.Provider is null ? "openai" : _options.Config["model_provider"]);
            WriteIgnoredArgumentsSidecar(_rollout.FilePath);
        }
        _turnId = Guid.CreateVersion7().ToString();
        _rollout.TaskStarted(_turnId);
        _rollout.UserMessage(_turnId, prompt);
        _history.Add("› " + FirstLine(prompt));
        _history.Add("");
        _turnStartedMs = _clock.ElapsedMilliseconds;
        _lastWorkingSecond = -1;
        _turn = _model is null
            ? Task.FromResult(new TurnResult(Environment.GetEnvironmentVariable("ANTIPHON_FAKE_CODEX_REPLY") ?? "ok", null))
            : _model.RunTurnAsync(prompt);
    }

    private void FinishTurn(TurnResult result)
    {
        var turnId = _turnId!;
        if (result.Error is null)
        {
            _rollout!.AgentMessage(turnId, result.Reply!);
            _rollout.TaskComplete(turnId, result.Reply, null);
            _history.Add("• " + FirstLine(result.Reply!));
        }
        else
        {
            _rollout!.TaskComplete(turnId, null, result.Error);
            _history.Add("■ " + FirstLine(result.Error));
        }
        var seconds = Math.Max(1, (_clock.ElapsedMilliseconds - _turnStartedMs) / 1000);
        _history.Add("");
        _history.Add($"  Worked for {seconds}s • {DateTime.Now:HH:mm}");
        _history.Add("");
        _turn = null;
        _turnId = null;
    }

    private void Render()
    {
        var working = _turn is null
            ? null
            : $"• Working ({(_clock.ElapsedMilliseconds - _turnStartedMs) / 1000}s • esc to interrupt)";
        Screen.Paint(Screen.SessionFrame(_cwd, _options.Model, _options.Effort, _history, working, _composer));
    }

    private void StartReader()
    {
        var reader = new Thread(() =>
        {
            var buf = new byte[8192];
            var decoder = Encoding.UTF8.GetDecoder();
            var chars = new char[8192];
            Stream? stdin = OperatingSystem.IsLinux() ? null : Console.OpenStandardInput();
            while (true)
            {
                int n;
                try { n = ConsoleIo.ReadStdin(stdin, buf); }
                catch { break; }
                if (n <= 0)
                    break;
                var count = decoder.GetChars(buf, 0, n, chars, 0);
                if (count > 0)
                    _input.Add((_clock.ElapsedMilliseconds, new string(chars, 0, count)));
            }
            _eof = true;
        })
        { IsBackground = true, Name = "fakecodex-stdin" };
        reader.Start();
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n')[0];
        return line.Length > 100 ? line[..100] + "…" : line;
    }
}

internal sealed record TurnResult(string? Reply, string? Error);

/// <summary>
/// The composer input model (see <see cref="Program"/>'s summary): paste burst, bracketed paste, empty-Enter no-op and
/// the held Enter after a large typed burst. Fed one read chunk at a time with its arrival time.
/// </summary>
internal sealed class Composer
{
    public const int BurstWindowMs = 120;
    public const int LargeTypedBurstChars = 1024;
    private const string PasteStart = "\x1b[200~";
    private const string PasteEnd = "\x1b[201~";

    private readonly bool _pasteBurst;
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _paste = new();
    private readonly StringBuilder _escape = new();
    private long _lastTextAtMs = long.MinValue / 2;
    private int _burstChars;
    private bool _inPaste;

    public Composer(bool pasteBurst) => _pasteBurst = pasteBurst;

    public string Text => _text.ToString();

    /// <summary>True while a large typed burst holds the next Enter.</summary>
    public bool FlushPending { get; private set; }

    public List<string> Feed(string chunk, long nowMs, bool turnRunning)
    {
        var submitted = new List<string>();
        foreach (var c in chunk)
        {
            if (_inPaste)
            {
                _paste.Append(c);
                if (EndsWith(_paste, PasteEnd))
                {
                    var body = _paste.ToString(0, _paste.Length - PasteEnd.Length)
                        .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                    _text.Append(body);
                    _lastTextAtMs = nowMs;
                    _inPaste = false;
                    _paste.Clear();
                }
                continue;
            }

            if (_escape.Length > 0 || c == '\x1b')
            {
                _escape.Append(c);
                var seq = _escape.ToString();
                if (seq == PasteStart)
                {
                    _inPaste = true;
                    _escape.Clear();
                }
                else if (!PasteStart.StartsWith(seq, StringComparison.Ordinal) && IsCompleteEscape(seq))
                {
                    _escape.Clear(); // a key or report sequence the composer ignores
                }
                continue;
            }

            switch (c)
            {
                case '\r':
                    if (_pasteBurst && nowMs - _lastTextAtMs < BurstWindowMs)
                        Insert('\n', nowMs); // a suppressed Enter inside the burst window folds to a newline
                    else if (Enter(turnRunning) is { } text)
                        submitted.Add(text);
                    break;
                case '\n':
                    Insert('\n', nowMs);
                    break;
                case '\b':
                case '\x7f':
                    if (_text.Length > 0)
                        _text.Length--;
                    break;
                default:
                    if (c >= ' ')
                        Insert(c, nowMs);
                    break;
            }
        }
        return submitted;
    }

    private void Insert(char c, long nowMs)
    {
        if (nowMs - _lastTextAtMs >= BurstWindowMs)
            _burstChars = 0;
        _text.Append(c);
        _burstChars++;
        _lastTextAtMs = nowMs;
        if (_pasteBurst && _burstChars >= LargeTypedBurstChars)
            FlushPending = true;
    }

    private string? Enter(bool turnRunning)
    {
        if (FlushPending)
        {
            FlushPending = false; // this Enter only commits the large burst
            return null;
        }
        if (turnRunning)
            return null;
        var text = _text.ToString().Trim();
        if (text.Length == 0)
            return null;
        _text.Clear();
        _burstChars = 0;
        return text;
    }

    private static bool IsCompleteEscape(string seq)
    {
        if (seq.Length < 2)
            return false;
        if (seq[1] != '[' && seq[1] != 'O')
            return true; // ESC + one char (Alt+key)
        if (seq.Length < 3)
            return false;
        var last = seq[^1];
        return last is >= '@' and <= '~';
    }

    private static bool EndsWith(StringBuilder sb, string suffix)
    {
        if (sb.Length < suffix.Length)
            return false;
        for (var i = 0; i < suffix.Length; i++)
        {
            if (sb[sb.Length - suffix.Length + i] != suffix[i])
                return false;
        }
        return true;
    }
}
