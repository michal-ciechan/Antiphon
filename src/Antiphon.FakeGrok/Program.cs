using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Antiphon.FakeGrok;

/// <summary>
/// A deterministic stand-in for the Grok Build TUI's terminal and CLI contract — NOT a visual TUI
/// emulator. It models the behaviours Antiphon's PTY / session-runner stack depends on so tests can
/// lock them in without launching the real <c>grok</c> executable.
///
/// CLI modelled (real grok 1.0.5, measured by <c>GrokCanaryTests</c> 2026-08-18):
///  * <c>--version</c> / <c>-v</c> / <c>version</c> — prints <c>grok 1.0.5 (fakegrok) [stable]</c>
///  * <c>models</c> — prints the measured prose catalogue (not one-id-per-line)
///  * <c>--session-id</c> / <c>-s</c>, <c>--resume</c> / <c>-r</c>, <c>--cwd</c>, <c>--model</c> / <c>-m</c>
///  * <c>--always-approve</c>, <c>--no-alt-screen</c>, <c>--permission-mode</c> accepted and ignored
///  * Session files under <c>GROK_HOME/sessions/&lt;encoded-cwd&gt;/&lt;session-id&gt;/</c>
///
/// PTY contract modelled — the MEASURED grok 1.0.5 contract, which is NOT FakeClaude's
/// (the original "same as FakeClaude" assumption was wrong on every point the canaries checked):
///  * EVERY <c>\r</c> is Enter — text+CR in one write SUBMITS (no Claude-style paste window);
///    mid-body <c>\r</c> submits the fragment before it
///  * <c>\n</c> is DROPPED from composer input, typed and pasted alike — lines join with NO
///    separator (measured: 4450 sent → 4389 recorded, exactly the newline count)
///  * Bracketed paste content lands intact; no placeholder collapse at 4.4 KB; no stdin clip at
///    4.4 KB typed (the clip / swallow-enter / paste-placeholder models stay as opt-in harness
///    tooling for worst-case drills, not as measured Grok behaviour)
///  * Turn-end: <c>Worked for 1.7s</c> (decimal seconds — the <c> for \d+s</c> integer regex does
///    NOT match it) + idle OSC title <c>grok</c> (never Claude's <c>✳</c>), then quiet
///  * updates.jsonl per turn: user_message_chunk + agent_message_chunk (method
///    <c>session/update</c>) and turn_completed with stop_reason (method
///    <c>_x.ai/session/update</c>), flushed line-by-line as they happen
///  * Opt-in <c>ANTIPHON_FAKE_QUESTION_TOOL=1</c> (CARD-0241): first submit opens
///    <c>ask_user_question</c> (the three measured JSONL shapes) and holds the turn working;
///    a submit while open writes the completed update (not a user chunk); Esc does not complete
///    the tool. <c>ANTIPHON_FAKE_SUBMIT_WHILE_WORKING=cancel</c> still cancels a later
///    submit-while-working.
///  * Opt-in <c>ANTIPHON_FAKE_REPORT_LINE=1</c> (CARD-0243): a marked submit's
///    <c>agent_message_chunk</c> ends with <c>[antiphon-report:XXXXXXXX done]</c> so a
///    capstone-launched delegate honours the brief's closing line. Screen echo is unchanged.
///  * Opt-in <c>ANTIPHON_FAKE_SIGN_IN=1</c> (CARD-0324): paint Grok 1.0.13's OAuth
///    device-approval screen, ignore every key except <c>ctrl+q</c>, and exit 0 after
///    <c>ANTIPHON_FAKE_SIGN_IN_EXIT_MS</c> (default 3000).
///  * Opt-in <c>ANTIPHON_FAKE_API_ERROR=payment_required|permission_denied|server_error</c>
///    (CARD-0281): the armed turn writes the measured Grok API-error pair — a
///    <c>retry_state</c> <c>type: failed</c> row then <c>turn_completed</c> with
///    <c>stop_reason: error</c> and the same text in <c>agent_result</c> — and no
///    <c>agent_message_chunk</c>. <c>ANTIPHON_FAKE_API_ERROR_AFTER_TURNS=N</c> (default 1)
///    kills the Nth submitted turn only; later turns respond normally.
///  * Opt-in <c>ANTIPHON_FAKE_CTRL_C_CANCELS=1</c> (CARD-0491): a <c>\x03</c> byte with an
///    empty composer while a turn, report-hold, land-gate or question is in flight appends
///    <c>turn_completed stop_reason=cancelled</c> (no usage), clears that in-flight state,
///    writes the idle title and repaints the empty composer. A <c>\x03</c> with a draft
///    clears the draft and leaves the turn in flight. The byte is stripped so it is not
///    submitted as text. <c>ANTIPHON_FAKE_INPUT_LOG</c> appends each raw burst, including
///    that byte. Unset, this arm is off.
/// </summary>
internal static class Program
{
    // Real grok's idle title is plain "grok" (spinner/status titles while working); it never
    // sets Claude's ✳ — measured 1.0.5, and exactly why RunnerGrokAdapter's ✳ check never fires.
    private const string IdleTitle = "\x1b]0;grok\x07";
    private const string VersionLine = "grok 1.0.5 (fakegrok) [stable]";
    private static int _eventCounter;
    private static int _promptCounter;
    private static readonly byte[] PasteStartBytes = Encoding.ASCII.GetBytes("\x1b[200~");
    private static bool _turnInFlight;
    private static string? _inFlightPromptId;
    private static string? _landBusyPromptId;
    private static string? _reportHoldDir;
    private static string? _reportHoldSession;
    private static string? _reportHoldUser;
    private static bool _questionOpen;
    private static string? _questionToolCallId;
    private static string? _questionText;
    private static bool _ctrlCConsumedHold;

    /// <summary>
    /// CARD-0159 S0: a prompt received while a turn is in flight emits
    /// <c>turn_completed stop_reason=cancelled</c> then the new
    /// <c>user_message_chunk</c>, 43 ms apart — the measured live order of submitting into a
    /// working Grok composer.
    /// </summary>
    private static bool SubmitWhileWorkingCancels =>
        string.Equals(
            Environment.GetEnvironmentVariable("ANTIPHON_FAKE_SUBMIT_WHILE_WORKING"),
            "cancel",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>CARD-0491. Unset leaves Ctrl+C as ordinary input.</summary>
    private static bool CtrlCCancels =>
        string.Equals(
            Environment.GetEnvironmentVariable("ANTIPHON_FAKE_CTRL_C_CANCELS"),
            "1",
            StringComparison.Ordinal);

    /// <summary>
    /// CARD-0241 S5: first submit opens <c>ask_user_question</c> (the three measured JSONL
    /// shapes; turn stays working). A submit while open writes the completed update, not a
    /// <c>user_message_chunk</c>. Esc does not complete the tool. The CARD-0159 S0 knob still
    /// cancels a submit-while-working that is not an answer to the open question.
    /// </summary>
    private static bool QuestionToolEnabled =>
        string.Equals(
            Environment.GetEnvironmentVariable("ANTIPHON_FAKE_QUESTION_TOOL"),
            "1",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CARD-0243: a marked prompt's assistant chunk ends with the closing report token so a
    /// launched delegate honours the brief. Question-tool and submit-while-working paths stay
    /// unmarked — those model other measured shapes.
    /// </summary>
    private static bool ReportLineEnabled =>
        string.Equals(
            Environment.GetEnvironmentVariable("ANTIPHON_FAKE_REPORT_LINE"),
            "1",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// CARD-0324: paint Grok 1.0.13's OAuth device-approval screen, ignore every key except
    /// <c>ctrl+q</c>, and exit 0 after <c>ANTIPHON_FAKE_SIGN_IN_EXIT_MS</c> (default 3000).
    /// The real 300 s sign-in ceiling in miniature.
    /// </summary>
    private static bool IsSignInMode() =>
        string.Equals(
            Environment.GetEnvironmentVariable("ANTIPHON_FAKE_SIGN_IN"),
            "1",
            StringComparison.OrdinalIgnoreCase);

    private static int RunSignInMode(string[] args)
    {
        TryEnableRawConsole();
        var cwd = Path.GetFullPath(GetArg(args, "--cwd") ?? Environment.CurrentDirectory);
        var exitMs = int.TryParse(
            Environment.GetEnvironmentVariable("ANTIPHON_FAKE_SIGN_IN_EXIT_MS"), out var ms) && ms > 0
            ? ms
            : 3000;
        var inputLog = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_INPUT_LOG");

        var stdout = Console.OpenStandardOutput();
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        var outputGate = new object();
        void Write(string s)
        {
            var bytes = utf8.GetBytes(s);
            lock (outputGate)
            {
                stdout.Write(bytes, 0, bytes.Length);
                stdout.Flush();
            }
        }

        Write($"""
            {cwd}
                                                             Connecting...
                                             Approve in your browser to finish signing in.
                                                               FYED-XF4N
                                                Make sure your browser shows this code.
                                                If it doesn't open, click here to copy.
                                           Copying not working? Click here to show full URL.
                                                        Waiting for approval...
                                                             ctrl+q  quit
            """ + "\r\n");

        var gate = new object();
        var pending = new List<byte[]>();
        var eof = false;
        var quit = false;
        var stdin = Console.OpenStandardInput();
        var reader = new Thread(() =>
        {
            var buf = new byte[8192];
            while (true)
            {
                int n;
                try { n = stdin.Read(buf, 0, buf.Length); }
                catch { break; }
                if (n <= 0) { lock (gate) eof = true; break; }
                lock (gate) pending.Add(buf[..n]);
            }
        })
        { IsBackground = true, Name = "fakegrok-signin-stdin" };
        reader.Start();

        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < exitMs)
        {
            List<byte[]>? drained = null;
            lock (gate)
            {
                if (pending.Count > 0)
                {
                    drained = new List<byte[]>(pending);
                    pending.Clear();
                }
                else if (eof)
                    break;
            }

            if (drained is not null)
            {
                foreach (var burst in drained)
                {
                    if (!string.IsNullOrWhiteSpace(inputLog))
                    {
                        try { File.AppendAllText(inputLog, Encoding.UTF8.GetString(burst)); }
                        catch (IOException) { }
                    }

                    if (burst.Contains((byte)0x11))
                    {
                        quit = true;
                        break;
                    }
                }
            }

            if (quit)
                break;
            Thread.Sleep(15);
        }

        return 0;
    }

    /// <summary>
    /// CARD-0281 S0: which API-error class kills a turn. Read once — the values never change
    /// mid-run. Same env names as FakeClaude so a harness can arm either fake the same way.
    /// </summary>
    private static readonly string? ApiErrorMode =
        Environment.GetEnvironmentVariable("ANTIPHON_FAKE_API_ERROR") is { Length: > 0 } m ? m : null;
    private static readonly int ApiErrorAfterTurns =
        int.TryParse(Environment.GetEnvironmentVariable("ANTIPHON_FAKE_API_ERROR_AFTER_TURNS"), out var n) && n > 0 ? n : 1;
    private static int _apiTurnCount;

    // OPT-IN hung-turn stub (CARD-0353 S4 / CARD-0312 S5). Presence arms it; a value picks WHICH
    // turn hangs (default the first). The Nth turn writes its user_message_chunk and then nothing:
    // no agent_message_chunk, no turn_completed, no done line, no idle title — the measured state
    // of session f08c827e, whose screen timer reached 15m10s on "Waiting for response…" while its
    // events.jsonl ended at phase_changed: waiting_for_model with no first_token.
    private static readonly bool NoReplyEnabled =
        Environment.GetEnvironmentVariable("ANTIPHON_FAKE_NO_REPLY") is { Length: > 0 };
    private static readonly int NoReplyOnTurn =
        int.TryParse(Environment.GetEnvironmentVariable("ANTIPHON_FAKE_NO_REPLY"), out var noReplyTurn)
            && noReplyTurn > 0
            ? noReplyTurn
            : 1;

    private static int Main(string[] args)
    {
        if (IsHelp(args))
        {
            Console.WriteLine("Fake Grok — deterministic stand-in for grok.exe");
            Console.WriteLine("Usage: fakegrok [OPTIONS] [COMMAND]");
            Console.WriteLine("Commands: models, version");
            return 0;
        }

        if (IsVersion(args))
        {
            Console.WriteLine(VersionLine);
            return 0;
        }

        if (IsModels(args))
        {
            Console.WriteLine("You are logged in with grok.com.");
            Console.WriteLine();
            Console.WriteLine("Default model: grok-4.7");
            Console.WriteLine();
            Console.WriteLine("Available models:");
            Console.WriteLine("  * grok-4.7 (default)");
            Console.WriteLine("  - grok-4.6");
            Console.WriteLine("  - grok-4.5");
            return 0;
        }

        if (IsSignInMode())
            return RunSignInMode(args);

        var banner = GetArg(args, "--banner") ?? "Fake Grok ready";
        var debugInput = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_DEBUG_INPUT") == "1";
        var lfEnter = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_LF_ENTER") == "1";
        var burstGapMs = int.TryParse(Environment.GetEnvironmentVariable("ANTIPHON_FAKE_BURST_MS"), out var g) ? g : 12;
        var clip = StdinClipModel.FromEnvironment();
        var placeholder = PastePlaceholderModel.FromEnvironment();
        var swallow = SwallowEnterModel.FromEnvironment();
        TryEnableRawConsole();

        var cwd = Path.GetFullPath(GetArg(args, "--cwd") ?? Environment.CurrentDirectory);
        var model = GetArg(args, "--model") ?? GetArg(args, "-m") ?? "grok-4.7";
        var sessionId = GetArg(args, "--session-id") ?? GetArg(args, "-s");
        var resumeId = GetArg(args, "--resume") ?? GetArg(args, "-r");
        var grokHome = Environment.GetEnvironmentVariable("GROK_HOME");
        if (string.IsNullOrWhiteSpace(grokHome))
            grokHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".grok");

        if (!string.IsNullOrWhiteSpace(resumeId))
        {
            var resumeDir = SessionDirectory(grokHome, cwd, resumeId);
            if (!Directory.Exists(resumeDir))
            {
                Console.Error.WriteLine($"Session not found: {resumeId}");
                return 1;
            }

            sessionId = resumeId;
        }
        else
        {
            sessionId ??= Guid.NewGuid().ToString("D");
        }

        var sessionDir = SessionDirectory(grokHome, cwd, sessionId);
        Directory.CreateDirectory(sessionDir);
        WriteSummary(sessionDir, sessionId, cwd, model);
        // CARD-0050 S3: stamp process start into the updates.jsonl timing sidecar so a
        // captured flake can tell late-vs-lost-vs-starved (same trail FakeClaude gained in S1).
        AppendTiming(Path.Combine(sessionDir, "updates.jsonl"), 0, "\"process-start\"", gaveUp: false);

        var stdout = Console.OpenStandardOutput();
        // Same contract as FakeClaude: explicit UTF-8 bytes, not Console.Out's OEM code page.
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        void Write(string s)
        {
            var bytes = utf8.GetBytes(s);
            stdout.Write(bytes, 0, bytes.Length);
            stdout.Flush();
        }

        Write(banner + "\r\n");
        if (clip is not null) Write(clip.Describe() + "\r\n");
        if (placeholder is not null) Write(placeholder.Describe() + "\r\n");
        if (swallow is not null) Write(swallow.Describe() + "\r\n");
        if (debugInput)
        {
            var h = GetStdHandle(STD_INPUT_HANDLE);
            Write(GetConsoleMode(h, out var m)
                ? $"INMODE:0x{m:X} vt={(m & ENABLE_VIRTUAL_TERMINAL_INPUT) != 0} cp={GetConsoleCP()}\r\n"
                : "INMODE:unavailable\r\n");
        }

        if (Array.IndexOf(args, "--echo-args") >= 0)
            Write("ARGS:" + string.Join("␟", args).Replace("\r", "\\r").Replace("\n", "\\n") + "\r\n");
        // --echo-argv-strict: the SAME command line, re-parsed the way a NATIVE child's CRT parses
        // it (CARD-0101 / test-coverage plan P0-2). Kept BESIDE --echo-args, never replacing it:
        // the divergence between the two lines on a hostile input is what pins why this exists.
        if (Array.IndexOf(args, "--echo-argv-strict") >= 0)
            foreach (var strictLine in StrictArgvLines())
                Write(strictLine + "\r\n");
        Write(IdleTitle);
        // CARD-0778: the 1.0.41 120x30 ready shape. Keep the historical marker above it
        // for existing harnesses; readiness uses only this measured empty composer region.
        PaintEmptyComposer(Write);

        // Native V-17 can repeat the captured positive redraw chunk span. This is a
        // synthetic repetition, not claimed as original chronology. The writer is joined
        // before a submitted prompt can produce echo or ACP output.
        var replayPath = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_GROK_REPLAY_PATH");
        CancellationTokenSource? replayStop = null;
        Task? replayWriter = null;
        if (!string.IsNullOrWhiteSpace(replayPath))
        {
            using var replayDoc = JsonDocument.Parse(File.ReadAllText(replayPath));
            var capture = replayDoc.RootElement.GetProperty("captures").EnumerateObject()
                .Single(x => x.Name.StartsWith("idle-", StringComparison.Ordinal)).Value;
            var redraws = capture.GetProperty("chunks").EnumerateArray()
                .Where(x => x.GetProperty("index").GetInt32() is >= 22 and <= 48)
                .Select(x => x.GetProperty("text").GetString()!).ToArray();
            replayStop = new CancellationTokenSource();
            var stop = replayStop.Token;
            replayWriter = Task.Run(async () =>
            {
                try
                {
                    while (!stop.IsCancellationRequested)
                        foreach (var redraw in redraws)
                        {
                            stop.ThrowIfCancellationRequested();
                            Write(redraw);
                            await Task.Delay(70, stop);
                        }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }, stop);
        }

        var gate = new object();
        var pending = new List<(long AtMs, byte[] Bytes)>();
        var clock = Stopwatch.StartNew();
        long lastByteMs = 0;
        var eof = false;
        // On a Linux tty, Console.OpenStandardInput().Read is StdInReader.ReadLine: the body
        // stays buffered until Enter, and the returned chunk is that body plus a newline.
        // The burst splitter then cannot see the later CR as its own enter. Read the slave
        // with libc instead, after raw mode is set.
        Stream? stdin = OperatingSystem.IsLinux() ? null : Console.OpenStandardInput();
        TryEnableRawConsole();
        var reader = new Thread(() =>
        {
            var buf = new byte[8192];
            while (true)
            {
                int n;
                try { n = ReadStdinChunk(stdin, buf); }
                catch { break; }
                if (n <= 0) { lock (gate) eof = true; break; }
                lock (gate)
                {
                    lastByteMs = clock.ElapsedMilliseconds;
                    pending.Add((lastByteMs, buf[..n]));
                }
            }
        })
        { IsBackground = true, Name = "fakegrok-stdin" };
        reader.Start();

        var composer = new StringBuilder();
        // A test of a swallowed Enter depends on where the text stands, so there it is drawn as recorded: in the box.
        void Echo(string typed)
        {
            if (swallow is not null && (composer.Length > 110 || typed.Contains('\n')))
                throw new NotSupportedException("The recordings show one row of text in Grok's box. This text needs more.");
            Write(swallow is not null && composer.Length == typed.Length ? TypedComposerStart + typed : typed);
        }

        var pasteBuffer = new StringBuilder();
        var inPaste = false;

        while (true)
        {
            Thread.Sleep(3);
            var landGate = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_BUSY_GATE");
            if (_landBusyPromptId is not null && landGate is not null && File.Exists(landGate + ".release"))
            {
                AppendTurnCompleted(sessionDir, sessionId, _landBusyPromptId, "end_turn", withUsage: true);
                _landBusyPromptId = null;
                Write("Worked for 1.7s\r\n" + IdleTitle);
            }

            var reportHold = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_REPORT_HOLD");
            if (_reportHoldUser is not null && reportHold is { Length: > 0 } && File.Exists(reportHold + ".release"))
            {
                var assistantPath = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_ASSISTANT_FILE");
                var assistant = "REPORT-HOLD-MISSING";
                if (!string.IsNullOrWhiteSpace(assistantPath) && File.Exists(assistantPath))
                    assistant = File.ReadAllText(assistantPath);
                AppendAssistantCompletion(_reportHoldDir!, _reportHoldSession!, assistant);
                _reportHoldUser = null;
                Write(assistant + "\r\nWorked for 1.7s\r\n" + IdleTitle);
            }

            List<(long AtMs, byte[] Bytes)>? drained = null;
            lock (gate)
            {
                if (eof && pending.Count == 0) break;
                if (pending.Count > 0 && clock.ElapsedMilliseconds - lastByteMs >= burstGapMs)
                {
                    drained = new List<(long, byte[])>(pending);
                    pending.Clear();
                }
            }
            if (drained is null) continue;
            if (replayStop is not null)
            {
                replayStop.Cancel();
                replayWriter!.GetAwaiter().GetResult();
                replayStop.Dispose();
                replayStop = null;
                replayWriter = null;
            }

            var bursts = new List<byte[]>();
            var current = new List<byte>();
            for (var c = 0; c < drained.Count; c++)
            {
                if (c > 0 && drained[c].AtMs - drained[c - 1].AtMs >= burstGapMs && current.Count > 0)
                {
                    bursts.Add(current.ToArray());
                    current.Clear();
                }
                current.AddRange(drained[c].Bytes);
            }
            if (current.Count > 0)
                bursts.Add(current.ToArray());

            foreach (var burst in bursts)
            {
                var burstText = Encoding.UTF8.GetString(burst);
                // CARD-0241: Esc is not the answer path. A lone Esc while the question is open
                // must not complete the tool and must not submit.
                if (_questionOpen
                    && burstText.Length > 0
                    && burstText.All(c => c == '\x1b'))
                {
                    Write("QUESTION-ESC-IGNORED\r\n");
                    continue;
                }

                ProcessBurst(burst);
            }
        }

        if (replayStop is not null)
        {
            replayStop.Cancel();
            replayWriter!.GetAwaiter().GetResult();
            replayStop.Dispose();
        }
        return 0;

        void ProcessBurst(byte[] burst)
        {
            if (Environment.GetEnvironmentVariable("ANTIPHON_FAKE_INPUT_LOG") is { Length: > 0 } inputLog)
            {
                try { File.AppendAllBytes(inputLog, burst); }
                catch (IOException) { /* a log failure must not kill the TUI */ }
                catch (UnauthorizedAccessException) { /* same */ }
            }

            if (CtrlCCancels && Array.IndexOf(burst, (byte)0x03) >= 0)
            {
                var onlyCtrlC = true;
                foreach (var one in burst)
                {
                    if (one == 0x03)
                        continue;
                    onlyCtrlC = false;
                    break;
                }

                if (composer.Length > 0)
                {
                    composer.Clear();
                    PaintEmptyComposer(Write, clearInterveningRows: true);
                }
                else if (_turnInFlight || _reportHoldUser is not null
                    || _landBusyPromptId is not null || _questionOpen)
                {
                    CancelInFlightFromCtrlC(Write, sessionDir, sessionId);
                }

                if (onlyCtrlC)
                    return;
                var kept = new byte[burst.Length];
                var n = 0;
                foreach (var one in burst)
                {
                    if (one == 0x03)
                        continue;
                    kept[n++] = one;
                }
                burst = kept[..n];
            }

            if (Environment.GetEnvironmentVariable("ANTIPHON_FAKE_INPUT_SHAPE_REPORT") is
                { Length: > 0 } inputShapeReport)
                File.AppendAllText(inputShapeReport,
                    $"bytes={burst.Length} cr={burst.Count(b => b == 13)} lf={burst.Count(b => b == 10)} paste={Contains(burst, PasteStartBytes)}\n");
            if (clip is not null && !(inPaste || Contains(burst, PasteStartBytes)))
            {
                burst = clip.Apply(burst, out var note);
                if (note is not null) Write(note + "\r\n");
            }

            var text = Encoding.UTF8.GetString(burst);
            var wasBracketedPaste = inPaste || Contains(burst, PasteStartBytes);
            if (text.Contains("\x1b[200~", StringComparison.Ordinal))
                inPaste = true;
            if (text.Contains("\x1b[201~", StringComparison.Ordinal))
                inPaste = false;

            var isLoneEnter = !wasBracketedPaste
                && text.Length > 0
                && text.All(c => c is '\r' or '\n');

            if (isLoneEnter)
            {
                var submitted = composer.ToString().Trim();
                if (submitted.Length == 0)
                {
                    composer.Clear();
                    return;
                }

                if (swallow is not null && swallow.ShouldSwallow())
                {
                    // In the text area above the box, on a row of its own each time. A real Grok writes nothing under its box.
                    Write($"\u001b7\x1b[{22 - swallow.Remaining % 10};1HSWALLOWED-ENTER:remaining={swallow.Remaining} held={submitted.Length}\u001b8");
                    return;
                }

                composer.Clear();
                if (swallow is not null)
                {
                    Write("\x1b[29;1H\x1b[2K");
                    PaintEmptyComposer(Write);
                }

                SubmitTurn(Write, sessionDir, sessionId, submitted);
                return;
            }

            if (wasBracketedPaste)
            {
                // Measured 1.0.5: pasted newlines are DROPPED — lines join with no separator.
                // The raw (newline-bearing) text still feeds the opt-in placeholder model so its
                // "+M lines" arithmetic stays meaningful as harness tooling.
                var pastedRaw = text.Replace("\x1b[200~", "").Replace("\x1b[201~", "")
                    .Replace("\r\n", "\n").Replace('\r', '\n');
                var pasted = pastedRaw.Replace("\n", "");
                composer.Append(pasted);
                if (placeholder is null)
                {
                    Echo(pasted);
                    return;
                }

                pasteBuffer.Append(pastedRaw);
                if (inPaste) return;
                Write(placeholder.Render(pasteBuffer.ToString()) + "\r\n");
                pasteBuffer.Clear();
                return;
            }

            // Measured 1.0.5: every \r is Enter — including one trailing a text burst — and \n is
            // dropped from typed input (no Claude-style paste window, no literal newline).
            var work = text.Replace("\r\n", "\r");
            // Linux PTY fixtures can receive a typed Enter as LF in the same read
            // as its body. Opt in only for that transport; the measured Windows
            // Grok composer continues to drop bare typed LF.
            if (lfEnter) work = work.Replace('\n', '\r');
            var trailingCr = work.EndsWith('\r');
            if (trailingCr) work = work[..^1];
            var segments = work.Split('\r');
            for (var s = 0; s < segments.Length; s++)
            {
                var piece = segments[s].Replace("\n", "");
                composer.Append(piece);
                Echo(piece);
                var submitHere = s < segments.Length - 1 || trailingCr;
                if (!submitHere) continue;
                var fragment = composer.ToString().Trim();
                composer.Clear();
                Write("\r\n");
                if (fragment.Length > 0)
                    SubmitTurn(Write, sessionDir, sessionId, fragment);
            }
        }
    }

    /// <summary>
    /// The measured 120x30 empty composer. Startup and the Ctrl+C arm share this so the
    /// bytes stay the same. CARD-1004 keeps the Linux marker opt-in.
    /// </summary>
    private static void PaintEmptyComposer(Action<string> write, bool clearInterveningRows = false, bool turnRuns = false)
    {
        var topBorder = "  ╭" + new string('─', 114) + "╮";
        var composerMarker = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_GROK_LINUX_COMPOSER") == "1"
            ? '\u276f' : '>';
        var composerRow = "  │ " + composerMarker + new string(' ', 112) + "│";
        const string footerLabel = " grok-4.7 · always-approve ─╯";
        var bottomBorder = "  ╰" + new string('─', 118 - 3 - footerLabel.Length) + footerLabel;
        // Rows 28 and 30 sit after the prompt line and are not part of the measured startup
        // paint. A scrolled turn leaves text there, and the composer read treats that as unreadable.
        var gaps = clearInterveningRows ? "\x1b[28;1H\x1b[2K\x1b[30;1H\x1b[2K" : "";
        // CARD-2824: rows 22 and 24 are blank around the status row of a running turn (recorded with 1.0.41). The server
        // sends Ctrl+C only while that row is there.
        const string runs = "    | Responding… 0.4s";
        const string stop = "0.5s ↓15 [stop]";
        var status = turnRuns ? "\x1b[22;1H\x1b[2K\x1b[24;1H\x1b[2K\x1b[23;1H" + runs + stop.PadLeft(118 - runs.Length) : "";
        write(gaps + "\x1b[23;1H\x1b[2K" + status + "\x1b[25;1H" + topBorder
            + "\x1b[26;1H" + composerRow + "\x1b[27;1H" + bottomBorder
            + "\x1b[29;1H  Shift+Tab:mode  │  Ctrl+x:shortcuts\x1b[30;1H");
    }

    /// <summary>
    /// CARD-2836. The hints that Grok 1.0.41 shows for a text in its box, then the cursor to the place where that text
    /// begins, as in checkpoint 54 of the idle capture (CARD-0778).
    /// </summary>
    private const string TypedComposerStart =
        "\x1b[29;1H  Enter:send  │  Alt+Enter:newline  │  Shift+Tab:mode  │  Ctrl+x:shortcuts\x1b[26;7H";

    /// <summary>
    /// CARD-0491. One Ctrl+C against an empty composer ends the in-flight turn. A report
    /// hold consumed here lets the next marked submit finish instead of holding again.
    /// </summary>
    private static void CancelInFlightFromCtrlC(Action<string> write, string sessionDir, string sessionId)
    {
        var held = _reportHoldUser is not null;
        AppendTurnCompleted(sessionDir, sessionId, _inFlightPromptId, "cancelled", withUsage: false);
        _turnInFlight = false;
        _inFlightPromptId = null;
        _landBusyPromptId = null;
        _questionOpen = false;
        _questionToolCallId = null;
        _questionText = null;
        _reportHoldDir = null;
        _reportHoldSession = null;
        _reportHoldUser = null;
        if (held)
            _ctrlCConsumedHold = true;
        write(IdleTitle);
        PaintEmptyComposer(write, clearInterveningRows: true);
    }

    private static void SubmitTurn(Action<string> write, string sessionDir, string sessionId, string text)
    {
        // Real grok sets WORKING titles mid-turn ("⠹ - Waiting for response… - grok", "Thinking -
        // grok", "Responding - grok" — measured 1.0.5) before re-idling to plain "grok". Modelled
        // here for fidelity AND necessity: conhost only re-emits an OSC title that CHANGED, so
        // without the working title the closing IdleTitle (same "grok" the session started with)
        // dedups away and never reaches the pty output at all.
        write("\x1b]0;Responding - grok\x07");
        // Do not collapse the working and idle title mutations into one console scheduler turn.
        // OpenConsole coalesces that zero-duration transition and can omit the closing OSC record
        // from its pty output. A real turn has response work between these states; this short,
        // deterministic fake turn gives the terminal a distinct working state to publish before
        // we emit its measured completion record below.
        Thread.Sleep(100);
        write("\r\n");
        var escaped = text.Replace("\n", "\\n");
        write($"SUBMITTED:{escaped}\r\n");

        var busyGate = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_BUSY_GATE");
        if (busyGate is not null && text.StartsWith("[c467-busy]", StringComparison.Ordinal))
        {
            _landBusyPromptId = AppendPartialTurn(sessionDir, sessionId, text, "C467 busy gate held");
            File.WriteAllText(busyGate + ".held", sessionId);
            return;
        }

        if (text.StartsWith("[antiphon-grok-rules:", StringComparison.Ordinal))
        {
            if (Environment.GetEnvironmentVariable("ANTIPHON_FAKE_RULES_NO_ACK") == "1")
            {
                AppendUserChunkOnly(sessionDir, sessionId, text);
                return;
            }
            var match = System.Text.RegularExpressions.Regex.Match(text,
                @"\[antiphon-grok-rules:(?<id>[0-9a-f]{32})\].*?file ""(?<path>[^""]+)"".*?generation=(?<generation>[0-9a-f]{32}) sha256=(?<hash>[0-9a-f]{64}) byteCount=(?<count>\d+)",
                System.Text.RegularExpressions.RegexOptions.Singleline);
            if (!match.Success) throw new InvalidOperationException("Malformed fake Grok rules refresh prompt.");
            var id = match.Groups["id"].Value;
            var generation = match.Groups["generation"].Value;
            var expected = match.Groups["hash"].Value;
            string answer;
            string? read = null;
            try
            {
                var bytes = File.ReadAllBytes(match.Groups["path"].Value);
                read = new UTF8Encoding(false, true).GetString(bytes);
                var actual = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
                var partial = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_RULES_PARTIAL_READ") == "1";
                if (partial) read = read[..(read.Length / 2)];
                answer = partial
                    ? $"ANTIPHON_RULES_FAILED id={id} generation={generation} reason=incomplete"
                    : actual != expected || bytes.Length.ToString() != match.Groups["count"].Value
                        ? $"ANTIPHON_RULES_FAILED id={id} generation={generation} reason=revision_mismatch"
                        : $"ANTIPHON_RULES_ACK id={id} generation={generation} sha256={actual}";
                if (Environment.GetEnvironmentVariable("ANTIPHON_FAKE_RULES_WRONG_ACK") == "1")
                    answer = answer.Replace(expected, new string('0', 64), StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { answer = $"ANTIPHON_RULES_FAILED id={id} generation={generation} reason=unreadable"; }
            AppendSessionFiles(sessionDir, sessionId, text, answer, match.Groups["path"].Value, read);
            write(answer + "\r\nWorked for 1.7s\r\n" + IdleTitle);
            return;
        }

        if (QuestionToolEnabled && _questionOpen)
        {
            // Measured: the overlay answer is a completed tool_call_update, not a user_message_chunk.
            AppendQuestionCompleted(sessionDir, sessionId, text);
            _questionOpen = false;
            _questionToolCallId = null;
            _questionText = null;
            write("QUESTION-ANSWERED\r\n");
            // Same turn stays in flight; a later submit-while-working still cancels (S0).
            return;
        }

        if (QuestionToolEnabled && !_questionOpen)
        {
            _inFlightPromptId = AppendPartialTurn(sessionDir, sessionId, text, $"FAKE response to: {escaped}");
            _questionToolCallId = $"call-{Guid.NewGuid():D}-25";
            _questionText = "Any preference before I start?";
            AppendQuestionOpening(sessionDir, sessionId, _questionToolCallId, _questionText);
            _questionOpen = true;
            _turnInFlight = true;
            write("QUESTION-OPEN\r\n");
            return;
        }

        // Measured 1.0.5 (GrokCanaryTests): a typed /compact writes compaction_checkpoint +
        // auto_compact_completed and NO turn_completed / user_message_chunk (CARD-0157).
        if (IsCompactCommand(text))
        {
            write("Compaction completed\r\n");
            write(IdleTitle);
            AppendCompactFiles(sessionDir, sessionId);
            return;
        }

        // CARD-0281: the armed turn dies on an API-error pair INSTEAD of answering. The prompt
        // is still recorded (the API call happened and failed); retry_state failed + error
        // turn_completed land, and there is no agent_message_chunk — Grok stamps the diagnostic
        // on the TurnEnd itself.
        _apiTurnCount++;
        if (ApiErrorMode is not null && _apiTurnCount == ApiErrorAfterTurns)
        {
            var errorText = ApiErrorMessage(ApiErrorMode);
            write(errorText + "\r\n");
            write(IdleTitle);
            AppendApiErrorTurn(sessionDir, sessionId, text, errorText);
            return;
        }

        var reportHoldPath = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_REPORT_HOLD");
        var markedTask = text.Contains("[antiphon-task:", StringComparison.Ordinal);
        if (_ctrlCConsumedHold && markedTask)
        {
            _ctrlCConsumedHold = false;
        }
        else if (reportHoldPath is { Length: > 0 } && markedTask)
        {
            AppendUserChunkOnly(sessionDir, sessionId, text);
            _reportHoldDir = sessionDir;
            _reportHoldSession = sessionId;
            _reportHoldUser = text;
            write("REPORT-HOLD\r\n");
            if (CtrlCCancels)
                PaintEmptyComposer(write, clearInterveningRows: true, turnRuns: true);
            File.WriteAllText(reportHoldPath + ".held", sessionId);
            return;
        }

        if ((NoReplyEnabled && _apiTurnCount == NoReplyOnTurn)
            || Environment.GetEnvironmentVariable("ANTIPHON_FAKE_NO_TASK_REPLY") == "1")
        {
            // Real grok paints a spinner and an elapsed timer against a working OSC title while it
            // waits, and keeps doing so for as long as the request is outstanding.
            write("\x1b]0;⠹ - Waiting for response… - grok\x07");
            write("- Waiting for response… 0.0s\r\n");
            AppendUserChunkOnly(sessionDir, sessionId, text);
            return;
        }

        if (OutboundRequestMode.TryRun(text, out var toolResult, out var toolSucceeded))
        {
            write(toolResult + "\r\nWorked for 1.7s\r\n");
            write(IdleTitle);
            AppendSessionFiles(sessionDir, sessionId, text, WithReportLine(text, toolResult,
                toolSucceeded ? "done" : "failed"));
            return;
        }

        if (LastTaskMarkerId(text) is not null
            && Environment.GetEnvironmentVariable("ANTIPHON_FAKE_SOURCE_REPORT") is { Length: > 0 } reportPath
            && File.Exists(reportPath))
        {
            var reportBody = File.ReadAllText(reportPath);
            write("FAKE source report completed\r\nWorked for 1.7s\r\n");
            write(IdleTitle);
            AppendSessionFiles(sessionDir, sessionId, text, WithReportLine(text, reportBody));
            return;
        }

        if (text.Contains("[antiphon-channel:", StringComparison.Ordinal)
            && Environment.GetEnvironmentVariable("ANTIPHON_FAKE_CHANNEL_ANSWER") is { Length: > 0 } answerPath
            && File.Exists(answerPath))
        {
            var answer = text.Contains("[f5-silent-t2]", StringComparison.Ordinal)
                ? "NO_REPLY"
                : File.ReadAllText(answerPath);
            write("FAKE channel answer completed\r\nWorked for 1.7s\r\n");
            write(IdleTitle);
            AppendSessionFiles(sessionDir, sessionId, text, answer);
            return;
        }

        var echo = escaped.Length > 60 ? escaped[..60] : escaped;
        write($"FAKE response to: {echo}\r\n");
        // The screen stays at 60 characters (FakeClaudeContractTests pins that cut). The transcript
        // keeps the escaped prompt so a channel nonce past the cut is still in the assistant text.
        var transcriptReply = $"FAKE response to: {escaped}";

        if (SubmitWhileWorkingCancels && _turnInFlight)
        {
            // Measured live order (CARD-0159): cancelled turn_completed, then the new
            // user_message_chunk 43 ms later. No Esc is involved — submitting into a working
            // composer is itself the cancel.
            AppendTurnCompleted(sessionDir, sessionId, _inFlightPromptId, "cancelled", withUsage: false);
            Thread.Sleep(43);
            _turnInFlight = false;
            _inFlightPromptId = null;
            write("Worked for 1.7s\r\n");
            write(IdleTitle);
            AppendSessionFiles(sessionDir, sessionId, text, transcriptReply);
            return;
        }

        if (SubmitWhileWorkingCancels && !_turnInFlight)
        {
            // Hold the turn open so the next prompt is the measured mid-turn submit.
            _inFlightPromptId = AppendPartialTurn(sessionDir, sessionId, text, transcriptReply);
            _turnInFlight = true;
            return;
        }

        // The real turn-end line, measured 1.0.5: decimal seconds ("Worked for 1.7s"), which the
        // integer " for \d+s" regex does NOT match — do not "fix" this to an integer.
        write("Worked for 1.7s\r\n");
        write(IdleTitle);
        AppendSessionFiles(sessionDir, sessionId, text, AssistantText(text, escaped));
    }

    /// <summary>
    /// CARD-0243: when the report-line knob is on, append <c>[antiphon-report:id done]</c> from
    /// the last task marker in the submitted prompt. Both ends of a spilled-brief pointer carry
    /// the same id; last-wins matches that pointer shape.
    /// </summary>
    private static string AssistantText(string submitted, string echo)
    {
        return WithReportLine(submitted, $"FAKE response to: {echo}");
    }

    private static string WithReportLine(string submitted, string body, string status = "done")
    {
        if (!ReportLineEnabled)
            return body;
        var id = LastTaskMarkerId(submitted);
        return id is null ? body : $"{body}\n[antiphon-report:{id} {status}]";
    }

    private static string? LastTaskMarkerId(string text)
    {
        const string prefix = "[antiphon-task:";
        var start = text.LastIndexOf(prefix, StringComparison.Ordinal);
        if (start < 0)
            return null;
        start += prefix.Length;
        if (start + 8 > text.Length || text[start + 8] != ']')
            return null;
        return text.Substring(start, 8);
    }

    private static bool IsCompactCommand(string text) =>
        text.StartsWith("/compact", StringComparison.OrdinalIgnoreCase)
        && (text.Length == 8 || char.IsWhiteSpace(text[8]));

    /// <summary>
    /// The measured per-turn updates.jsonl emission (grok 1.0.5): user_message_chunk and
    /// agent_message_chunk as <c>session/update</c>, then turn_completed with a stop_reason as
    /// <c>_x.ai/session/update</c>, each row flushed as it happens (the real file is line-buffered
    /// — turn_completed landed ~1.5 s after Enter on a trivial turn, no Claude-style flush stall).
    /// </summary>
    private static void AppendSessionFiles(string sessionDir, string sessionId, string user, string assistant,
        string? rulesPath = null, string? rulesRead = null)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var promptId = Guid.NewGuid().ToString("D");
            var promptIndex = _promptCounter++;
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            var history = Path.Combine(sessionDir, "chat_history.jsonl");
            object Meta() => new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs };
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "user_message_chunk",
                        content = new { type = "text", text = user },
                        _meta = new { modelId = "grok-4.6", promptIndex }
                    },
                    _meta = Meta()
                }
            }));
            if (rulesPath is not null && rulesRead is not null)
            {
                var callId = Guid.NewGuid().ToString("N");
                AppendShared(updates, JsonSerializer.Serialize(new
                {
                    timestamp = now, method = "session/update",
                    @params = new
                    {
                        sessionId, _meta = Meta(),
                        update = new { sessionUpdate = "tool_call", toolCallId = callId, title = "read_file", kind = "read",
                            status = "in_progress", rawInput = new { target_file = rulesPath } }
                    }
                }));
                AppendShared(updates, JsonSerializer.Serialize(new
                {
                    timestamp = now, method = "session/update",
                    @params = new
                    {
                        sessionId, _meta = Meta(),
                        update = new { sessionUpdate = "tool_call_update", toolCallId = callId, status = "completed",
                            content = new[] { new { type = "content", content = new { type = "text", text = rulesRead } } } }
                    }
                }));
            }
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "agent_message_chunk",
                        content = new { type = "text", text = assistant }
                    },
                    _meta = new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs, promptId }
                }
            }));
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "_x.ai/session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "turn_completed",
                        prompt_id = promptId,
                        stop_reason = "end_turn",
                        usage = BuildTurnUsage()
                    },
                    _meta = Meta()
                }
            }));
            File.AppendAllText(history,
                JsonSerializer.Serialize(new { role = "user", content = user }) + "\n");
            File.AppendAllText(history,
                JsonSerializer.Serialize(new { role = "assistant", content = assistant }) + "\n");
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    /// <summary>
    /// The user chunk alone — no agent chunk and no <c>turn_completed</c>. The hung-first-call
    /// shape (CARD-0353): the request was accepted and never answered, so Grok's own files show
    /// the prompt and then stop.
    /// </summary>
    private static void AppendUserChunkOnly(string sessionDir, string sessionId, string user)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var promptIndex = _promptCounter++;
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "user_message_chunk",
                        content = new { type = "text", text = user },
                        _meta = new { modelId = "grok-4.6", promptIndex }
                    },
                    _meta = new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs }
                }
            }));
            File.AppendAllText(Path.Combine(sessionDir, "chat_history.jsonl"),
                JsonSerializer.Serialize(new { role = "user", content = user }) + "\n");
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    /// <summary>
    /// Completes a report-hold turn. The user chunk was written when the prompt arrived;
    /// this appends only the assistant text and <c>turn_completed</c>, with the same prompt
    /// identity on both records so the normalizer can identify the closing response.
    /// </summary>
    private static void AppendAssistantCompletion(string sessionDir, string sessionId, string assistant)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var promptId = Guid.NewGuid().ToString("D");
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            object Meta() => new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs };
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "agent_message_chunk",
                        content = new { type = "text", text = assistant }
                    },
                    _meta = new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs, promptId }
                }
            }));
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "_x.ai/session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "turn_completed",
                        prompt_id = promptId,
                        stop_reason = "end_turn",
                        usage = BuildTurnUsage()
                    },
                    _meta = Meta()
                }
            }));
            File.AppendAllText(Path.Combine(sessionDir, "chat_history.jsonl"),
                JsonSerializer.Serialize(new { role = "assistant", content = assistant }) + "\n");
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    /// <summary>User + agent chunks of a turn, no <c>turn_completed</c> — the in-flight half of S0.</summary>
    private static string AppendPartialTurn(string sessionDir, string sessionId, string user, string assistant)
    {
        var promptId = Guid.NewGuid().ToString("D");
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var promptIndex = _promptCounter++;
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            object Meta() => new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs };
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "user_message_chunk",
                        content = new { type = "text", text = user },
                        _meta = new { modelId = "grok-4.6", promptIndex }
                    },
                    _meta = Meta()
                }
            }));
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "agent_message_chunk",
                        content = new { type = "text", text = assistant }
                    },
                    _meta = Meta()
                }
            }));
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }

        return promptId;
    }

    /// <summary>
    /// Incident lines 86/87 shape: opening <c>tool_call</c> titled ask_user_question with
    /// <c>_meta["x.ai/tool"]</c>, then a rendering <c>tool_call_update</c> that is not completed.
    /// </summary>
    private static void AppendQuestionOpening(
        string sessionDir, string sessionId, string toolCallId, string question)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            object XaiTool() => new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["x.ai/tool"] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["version"] = 1,
                    ["name"] = "ask_user_question",
                    ["kind"] = "ask_user",
                    ["namespace"] = "grok_build",
                    ["label"] = "Ask User",
                    ["read_only"] = true,
                },
            };
            object Meta() => new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs };
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "tool_call",
                        toolCallId,
                        title = "ask_user_question",
                        rawInput = new
                        {
                            questions = new[]
                            {
                                new
                                {
                                    question,
                                    options = new[]
                                    {
                                        new { label = "Proceed as planned (Recommended)", description = "Go ahead." },
                                        new { label = "Hold - I have a change", description = "Wait." },
                                    },
                                },
                            },
                        },
                        _meta = XaiTool(),
                    },
                    _meta = Meta(),
                },
            }));
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "tool_call_update",
                        toolCallId,
                        kind = "other",
                        title = "Ask: " + question,
                        locations = Array.Empty<object>(),
                        _meta = XaiTool(),
                    },
                    _meta = Meta(),
                },
            }));
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    /// <summary>
    /// Incident line 91 shape: completed update, empty title, no <c>_meta["x.ai/tool"]</c>,
    /// <c>content[0].content.text</c> wrapping the typed answer.
    /// </summary>
    private static void AppendQuestionCompleted(string sessionDir, string sessionId, string answer)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            var wrapper =
                $"User has answered your questions: \"{_questionText ?? "question"}\"=\"{answer}\". "
                + "You can now continue with the user's answers in mind.";
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "tool_call_update",
                        toolCallId = _questionToolCallId,
                        status = "completed",
                        content = new object[]
                        {
                            new
                            {
                                type = "content",
                                content = new { type = "text", text = wrapper },
                            },
                        },
                    },
                    _meta = new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs },
                },
            }));
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    /// <summary>
    /// CARD-0281: the measured Grok API-error pair. User chunk (the prompt was recorded), then
    /// <c>retry_state type=failed</c>, then <c>turn_completed stop_reason=error</c> with
    /// <c>agent_result</c> and usage. No <c>agent_message_chunk</c> — the diagnostic lives on
    /// the TurnEnd, the Codex way.
    /// </summary>
    private static void AppendApiErrorTurn(
        string sessionDir, string sessionId, string user, string errorText)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var promptId = Guid.NewGuid().ToString("D");
            var promptIndex = _promptCounter++;
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            object Meta() => new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs };
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "user_message_chunk",
                        content = new { type = "text", text = user },
                        _meta = new { modelId = "grok-4.6", promptIndex }
                    },
                    _meta = Meta()
                }
            }));
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "_x.ai/session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "retry_state",
                        type = "failed",
                        error_type = "api",
                        message = errorText
                    },
                    _meta = Meta()
                }
            }));
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "_x.ai/session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "turn_completed",
                        prompt_id = promptId,
                        stop_reason = "error",
                        agent_result = errorText,
                        usage = BuildTurnUsage()
                    },
                    _meta = Meta()
                }
            }));
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    private static string ApiErrorMessage(string mode) => mode.ToLowerInvariant() switch
    {
        "payment_required" =>
            "API error (status 402 Payment Required): Grok Build usage balance exhausted",
        "permission_denied" =>
            "API error (status 403 Forbidden): permission-denied: team has exhausted its credits or reached its monthly spending limit",
        "server_error" =>
            "API error (status 500 Internal Server Error): The model is currently at capacity",
        _ => $"API error (status 500 Internal Server Error): {mode}",
    };

    private static void AppendTurnCompleted(
        string sessionDir, string sessionId, string? promptId, string stopReason, bool withUsage)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            object update = withUsage
                ? new
                {
                    sessionUpdate = "turn_completed",
                    prompt_id = promptId,
                    stop_reason = stopReason,
                    usage = BuildTurnUsage()
                }
                : new
                {
                    sessionUpdate = "turn_completed",
                    prompt_id = promptId,
                    stop_reason = stopReason
                };
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "_x.ai/session/update",
                @params = new
                {
                    sessionId,
                    update,
                    _meta = new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs }
                }
            }));
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    /// <summary>
    /// CARD-0157: the measured /compact pair. Tokens from
    /// <c>ANTIPHON_FAKE_COMPACT_TOKENS="before,after"</c> (default 106112,34833 — session
    /// 1636e434's first compact). No user_message_chunk, no turn_completed.
    /// </summary>
    private static void AppendCompactFiles(string sessionDir, string sessionId)
    {
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updates = Path.Combine(sessionDir, "updates.jsonl");
            var (before, after) = CompactTokens();
            var checkpointId = Guid.NewGuid().ToString("D");
            object Meta() => new { eventId = $"{sessionId}-{++_eventCounter}", agentTimestampMs = nowMs };
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "_x.ai/session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "compaction_checkpoint",
                        checkpoint_id = checkpointId,
                        prompt_index_at_compaction = 1,
                        checkpoint_file = $"compaction_checkpoints/{checkpointId}.json",
                        schema_version = 1,
                        created_at = DateTimeOffset.UtcNow.ToString("o")
                    },
                    _meta = Meta()
                }
            }));
            AppendShared(updates, JsonSerializer.Serialize(new
            {
                timestamp = now,
                method = "_x.ai/session/update",
                @params = new
                {
                    sessionId,
                    update = new
                    {
                        sessionUpdate = "auto_compact_completed",
                        tokens_before = before,
                        tokens_after = after,
                        summary_preview = (string?)null
                    },
                    _meta = Meta()
                }
            }));
        }
        catch
        {
            // Session files are test plumbing; a write failure must not kill the TUI contract.
        }
    }

    private static object BuildTurnUsage()
    {
        var modelCalls = FakeModelCalls();
        return new
        {
            inputTokens = 1,
            outputTokens = 1,
            totalTokens = 2,
            modelCalls,
            numTurns = modelCalls,
            modelUsage = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["grok-4.6-build"] = new
                {
                    inputTokens = 1,
                    outputTokens = 1,
                    totalTokens = 2,
                    modelCalls,
                }
            }
        };
    }

    private static int FakeModelCalls() =>
        int.TryParse(Environment.GetEnvironmentVariable("ANTIPHON_FAKE_MODELCALLS"), out var n) && n > 0
            ? n
            : 1;

    private static (int Before, int After) CompactTokens()
    {
        var spec = Environment.GetEnvironmentVariable("ANTIPHON_FAKE_COMPACT_TOKENS") ?? "106112,34833";
        var parts = spec.Split(',');
        if (parts.Length >= 2
            && int.TryParse(parts[0], out var before)
            && int.TryParse(parts[1], out var after))
        {
            return (before, after);
        }

        return (106112, 34833);
    }

    /// <summary>
    /// RETRIED, not fire-and-forget: a test poll that opens with <c>FileShare.Read</c> blocks a
    /// concurrent append, and a swallowed <see cref="IOException"/> here loses the row forever —
    /// the "updates.jsonl not yet written" flake in CARD-0050. Same shape as FakeClaude's
    /// transcript append (slice 1).
    /// </summary>
    private static void AppendShared(string path, string jsonLine)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.AppendAllText(path, jsonLine + "\n");
                AppendTiming(path, attempt, jsonLine, gaveUp: false);
                return;
            }
            catch (IOException) when (attempt < 100) { Thread.Sleep(10); }
            catch
            {
                AppendTiming(path, attempt, jsonLine, gaveUp: true);
                return;
            }
        }
    }

    /// <summary>
    /// CARD-0050 evidence trail: every updates.jsonl append also stamps a sidecar line
    /// (<c>&lt;path&gt;.timing</c>) with wall-clock time, retry count, and the record's head, so a
    /// captured flake shows whether a missing row was written late, starved by share-mode
    /// retries, or dropped entirely. Best-effort by design — the sidecar must never fail a test.
    /// </summary>
    private static void AppendTiming(string path, int retries, string jsonLine, bool gaveUp)
    {
        try
        {
            var head = jsonLine.Length > 80 ? jsonLine[..80] : jsonLine;
            File.AppendAllText(
                path + ".timing",
                $"{DateTime.UtcNow:O} retries={retries}{(gaveUp ? " GAVE-UP" : "")} {head}\n");
        }
        catch
        {
            // Never let diagnostics interfere with the record path.
        }
    }

    private static void WriteSummary(string sessionDir, string sessionId, string cwd, string model)
    {
        try
        {
            File.WriteAllText(Path.Combine(sessionDir, "summary.json"), JsonSerializer.Serialize(new
            {
                info = new { id = sessionId, cwd },
                current_model_id = model,
                created_at = DateTime.UtcNow.ToString("o"),
                grok_home = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(sessionDir)))
            }));
        }
        catch
        {
            // Same as AppendSessionFiles — best-effort test plumbing.
        }
    }

    private static string SessionDirectory(string grokHome, string cwd, string sessionId) =>
        Path.Combine(grokHome, "sessions", Uri.EscapeDataString(cwd), sessionId);

    private static bool IsHelp(string[] args) =>
        args.Any(a => a is "-h" or "--help" or "help");

    private static bool IsVersion(string[] args) =>
        args.Any(a => a is "-v" or "--version" or "version");

    private static bool IsModels(string[] args) =>
        args.Any(a => string.Equals(a, "models", StringComparison.OrdinalIgnoreCase));

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length && match; j++)
                match = haystack[i + j] == needle[j];
            if (match) return true;
        }

        return false;
    }

    private static string? GetArg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void TryEnableRawConsole()
    {
        if (OperatingSystem.IsLinux())
        {
            TryEnableLinuxRawStdin();
            return;
        }
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
        try
        {
            SetConsoleOutputCP(65001);
            SetConsoleCP(65001);

            var stdIn = GetStdHandle(STD_INPUT_HANDLE);
            if (GetConsoleMode(stdIn, out var inMode))
            {
                inMode &= ~(ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT | ENABLE_PROCESSED_INPUT);
                inMode |= ENABLE_VIRTUAL_TERMINAL_INPUT;
                SetConsoleMode(stdIn, inMode);
            }

            var stdOut = GetStdHandle(STD_OUTPUT_HANDLE);
            if (GetConsoleMode(stdOut, out var outMode))
            {
                outMode |= ENABLE_VIRTUAL_TERMINAL_PROCESSING;
                SetConsoleMode(stdOut, outMode);
            }
        }
        catch
        {
            // Best-effort only; the test harness drives us through ConPTY where defaults are workable.
        }
    }

    // CARD-1277: same Linux slave as FakeClaude. A coalesced body+LF is not a lone enter, so the
    // queued reply never reaches updates.jsonl. Raw stdin keeps the later CR as its own burst.
    private static void TryEnableLinuxRawStdin()
    {
        try
        {
            if (IsAtty(0) != 1)
                return;
            var termios = new byte[60];
            if (TcGetAttr(0, termios) != 0)
                return;
            var input = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(termios.AsSpan(0));
            var local = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(termios.AsSpan(12));
            const uint inlcr = 0x40, igncr = 0x80, icrnl = 0x100;
            const uint isig = 0x1, icanon = 0x2, echo = 0x8, echoe = 0x10, echok = 0x20, echonl = 0x40, iexten = 0x8000;
            input &= ~(inlcr | igncr | icrnl);
            local &= ~(isig | icanon | echo | echoe | echok | echonl | iexten);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(termios.AsSpan(0), input);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(termios.AsSpan(12), local);
            termios[22] = 0; // VTIME, c_cc[5]
            termios[23] = 1; // VMIN, c_cc[6]
            TcSetAttr(0, 0, termios);
        }
        catch
        {
            // Best-effort: a non-tty stdin keeps the caller's mode.
        }
    }

    private static int ReadStdinChunk(Stream? consoleStdin, byte[] buf)
    {
        if (!OperatingSystem.IsLinux())
            return consoleStdin!.Read(buf, 0, buf.Length);
        while (true)
        {
            var n = LinuxRead(0, buf, buf.Length);
            if (n >= 0)
                return n;
            // EINTR. A closed slave is EOF so the reader loop stops.
            if (Marshal.GetLastPInvokeError() != 4)
                return 0;
        }
    }

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern int LinuxRead(int fd, byte[] buffer, int count);

    [DllImport("libc", EntryPoint = "isatty")]
    private static extern int IsAtty(int fd);

    [DllImport("libc", EntryPoint = "tcgetattr", SetLastError = true)]
    private static extern int TcGetAttr(int fd, byte[] termios);

    [DllImport("libc", EntryPoint = "tcsetattr", SetLastError = true)]
    private static extern int TcSetAttr(int fd, int actions, byte[] termios);

    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint ENABLE_PROCESSED_INPUT = 0x0001;
    private const uint ENABLE_LINE_INPUT = 0x0002;
    private const uint ENABLE_ECHO_INPUT = 0x0004;
    private const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleOutputCP(uint wCodePageID);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCP(uint wCodePageID);

    [DllImport("kernel32.dll")]
    private static extern uint GetConsoleCP();

    /// <summary>
    /// CARD-0101 / test-coverage plan P0-2: what a NATIVE child's own CRT would have built as its
    /// <c>argv</c>, as opposed to what .NET's parser handed <c>Main</c>.
    ///
    /// <para>This exists because the fake was lying, and that lie is blindness B1 in the coverage
    /// plan. <c>--echo-args</c> prints the vector .NET produced, and .NET's parser accepts a doubled
    /// <c>""</c> inside a quoted argument as ONE escaped quote. <c>CommandLineToArgvW</c> — which
    /// <c>claude.exe</c>, node and bun all use — SPLITS there instead. On the exact literal
    /// <c>SessionMessageQueuePtyIntegrationTests.Launch_args_reach_the_child_process</c> was
    /// sending, the real child would have seen NINE arguments where three were intended
    /// (<c>LaunchArgvGuardTests</c> measures it) — and that test passed for months on the failing
    /// shape, because the only child ever asked was this one.</para>
    ///
    /// <para><c>--echo-args</c> is deliberately KEPT and unchanged. The DIVERGENCE between the two
    /// lines on a hostile input is the assertion (<c>FakeClaudeContractTests</c>:
    /// <c>A_doubled_quote_argument_splits_for_a_native_parser_and_not_for_dotnet</c>); a fake that
    /// only printed the strict vector could no longer show why the strict vector is needed, and the
    /// next person would "simplify" it back.</para>
    ///
    /// <para><c>argv[0]</c> is dropped so the two lines are directly comparable — that is the point
    /// of matching the format. It is the executable only when this process was launched AS one,
    /// which is how the harness stages it (<c>fakeclaude/fakeclaude.exe</c>); when it is not,
    /// <c>ARGVSTRICTWARN:</c> says so rather than letting a line that is offset by one read as a
    /// pass.</para>
    /// </summary>
    private static IEnumerable<string> StrictArgvLines()
    {
        // GetCommandLineW, not Environment.CommandLine: the latter is .NET's reconstruction and
        // would re-introduce exactly the parser this method exists to bypass.
        var raw = Marshal.PtrToStringUni(GetCommandLineW()) ?? string.Empty;

        var handle = CommandLineToArgvW(raw, out var count);
        if (handle == IntPtr.Zero)
        {
            yield return "ARGVSTRICT:<unavailable:CommandLineToArgvW returned NULL>";
            yield break;
        }

        string[] argv;
        try
        {
            argv = new string[count];
            for (var i = 0; i < count; i++)
                argv[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(handle, i * IntPtr.Size)) ?? string.Empty;
        }
        finally
        {
            LocalFree(handle);
        }

        if (argv.Length == 0)
        {
            yield return "ARGVSTRICT:<empty>";
            yield break;
        }

        var self = Environment.ProcessPath;
        if (self is not null && !string.Equals(
                Path.GetFileName(argv[0]), Path.GetFileName(self), StringComparison.OrdinalIgnoreCase))
        {
            yield return "ARGVSTRICTWARN:argv[0] is '" + EscapeArgvLine(argv[0]) + "' but this process is '"
                + EscapeArgvLine(self) + "' — the strict vector below may be offset by one";
        }

        yield return "ARGVSTRICT:" + EscapeArgvLine(string.Join("\u241F", argv.Skip(1)));
    }

    /// <summary>The same escaping <c>--echo-args</c> uses, so the two lines compare directly.</summary>
    private static string EscapeArgvLine(string s) =>
        s.Replace("\r", "\\r").Replace("\n", "\\n");

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetCommandLineW();

    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

}
