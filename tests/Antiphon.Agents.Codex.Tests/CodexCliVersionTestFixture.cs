using Antiphon.Tests.TestHelpers;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.SessionRunner.Tests;

internal sealed class CodexCliVersionTestFixture : IDisposable
{
    internal static readonly DateTimeOffset T = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "c959-" + Guid.NewGuid().ToString("N"));
    public FakeTimeProvider Clock { get; } = new(T);
    public List<ProcessStartInfo> Starts { get; } = [];
    public List<string> Reads { get; } = [];
    public List<Process> Children { get; } = [];
    public string Mode { get; set; } = "success";
    public Func<ProcessStartInfo, string>? ChildMode { get; set; }
    public string Executable { get; }
    public string EmptyPath { get; }
    public object? Probe { get; private set; }
    public SessionRunnerRuntime Runtime { get; }
    public RunnerBuildDto Build { get; } = new("test", "d40c1670", T.UtcDateTime, T.UtcDateTime);
    public int AuthOpens { get; private set; }
    public List<bool> EmptyHomes { get; } = [];

    public CodexCliVersionTestFixture(TimeProvider? probeClock = null)
    {
        Directory.CreateDirectory(Root);
        // An empty PATH value falls back to the host PATH in Windows launch resolution.
        EmptyPath = Directory.CreateDirectory(Path.Combine(Root, "empty-path")).FullName;
        Executable = Path.Combine(Root, OperatingSystem.IsWindows() ? "codex.exe" : "codex");
        // A real native executable-format fixture; execution is redirected solely at process I/O.
        File.Copy(Environment.ProcessPath!, Executable);
        Runtime = new SessionRunnerRuntime(Options.Create(new SessionRunnerSettings { SessionLogPath = Root }),
            NullLogger<SessionRunnerRuntime>.Instance, timeProvider: Clock);
        // Herdr/Codex extraction slice 15 moved the probe into Antiphon.SessionRunner.Codex; an older producer has it
        // in the runner assembly, and the baseline's actual producer has neither.
        var probeType = typeof(SessionRunnerRuntime).Assembly.GetType("Antiphon.SessionRunner.CodexCliVersionProbe")
            ?? CodexRunnerAssembly()?.GetType("Antiphon.SessionRunner.CodexCliVersionProbe");
        var probeSeam = typeof(SessionRunnerRuntime).GetProperty("CodexCliProbe", BindingFlags.Instance | BindingFlags.NonPublic);
        if (probeType is null)
        {
            // The one producer the fixture deliberately allows without a probe is the baseline's, which predates the
            // probe altogether: its runtime has no CodexCliProbe seam either, so there is no probe evidence to build.
            if (probeSeam is null) return;
            // Slice 17b: anything else is a moved or renamed probe, and the tests would pass vacuously on Local().
            throw new ShouldAssertException(
                "SessionRunnerRuntime has a CodexCliProbe seam, but Antiphon.SessionRunner.CodexCliVersionProbe is in "
                + "neither Antiphon.SessionRunner nor Antiphon.SessionRunner.Codex. A rename or move must update "
                + "CodexCliVersionTestFixture; the probe tests must not fall back to building no probe.");
        }
        var settingsType = probeType.Assembly.GetType("Antiphon.SessionRunner.CodexCliVersionSettings")!;
        var settings = Activator.CreateInstance(settingsType)!;
        settingsType.GetProperty("Executable")!.SetValue(settings, Executable);
        settingsType.GetProperty("ResolutionCwd")!.SetValue(settings, Root);
        var options = typeof(Options).GetMethod("Create")!.MakeGenericMethod(settingsType).Invoke(null, [settings]);
        Probe = Activator.CreateInstance(probeType, probeClock ?? Clock, new PhoneHomeProcessIdentity(), options,
            (Func<ProcessStartInfo, Process>)Start,
            (Func<string, int, byte[]>)Read);
        probeSeam.ShouldNotBeNull("the CodexCliVersionProbe type exists, so SessionRunnerRuntime must expose its CodexCliProbe seam")
            .SetValue(Runtime, Probe);
    }

    public JsonElement Local() => JsonSerializer.SerializeToElement(Runtime.DescribeCapabilities(Build, [SessionBackends.PtyHost], []), Web);
    public JsonElement Registration() => JsonSerializer.SerializeToElement(new PhoneHomeRuntimeAdapter(Runtime, Build).Capabilities(), Web);

    public async Task<JsonElement> Attempt(string? executable = null, bool force = true, CancellationToken ct = default,
        string? resolutionCwd = null, string? path = null, string? pathExt = null, string? codexJsPrefix = null)
    {
        if (Probe is null) return Local();
        var requestType = typeof(RunnerCapabilitiesDto).Assembly.GetType("Antiphon.SessionRunner.Contracts.RunnerCodexCliProbeRequest")!;
        var request = Activator.CreateInstance(requestType, executable ?? Executable, resolutionCwd ?? Root, path, pathExt, codexJsPrefix)!;
        var task = (Task)Probe.GetType().GetMethod("ProbeAsync")!.Invoke(Probe, [request, force, ct])!;
        await task;
        return JsonSerializer.SerializeToElement(task.GetType().GetProperty("Result")!.GetValue(task), Web);
    }

    /// <summary>The runner's Codex assembly when the producer under test ships one, else null.</summary>
    private static System.Reflection.Assembly? CodexRunnerAssembly()
    {
        try { return System.Reflection.Assembly.Load(new AssemblyName("Antiphon.SessionRunner.Codex")); }
        catch (FileNotFoundException) { return null; }
    }

    public async Task Refresh(CancellationToken ct = default)
    {
        if (Probe is not null)
            await (Task)Probe.GetType().GetMethod("RefreshDefaultAsync")!.Invoke(Probe, [ct])!;
    }

    public async Task WaitForReceiptAsync(string mode, int? ordinal = null)
    {
        var receipt = Path.Combine(Root, "receipts-" + (ordinal ?? Starts.Count), mode + ".json");
        var limit = Stopwatch.StartNew();
        while (!File.Exists(receipt) && limit.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
        if (!File.Exists(receipt)) throw new InvalidOperationException("owned child did not become ready");
    }

    public bool ReceiptIsAlive(string mode, int? ordinal = null)
    {
        var path = Path.Combine(Root, "receipts-" + (ordinal ?? Starts.Count), mode + ".json");
        var receipt = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        var pid = receipt.GetProperty("pid").GetInt32();
        try
        {
            using var process = Process.GetProcessById(pid);
            if (process.HasExited || !MatchesReceipt(process, receipt)) return false;
            // A killed grandchild may await the container init's waitpid; it has no live code or pipe.
            if (!OperatingSystem.IsWindows() && File.Exists($"/proc/{pid}/stat"))
            {
                var stat = File.ReadAllText($"/proc/{pid}/stat");
                if (stat[(stat.LastIndexOf(')') + 2)..].StartsWith('Z')) return false;
            }
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    public static string? Text(JsonElement value, string field) =>
        value.TryGetProperty(field, out var member) && member.ValueKind != JsonValueKind.Null ? member.GetString() : null;

    private byte[] Read(string path, int max)
    {
        Reads.Add(path);
        if (Path.GetFileName(path) == "auth.json") { AuthOpens++; throw new InvalidOperationException("auth read prohibited"); }
        using var stream = File.OpenRead(path);
        var buffer = new byte[Math.Min(max, (int)Math.Min(stream.Length, max))];
        stream.ReadExactly(buffer);
        return buffer;
    }

    private Process Start(ProcessStartInfo actual)
    {
        Starts.Add(actual);
        EmptyHomes.Add(Directory.Exists(actual.Environment["CODEX_HOME"]!)
            && !Directory.EnumerateFileSystemEntries(actual.Environment["CODEX_HOME"]!).Any());
        var receipts = Path.Combine(Root, "receipts-" + Starts.Count);
        Directory.CreateDirectory(receipts);
        var child = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = actual.WorkingDirectory
        };
        child.Environment.Clear();
        foreach (var item in actual.Environment) child.Environment[item.Key] = item.Value;
        // The owned child is the staged custody child's codex-version mode (unit 40; it was CodexVersionChild.ps1 under
        // pwsh). version-old, version-floor, version-0170 and version-0177 are its literal fixed records.
        foreach (var arg in new[] { ChildProgram, "codex-version", ChildMode?.Invoke(actual) ?? Mode, receipts })
            child.ArgumentList.Add(arg);
        var process = Process.Start(child)!;
        // Keep an independent observation/rescue handle; the product owns and disposes its handle.
        Children.Add(Process.GetProcessById(process.Id));
        return process;
    }

    private static string ChildProgram =>
        TestHelperOutput.PathOf("Antiphon.CustodyTestChild") is var path && File.Exists(path)
            ? path : throw new InvalidOperationException("missing owned child fixture");

    private static bool MatchesReceipt(Process process, JsonElement receipt)
    {
        if (!OperatingSystem.IsLinux())
            return process.StartTime.ToUniversalTime() == receipt.GetProperty("startedUtc").GetDateTime().ToUniversalTime();
        // Linux Process.StartTime converts monotonic ticks to wall time per process.
        // The kernel start tick is stable across parent exit/reparenting and binds PID reuse exactly.
        var stat = File.ReadAllText($"/proc/{process.Id}/stat");
        return stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19]
            == receipt.GetProperty("kernelStartTicks").GetString();
    }

    public void RescueLeaves()
    {
        // Independent rescue owner, including grandchildren left alive by product cleanup defects.
        foreach (var receipt in Directory.EnumerateFiles(Root, "*.json", SearchOption.AllDirectories))
        {
            if (!Path.GetFileName(receipt).Equals("leaf.json", StringComparison.Ordinal)) continue;
            var data = JsonDocument.Parse(File.ReadAllText(receipt)).RootElement;
            try
            {
                using var process = Process.GetProcessById(data.GetProperty("pid").GetInt32());
                if (MatchesReceipt(process, data) && !process.HasExited) Stop(process);
            }
            catch (ArgumentException) { }
        }
    }

    private static void Stop(Process process)
    {
        process.Kill(entireProcessTree: true);
        if (!process.WaitForExit(5000)) throw new IOException($"Codex fixture child pid={process.Id} did not exit");
    }

    public void Dispose()
    {
        RescueLeaves();
        foreach (var process in Children)
        {
            if (!process.HasExited) Stop(process);
            process.Dispose();
        }
        if (Probe is IDisposable disposable) disposable.Dispose();
        ReadOnlyDirectory.Delete(Root);
    }

    private static JsonSerializerOptions Web => new(JsonSerializerDefaults.Web);
}
