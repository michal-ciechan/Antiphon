using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Shouldly;

namespace Antiphon.Agents.Pty.Tests;

internal sealed class EffortTestScreen
{
    public static string Capture(int index)
    {
        using var stream = System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream("Card0449.EffortCaptures.json")!;
        using var json = JsonDocument.Parse(stream);
        var capture = json.RootElement.GetProperty("captures")[index];
        var screen = capture.GetProperty("renderedScreen").GetString()!;
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(screen))).ToLowerInvariant()
            .ShouldBe(capture.GetProperty("renderedScreenSha256").GetString());
        Console.WriteLine($"CARD-0449 capture {index + 1}: {capture.GetProperty("sessionId").GetString()} SHA256={capture.GetProperty("renderedScreenSha256").GetString()}");
        return screen;
    }

    /// <summary>
    /// CARD-0453: Claude Code 2.1.327's built-in effort-nudge copy (served copy without a title or
    /// labels: "Switch your default effort to {to}?", "Yes, use {to} effort by default",
    /// "No, keep {from}") painted over the CARD-0449 capture frame and its served body, in the
    /// cancel-first or confirm-first row order the served <c>cancelFirst</c> flag picks.
    /// </summary>
    public static string BuiltInCopy(bool cancelFirst)
    {
        const string keep = "   > No, keep xhigh", change = "     Yes, use high effort by default";
        return Capture(0)
            .Replace("Use Fable 5.1 at high effort by default?", "Switch your default effort to high?")
            .Replace("   > Keep xhigh\n     Switch Fable 5.1 to high effort",
                cancelFirst ? keep + "\n" + change : change + "\n" + keep);
    }

    /// <summary>The CLI focuses the first row: Keep when cancel-first, Switch when confirm-first.</summary>
    public static EffortTestScreen BuiltIn(bool cancelFirst) => new()
    {
        Template = BuiltInCopy(cancelFirst), KeepRow = "No, keep", SwitchRow = "Yes, use",
        Highlight = cancelFirst ? 1 : 2
    };

    public EffortTestScreen(int capture = 0) { Template = Capture(capture); Raw = Template; }
    public string Template { get; set; }

    /// <summary>Option-row prefixes the highlight toggle rewrites; the CARD-0449 capture's by default.</summary>
    public string KeepRow { get; set; } = "Keep";
    public string SwitchRow { get; set; } = "Switch";
    public string Model { get; set; } = "Fable 5.1";
    public string Current { get; set; } = "xhigh";
    public string Suggested { get; set; } = "high";
    public int Highlight { get; set; } = 1;
    public string? MovesOn { get; set; } = "j";
    public int SwallowEnters { get; set; }
    public bool Dialog { get; set; } = true;
    public string? Override { get; set; }
    public string? ResultBanner { get; set; }
    public bool ShowBanner { get; set; } = true;
    public string Composer { get; set; } = "";

    /// <summary>
    /// The cleared screen's hint bar. Set to "" to render no hint line at all — clearance must not
    /// depend on composer chrome, so a future CLI that reworded it cannot fail every launch.
    /// </summary>
    public string HintBar { get; set; } = "? for shortcuts";

    /// <summary>
    /// Non-dialog screens served round-robin after the accepting Enter until exhausted, then the
    /// normal cleared screen. Churn screens count as neither <see cref="ClearObservations"/> nor
    /// <see cref="Dialog"/>: they prove that an unsettled pair never clears and a settled one does.
    /// </summary>
    public IReadOnlyList<string> Churn { get; set; } = [];
    private int _churned;
    public string? AppliedEffort { get; private set; }
    public int? AcceptedOption { get; private set; }
    public string Raw { get; private set; }
    public int Snapshots { get; private set; }
    public int ClearObservations { get; set; }
    public int TokenWrites { get; private set; }
    public Action<EffortTestScreen>? AfterSnapshot { get; set; }
    public Action<EffortTestScreen>? OnSnapshot { get; set; }
    public Action<EffortTestScreen, string>? AfterWrite { get; set; }
    public List<(string Key, TimeSpan At, bool Dialog, int Highlight)> Writes { get; } = [];
    public List<string> Trace { get; } = [];
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public string Screen => Override ?? (Dialog
        ? Template.Replace("Fable 5.1", Model).Replace("xhigh", "CURRENT").Replace("high", Suggested).Replace("CURRENT", Current)
            .Replace("> " + KeepRow, Highlight == 1 ? "> " + KeepRow : "  " + KeepRow)
            .Replace("     " + SwitchRow, Highlight == 2 ? "   > " + SwitchRow : "     " + SwitchRow)
        : (ShowBanner ? $"{Model} with {ResultBanner ?? AppliedEffort ?? Current} effort · Claude Max\n" : "")
            + $"> {Composer}" + (HintBar.Length > 0 ? "\n" + HintBar : ""));

    public Task<string> SnapshotAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Snapshots++;
        OnSnapshot?.Invoke(this);
        var churning = !Dialog && Override is null && _churned < Churn.Count;
        var screen = churning ? Churn[_churned++] : Screen;
        if (!Dialog && Override is null && !churning) ClearObservations++;
        Trace.Add($"{Clock.ElapsedMilliseconds}: read {Snapshots}, dialog={Dialog}, highlight={Highlight}, applied={AppliedEffort}, text={Composer}");
        Raw += "\n" + screen;
        AfterSnapshot?.Invoke(this);
        return Task.FromResult(screen);
    }

    public Task WriteAsync(string key, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Writes.Add((key, Clock.Elapsed, Dialog, Highlight));
        Trace.Add($"{Clock.ElapsedMilliseconds}: write {key.Replace("\r", "Enter")}, dialog={Dialog}, highlight={Highlight}");
        if (Override is null)
        {
            if (Dialog)
            {
                if (key == MovesOn) Highlight = Highlight == 1 ? 2 : 1;
                if (key == "\r" && SwallowEnters-- <= 0)
                {
                    AppliedEffort = Highlight == 1 ? Current : Suggested;
                    AcceptedOption = Highlight;
                    Dialog = false;
                    Composer = "";
                }
            }
            else if (key == "\x15") Composer = "";
            else { Composer += key; TokenWrites++; }
        }
        AfterWrite?.Invoke(this, key);
        return Task.CompletedTask;
    }

    public async Task<ClaudeEffortResolution> ResolveAsync(string[]? args = null, int budgetMs = 8000, CancellationToken ct = default) =>
        await ClaudeEffortPrompt.ResolveAsync(SnapshotAsync, WriteAsync,
            ClaudeEffortIntent.Read(args ?? ["--effort", "xhigh"]), TimeSpan.FromMilliseconds(budgetMs), ct);

    public Task<ClaudeReadinessResult> ReadyAsync(int totalMs = 12000, int maxWrites = 3,
        Task? exited = null, CancellationToken ct = default) => ClaudeStartupReadiness.RunAsync("zzdeadbeef",
        SnapshotAsync, WriteAsync, new("xhigh"), new(
            ComposerProbeOptions.FromMilliseconds(totalMs, 25, 1000, 500, maxWrites),
            TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(7)),
        Trace.Add, exited ?? new TaskCompletionSource().Task, ct);

    public string Evidence => string.Join("\n", Trace);
}
