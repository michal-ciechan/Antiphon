using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration"), ParallelLimiter<ProcessSpawnLimit>]
public sealed class RunnerChildIsolationTests
{
    private const string LogKey = "SessionRunner:SessionLogPath";
    private const string PtyKey = "SessionRunner:PtyHostDir";
    private const string OverridesKey = "Settings:DatabaseOverrides:Enabled";

    [Test]
    public async Task C2676_ChildUsesFixtureStores()
    {
        using var scratch = new Scratch();
        var run = scratch.Run;
        var settings = new SessionRunnerSettings
        {
            SessionLogPath = Path.Combine(run, "logs"),
            PtyHostDir = Path.Combine(run, "pty-hosts"),
        };
        var state = Directory.CreateDirectory(Path.Combine(scratch.Root, "state")).FullName;
        var storePath = Path.Combine(state, "runner-store-id");
        var ambient = SeedDecoy(scratch.Root, "ambient", 1);
        var production = SeedDecoy(scratch.Root, "production", 3);
        var file = Path.Combine(state, RunnerSettingOverridesSource.FileName);
        using (TestTrace.Span("C2676 persisted override control"))
        {
            File.WriteAllText(file, JsonSerializer.Serialize(new { digest = "c2676", values = production }));
            using var config = new ConfigurationManager { ["PhoneHome:StoreIdPath"] = storePath, [OverridesKey] = "true" };
            config.AddCommandLine([$"--{LogKey}", settings.SessionLogPath, $"--{PtyKey}", settings.PtyHostDir]);
            var source = RunnerSettingOverridesSource.AddTo(config);
            source.Path.ShouldBe(file);
            source.Provider.Digest.ShouldBe("c2676");
            config[LogKey].ShouldBe(production[LogKey]);
            config[PtyKey].ShouldBe(production[PtyKey]);
        }
        var before = Snapshot(scratch.Root);

        var info = LocalHttpRunner.Prepare(run, settings);
        // Keep only runtime discovery inputs. No inherited listener, logging or runner settings.
        var env = info.Environment;
        env.Clear();
        foreach (var key in new[] { "PATH", "SystemRoot", "DOTNET_ROOT", "DOTNET_ROOT_X64" })
            if (Environment.GetEnvironmentVariable(key) is { } value) env[key] = value;
        env["TEMP"] = env["TMP"] = env["TMPDIR"] = run;
        env["PhoneHome__Enabled"] = "false";
        env["PhoneHome__StoreIdPath"] = storePath;
        env["PhoneHome__CapacityStatePath"] = Path.Combine(state, "capacity");
        env["Settings__DatabaseOverrides__Enabled"] = "true";
        env["SessionRunner__SessionLogPath"] = ambient[LogKey];
        env["SessionRunner__PtyHostDir"] = ambient[PtyKey];
        env["SessionRunner__BuildSlotsOnly"] = "false";
        env["SessionRunner__HostStats__Enabled"] = "false";
        env["SessionRunner__CodexCliVersion__Executable"] = Path.Combine(run, "missing-cli");
        env["SessionRunner__CodexCliVersion__ResolutionCwd"] = run;

        Guid storeId, sessionId;
        using (TestTrace.Span("C2676 seed ledger and exited manifest"))
        {
            storeId = new RunnerCustodyLedger(Path.Combine(settings.SessionLogPath, "verification-custody")).Store.StoreId;
            storeId.ShouldNotBe(Guid.Empty);
            sessionId = RunnerStartupDiagnosticsTests.SeedTerminal(settings);
        }

        RunnerCapabilitiesDto capabilities;
        RunnerSessionDto[] sessions;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (var runner = await LocalHttpRunner.StartAsync(info, deadline.Token))
        {
            using (TestTrace.Span("C2676 HTTP capabilities"))
                capabilities = (await runner.Http.GetFromJsonAsync<RunnerCapabilitiesDto>("/capabilities", deadline.Token))!;
            using (TestTrace.Span("C2676 HTTP sessions"))
                sessions = (await runner.Http.GetFromJsonAsync<RunnerSessionDto[]>("/sessions", deadline.Token))!;
        }

        var after = Snapshot(scratch.Root);
        var actual = sessions.Select(s => (s.SessionId, s.Status, s.ExitCode)).ToArray();
        capabilities.RunnerStoreId.ShouldBe(storeId,
            $"fixture-store (decoy: {MatchingDecoy(after, capabilities.RunnerStoreId)}, sessions: [{string.Join(", ", actual)}])");
        actual.ShouldBe([(sessionId, "Exited", (int?)17)], "fixture-session");
        after.ToArray().ShouldBe(before.ToArray(), "decoys-intact");
    }

    private static Dictionary<string, string> SeedDecoy(string root, string name, byte marker)
    {
        using var span = TestTrace.Span("C2676 seed decoy");
        var logs = Directory.CreateDirectory(Path.Combine(root, name, "logs")).FullName;
        var hosts = Directory.CreateDirectory(Path.Combine(root, name, "pty-hosts")).FullName;
        File.WriteAllBytes(Path.Combine(logs, "marker"), [marker]);
        File.WriteAllBytes(Path.Combine(hosts, "marker"), [(byte)(marker + 1)]);
        return new() { [LogKey] = logs, [PtyKey] = hosts };
    }

    private static SortedDictionary<string, string?> Snapshot(string root)
    {
        using var span = TestTrace.Span("C2676 snapshot decoy trees and state");
        var entries = new SortedDictionary<string, string?>(StringComparer.Ordinal);
        foreach (var name in new[] { "ambient", "production", "state" })
        foreach (var entry in new DirectoryInfo(Path.Combine(root, name)).EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            entries.Add(Path.GetRelativePath(root, entry.FullName),
                entry is DirectoryInfo ? null : Convert.ToBase64String(File.ReadAllBytes(entry.FullName)));
        return entries;
    }

    private static string MatchingDecoy(IReadOnlyDictionary<string, string?> entries, Guid? observed)
    {
        foreach (var name in new[] { "ambient", "production" })
        {
            var key = Path.Combine(name, "logs", "verification-custody", "store.json");
            if (!entries.TryGetValue(key, out var bytes) || bytes is null) continue;
            using var identity = JsonDocument.Parse(Convert.FromBase64String(bytes));
            if (identity.RootElement.GetProperty("storeId").GetGuid() == observed) return name;
        }
        return "none";
    }

    [Test]
    public void C2676_LogSibling()
    {
        using var span = TestTrace.Span("C2676 log admission");
        using var scratch = new Scratch();
        var sibling = scratch.Run + "-other";
        var settings = new SessionRunnerSettings
        {
            SessionLogPath = Path.Combine(sibling, "logs"),
            PtyHostDir = Path.Combine(scratch.Run, "hosts"),
        };
        Should.Throw<ArgumentException>(() => LocalHttpRunner.Prepare(scratch.Run, settings), "log-outside")
            .ParamName.ShouldBe("logPath");
        Directory.Exists(sibling).ShouldBeFalse("before-write");
        Directory.EnumerateFileSystemEntries(scratch.Run).ShouldBeEmpty();

        var nested = Path.Combine(scratch.Run, "unused", "..", "nested", "hosts");
        var info = new ProcessStartInfo();
        foreach (var arg in new[] { "--PhoneHome:Enabled", "true", $"--{OverridesKey}", "true",
                     $"--{LogKey}", sibling, $"--{PtyKey}", sibling })
            info.ArgumentList.Add(arg);
        RunnerChildDirectories.Create(scratch.Run, scratch.Run, nested).ApplyTo(info);
        using var config = new ConfigurationManager();
        config.AddCommandLine(info.ArgumentList.ToArray());
        config["PhoneHome:Enabled"].ShouldBe("false", "local-only");
        config[OverridesKey].ShouldBe("false", "admitted-paths");
        config[LogKey].ShouldBe(scratch.Run, "admitted-paths");
        config[PtyKey].ShouldBe(Path.Combine(scratch.Run, "nested", "hosts"), "admitted-paths");
    }

    [Test]
    public void C2676_PtyEscape()
    {
        using var span = TestTrace.Span("C2676 PTY admission");
        using var scratch = new Scratch();
        var settings = new SessionRunnerSettings
        {
            SessionLogPath = Path.Combine(scratch.Run, "logs"),
            PtyHostDir = Path.Combine(scratch.Run, "..", "outside", "hosts"),
        };
        Should.Throw<ArgumentException>(() => LocalHttpRunner.Prepare(scratch.Run, settings), "pty-outside")
            .ParamName.ShouldBe("ptyHostDir");
        Directory.Exists(settings.SessionLogPath).ShouldBeFalse("before-write");
        Directory.Exists(Path.Combine(scratch.Root, "outside")).ShouldBeFalse("before-write");
    }

    [Test]
    public void C2676_LinkedPath()
    {
        using var span = TestTrace.Span("C2676 link and inspection refusal");
        using var scratch = new Scratch();
        var sibling = Directory.CreateDirectory(Path.Combine(scratch.Root, "outside")).FullName;
        var marker = Path.Combine(sibling, "marker");
        File.WriteAllBytes(marker, [42]);
        var bridge = Path.Combine(scratch.Run, "bridge");
        using var link = DirectoryLink.TryCreate(bridge, sibling);
        link.ShouldNotBeNull("The fixture needs a directory link");
        var logs = Path.Combine(scratch.Run, "logs");
        void RejectLink(string root, string hosts, string label)
        {
            var settings = new SessionRunnerSettings { SessionLogPath = Path.Combine(root, "logs"), PtyHostDir = hosts };
            Should.Throw<InvalidOperationException>(() => LocalHttpRunner.Prepare(root, settings), label)
                .Message.ShouldContain("reparse point");
        }
        RejectLink(scratch.Run, Path.Combine(bridge, "missing"), "linked-parent");
        RejectLink(scratch.Run, bridge, "linked-leaf");
        RejectLink(bridge, Path.Combine(bridge, "hosts"), "linked-root");
        Directory.Exists(logs).ShouldBeFalse("before-write");
        Directory.GetFileSystemEntries(sibling).ShouldBe([marker]);
        File.ReadAllBytes(marker).ShouldBe(new byte[] { 42 });

        var oversized = Path.GetFullPath(Path.Combine(scratch.Run, new string('x', 1024)));
        var error = Should.Throw<IOException>(() => File.GetAttributes(oversized));
        error.ShouldNotBeOfType<FileNotFoundException>();
        error.ShouldNotBeOfType<DirectoryNotFoundException>();
        Should.Throw<IOException>(() => RunnerChildDirectories.Create(scratch.Run, logs, oversized), "inspection-error")
            .GetType().ShouldBe(error.GetType());
        Directory.Exists(logs).ShouldBeFalse("before-write");
    }

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("c2676-").FullName;
        public string Run { get; }
        public Scratch() => Run = Directory.CreateDirectory(Path.Combine(Root, "run")).FullName;

        public void Dispose()
        {
            using var span = TestTrace.Span("C2676 scratch cleanup");
            Directory.Delete(Root, recursive: true);
        }
    }
}
