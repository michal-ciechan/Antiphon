using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(20_000)]
public sealed partial class CodexSubscriptionUsageProbeTests
{
    [Test]
    [Arguments("verified", CodexQuotaReadStatus.Observed)]
    [Arguments("other-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("other-user", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("changed-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("wrong-limits-owner", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("no-owner-proof", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("auth-update", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("startup-then-auth-update", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("rotated-generation", CodexQuotaReadStatus.BindingSuperseded)]
    [Arguments("oversize", CodexQuotaReadStatus.Unavailable)]
    [Arguments("invalid-window", CodexQuotaReadStatus.InvalidReading)]
    [Arguments("timeout", CodexQuotaReadStatus.TimedOut)]
    public async Task Pinned_stdio_replay_requires_the_same_verified_owner_and_reaps_the_child(
        string scenario, CodexQuotaReadStatus expected, CancellationToken ct)
    {
        using var replay = TestTrace.ChunkSpan("standing Codex stdio exchange");
        await using var fixture = new Replay(scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Request.ShouldBe(fixture.Request);
        answer.Status.ShouldBe(expected);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        if (scenario == "timeout")
            File.Exists(Path.Combine(fixture.Home, "limits-read")).ShouldBeTrue();

        if (expected == CodexQuotaReadStatus.Observed)
        {
            answer.HasValidReadings.ShouldBeTrue();
            answer.Primary.ShouldBe(new CodexQuotaWindow(300, 73, DateTimeOffset.FromUnixTimeSeconds(1796304600)));
            answer.Secondary.ShouldBe(new CodexQuotaWindow(10080, 45, null));
        }
        else
        {
            answer.Primary.ShouldBeNull();
            answer.Secondary.ShouldBeNull();
        }
    }

    [Test]
    public async Task Dispatcher_refuses_a_foreign_runner_store_before_starting_a_child(CancellationToken ct)
    {
        await using var fixture = new Replay("verified");
        var foreign = fixture.Request with { RunnerStoreId = Guid.NewGuid() };
        var answer = await fixture.DispatchAsync(foreign, ct);

        answer.Status.ShouldBe(CodexQuotaReadStatus.BindingSuperseded);
        answer.Primary.ShouldBeNull();
        fixture.Child.ShouldBeNull();
    }

    [Test]
    public async Task Dedicated_home_cannot_overlap_the_interactive_home(CancellationToken ct)
    {
        await using var fixture = new Replay("verified");
        fixture.Settings.CodexHome = fixture.Home;

        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        answer.Primary.ShouldBeNull();
        fixture.Child.ShouldBeNull();
    }

    [Test]
    public async Task Next_probe_reaps_child_retained_after_failed_termination(CancellationToken ct)
    {
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", child =>
        {
            if (++killAttempts == 1)
                throw new System.ComponentModel.Win32Exception("synthetic termination failure");
            child.Kill(entireProcessTree: true);
        });
        var first = await fixture.DispatchAsync(fixture.Request, ct);
        first.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        killAttempts.ShouldBe(1);
        var firstChild = fixture.Child.ShouldNotBeNull();
        firstChild.HasExited.ShouldBeFalse();

        fixture.Scenario = "verified";
        var next = await fixture.DispatchAsync(fixture.Request, ct);

        killAttempts.ShouldBe(2, "the next probe must retry termination with the retained process handle");
        firstChild.HasExited.ShouldBeTrue();
        next.Status.ShouldBe(CodexQuotaReadStatus.Observed);
        fixture.Child.ShouldNotBeSameAs(firstChild);
    }

    [Test]
    public async Task Rotation_reaps_retained_children_before_serving_the_new_home(CancellationToken ct)
    {
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", child =>
        {
            if (++killAttempts % 2 == 1)
                throw new System.ComponentModel.Win32Exception("synthetic termination failure");
            child.Kill(entireProcessTree: true);
        });
        var request = fixture.Request;
        for (var generation = 1; generation <= 2; generation++)
        {
            fixture.Scenario = "timeout";
            var first = await fixture.DispatchAsync(request, ct);
            first.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
            var retained = fixture.Child.ShouldNotBeNull();
            retained.HasExited.ShouldBeFalse();

            request = fixture.RotateBinding(request);
            fixture.Scenario = "verified";
            var next = await fixture.DispatchAsync(request, ct);

            retained.HasExited.ShouldBeTrue("a request for the new generation must reap the previous child");
            next.Status.ShouldBe(CodexQuotaReadStatus.Observed);
            killAttempts.ShouldBe(2 * generation);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Opted_out_probe_reaps_a_retained_child_without_another_request(bool dispose, CancellationToken ct)
    {
        var terminated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", child =>
        {
            if (++killAttempts == 1)
                throw new System.ComponentModel.Win32Exception("synthetic termination failure");
            child.Kill(entireProcessTree: true);
            terminated.SetResult();
        });
        var unavailable = await fixture.DispatchAsync(fixture.Request, ct);
        unavailable.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        var retained = fixture.Child.ShouldNotBeNull();
        retained.HasExited.ShouldBeFalse();

        fixture.Settings.CodexQuota.Enabled = false;
        if (dispose)
            await fixture.Probe.DisposeAsync();
        else
            fixture.Clock.Advance(TimeSpan.FromMinutes(1));

        await terminated.Task.WaitAsync(ct);
        await retained.WaitForExitAsync(ct);
        retained.HasExited.ShouldBeTrue();
        fixture.ChildCount.ShouldBe(1);
        killAttempts.ShouldBe(2);
    }

    [Test]
    public async Task Startup_account_update_after_first_read_preserves_the_verified_owner(CancellationToken ct)
    {
        await using var fixture = new Replay("startup-update");
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(CodexQuotaReadStatus.Observed);
        answer.Primary!.RemainingPercent.ShouldBe(73);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
    }

    [Test]
    public async Task Overlapping_requests_for_one_home_start_only_one_child(CancellationToken ct)
    {
        await using var fixture = new Replay("timeout");
        using var firstCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = fixture.DispatchAsync(fixture.Request, firstCancellation.Token);
        try
        {
            var child = fixture.Child.ShouldNotBeNull();
            first.IsCompleted.ShouldBeFalse();
            child.HasExited.ShouldBeFalse();

            fixture.Scenario = "verified";
            var second = await fixture.DispatchAsync(fixture.Request with { RequestId = Guid.NewGuid() }, ct);

            fixture.ChildCount.ShouldBe(1, "one physical home must admit only one child at a time");
            second.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
            second.Primary.ShouldBeNull();
        }
        finally
        {
            firstCancellation.Cancel();
            try { await first; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task Independent_home_is_served_while_another_home_retains_a_child(CancellationToken ct)
    {
        var killAttempts = 0;
        await using var fixture = new Replay("timeout", _ =>
        {
            ++killAttempts;
            throw new System.ComponentModel.Win32Exception("synthetic termination failure");
        });
        var independent = fixture.AddBinding();
        var first = await fixture.DispatchAsync(fixture.Request, ct);
        first.Status.ShouldBe(CodexQuotaReadStatus.Unavailable);
        var retained = fixture.Child.ShouldNotBeNull();
        retained.HasExited.ShouldBeFalse();

        fixture.Scenario = "verified";
        var next = await fixture.DispatchAsync(independent, ct);

        next.Status.ShouldBe(CodexQuotaReadStatus.Observed, "a retained child owns only its own home");
        next.Primary!.RemainingPercent.ShouldBe(73);
        fixture.Child.ShouldNotBeSameAs(retained);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        retained.HasExited.ShouldBeFalse();
        killAttempts.ShouldBe(2, "a cleanup attempt must leave another home available even when termination fails");
        fixture.Logs.Count(line => line.StartsWith("[Warning]", StringComparison.Ordinal)
            && line.Contains("child exit could not be confirmed", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Test]
    [Arguments("late-startup-unchanged", CodexQuotaReadStatus.Observed)]
    [Arguments("late-startup-crossed-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("late-startup-crossed-user", CodexQuotaReadStatus.AccountUnverified)]
    public async Task Startup_update_after_second_read_requires_confirmation_of_both_ids(
        string scenario, CodexQuotaReadStatus expected, CancellationToken ct)
    {
        await using var fixture = new Replay(scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(expected);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        if (expected == CodexQuotaReadStatus.Observed)
            answer.Primary!.RemainingPercent.ShouldBe(73);
        else
            answer.Primary.ShouldBeNull();
        File.Exists(Path.Combine(fixture.Home, "limits-read")).ShouldBe(expected == CodexQuotaReadStatus.Observed,
            "an identity crossed during startup must be refused before reading quota");
    }

    [Test]
    [Arguments("startup-during-limits-unchanged", CodexQuotaReadStatus.Observed)]
    [Arguments("startup-during-limits-crossed-workspace", CodexQuotaReadStatus.AccountUnverified)]
    [Arguments("startup-during-limits-crossed-user", CodexQuotaReadStatus.AccountUnverified)]
    public async Task Startup_update_during_limits_requires_a_fresh_exchange_for_the_same_owner(
        string scenario, CodexQuotaReadStatus expected, CancellationToken ct)
    {
        await using var fixture = new Replay(scenario);
        var answer = await fixture.DispatchAsync(fixture.Request, ct);

        answer.Status.ShouldBe(expected);
        fixture.ChildCount.ShouldBe(1);
        fixture.Child.ShouldNotBeNull().HasExited.ShouldBeTrue();
        if (expected == CodexQuotaReadStatus.Observed)
        {
            answer.Primary.ShouldBe(new CodexQuotaWindow(300, 73, DateTimeOffset.FromUnixTimeSeconds(1796304600)));
            answer.Secondary.ShouldBe(new CodexQuotaWindow(10080, 45, null));
        }
        else
        {
            answer.Primary.ShouldBeNull();
            answer.Secondary.ShouldBeNull();
        }
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("synthetic-system-root")]
    public async Task Process_environment_handles_absent_empty_and_populated_system_root(string? systemRoot)
    {
        await using var fixture = new Replay("verified");
        var start = CodexSubscriptionUsageProbe.CreateStartInfo(
            fixture.Settings, fixture.Settings.CodexQuota.Bindings.Single(), systemRoot, out _, fixture.AdditionalInteractiveHomes);

        start.Environment["CODEX_HOME"].ShouldBe(fixture.Home);
        if (string.IsNullOrEmpty(systemRoot))
            start.Environment.ContainsKey("SystemRoot").ShouldBeFalse();
        else
            start.Environment["SystemRoot"].ShouldBe(systemRoot);
    }

    private sealed class Replay : IAsyncDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), $"c0290-probe-{Guid.NewGuid():N}");
        private readonly PhoneHomeCommandDispatcher _dispatcher;
        private readonly List<Process> _children = [];

        public CodexQuotaReadRequest Request { get; } = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1);
        public PhoneHomeSettings Settings { get; }
        public string Home { get; }
        public Process? Child => _children.LastOrDefault();
        public int ChildCount => _children.Count;
        public List<string> Logs { get; } = [];
        public FakeTimeProvider Clock { get; } = new();
        public CodexSubscriptionUsageProbe Probe { get; }
        public string Scenario { get; set; }
        public string?[] AdditionalInteractiveHomes => [null, Path.Combine(_root, "profile", ".codex")];

        public Replay(string scenario, Action<Process>? kill = null)
        {
            Scenario = scenario;
            var executable = PowerShell();
            var binding = new CodexQuotaProbeBinding
            {
                BindingId = Request.BindingId, Generation = 1, UserId = "user-synthetic-a", WorkspaceId = "workspace-synthetic-a",
            };
            var probeRoot = Path.Combine(_root, "quota");
            Home = Directory.CreateDirectory(Path.Combine(probeRoot, $"{Request.BindingId:N}-1")).FullName;
            File.WriteAllText(Path.Combine(Home, "auth.json"), "{}");
            var storePath = Path.Combine(_root, "registration-store");
            File.WriteAllText(storePath, Request.RunnerStoreId.ToString("D"));
            Settings = new PhoneHomeSettings
            {
                Enabled = true,
                StoreIdPath = storePath,
                CodexHome = Path.Combine(_root, "interactive"),
                CodexQuota = new CodexQuotaProbeSettings
                {
                    Enabled = true, QualifiedVersion = "0.169.1", HomeRoot = probeRoot, Executable = executable,
                    Bindings = [binding],
                },
            };
            var budget = TimeSpan.FromSeconds(scenario == "timeout" ? 5 : 8);
            Probe = new CodexSubscriptionUsageProbe(() => Settings, Start, budget,
                new ListLogger<CodexSubscriptionUsageProbe>(Logs), kill, AdditionalInteractiveHomes, Clock);
            _dispatcher = new PhoneHomeCommandDispatcher(null!, Settings, codexQuota: Probe);
        }

        public CodexQuotaReadRequest AddBinding()
        {
            var binding = Settings.CodexQuota.Bindings.Single() with { BindingId = Guid.NewGuid() };
            CreateHome(binding);
            Settings.CodexQuota.Bindings = [.. Settings.CodexQuota.Bindings, binding];
            return Request with { RequestId = Guid.NewGuid(), BindingId = binding.BindingId };
        }

        public CodexQuotaReadRequest RotateBinding(CodexQuotaReadRequest request)
        {
            var binding = Settings.CodexQuota.Bindings.Single() with { Generation = request.Generation + 1 };
            CreateHome(binding);
            Settings.CodexQuota.Bindings = [binding];
            return request with { RequestId = Guid.NewGuid(), Generation = binding.Generation };
        }

        private void CreateHome(CodexQuotaProbeBinding binding)
        {
            var home = Directory.CreateDirectory(Path.Combine(Settings.CodexQuota.HomeRoot, $"{binding.BindingId:N}-{binding.Generation}"));
            File.WriteAllText(Path.Combine(home.FullName, "auth.json"), "{}");
        }

        public async Task<CodexQuotaReadResult> DispatchAsync(CodexQuotaReadRequest request, CancellationToken ct)
        {
            var frame = new PhoneHomeFrame(PhoneHomeFrameKind.Request, 1, Guid.NewGuid(), PhoneHomeOperation.ReadCodexQuota,
                JsonSerializer.SerializeToElement(request, PhoneHomeFraming.Json));
            var response = await _dispatcher.DispatchAsync(frame, ct);
            response.Kind.ShouldBe(PhoneHomeFrameKind.Result);
            response.RequestId.ShouldBe(frame.RequestId);
            response.Operation.ShouldBe(PhoneHomeOperation.ReadCodexQuota);
            return response.Payload!.Value.Deserialize<CodexQuotaReadResult>(PhoneHomeFraming.Json)!;
        }

        private Process Start(ProcessStartInfo start)
        {
            start.ArgumentList.ShouldBe(new[] { "app-server", "--listen", "stdio://" });
            start.FileName.ShouldBe(Settings.CodexQuota.Executable);
            Settings.CodexQuota.Bindings.ShouldContain(binding =>
                Path.Combine(Settings.CodexQuota.HomeRoot, $"{binding.BindingId:N}-{binding.Generation}") == start.WorkingDirectory);
            start.Environment["CODEX_HOME"].ShouldBe(start.WorkingDirectory);
            start.Environment.ContainsKey("OPENAI_API_KEY").ShouldBeFalse();
            start.Environment.ContainsKey("CODEX_API_KEY").ShouldBeFalse();
            start.Environment.Keys.ShouldAllBe(key => key == "CODEX_HOME" || key == "HOME" || key == "USERPROFILE" || key == "SystemRoot");
            if (Environment.GetEnvironmentVariable("SystemRoot") is { Length: > 0 } systemRoot)
                start.Environment["SystemRoot"].ShouldBe(systemRoot);
            else
                start.Environment.ContainsKey("SystemRoot").ShouldBeFalse();

            start.RedirectStandardInput.ShouldBeTrue();
            start.RedirectStandardOutput.ShouldBeTrue();
            start.RedirectStandardError.ShouldBeTrue();
            start.ArgumentList.Clear();
            var script = $"$scenario = '{Scenario}'\n" + StdioReplay;
            foreach (var arg in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand",
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
                start.ArgumentList.Add(arg);
            if (Scenario == "rotated-generation")
                Settings.CodexQuota.Bindings = [Settings.CodexQuota.Bindings.Single() with { Generation = 2 }];
            var child = Process.Start(start) ?? throw new InvalidOperationException("Synthetic stdio child did not start.");
            _children.Add(Process.GetProcessById(child.Id));
            return child;
        }

        public async ValueTask DisposeAsync()
        {
            await Probe.DisposeAsync();
            foreach (var child in _children)
            {
                using (child)
                {
                    if (child.HasExited)
                        continue;
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit(2_000).ShouldBeTrue("the fixture must reap its replay child");
                }
            }
            Directory.Delete(_root, recursive: true);
        }

        private static string PowerShell() =>
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .SelectMany(directory => new[] { Path.Combine(directory, "pwsh"), Path.Combine(directory, "pwsh.exe") })
                .Where(Path.IsPathFullyQualified).First(File.Exists);
    }

    // Sanitized 0.169.1 wire shape. The fake fails the exchange if any extra request
    // arrives, including login, refresh, thread creation or a prompt.
    private const string StdioReplay = """
        $ErrorActionPreference = 'Stop'
        function Request($method, $id) {
            $request = [Console]::ReadLine() | ConvertFrom-Json
            if ($null -eq $request -or $request.method -cne $method -or $request.id -ne $id) { exit 31 }
            return $request
        }
        function Reply($id, $result) {
            [Console]::WriteLine((@{ id = $id; result = $result } | ConvertTo-Json -Compress -Depth 12))
        }
        function Account($id, $user, $workspace) {
            Reply $id @{
                account = @{type = 'chatgpt'; email = 'synthetic@example.invalid'; planType = 'pro'}
                userId = $user
                workspaceRouting = @{ chatgptAccountId = $workspace; backendOrigin = 'https://example.invalid'; accountRoutingOverride = 'NO_CONSTRAINT' }
            }
        }
        $init = Request 'initialize' 1
        if (!$init.params.capabilities.experimentalApi -or !$init.params.capabilities.explicitGatewayOauth) { exit 32 }
        Reply 1 @{userAgent = 'antiphon-quota/0.169.1 (synthetic)'; codexHome = $env:CODEX_HOME}
        $null = Request 'initialized' $null
        $pre = Request 'account/read' 2
        if ($pre.params.refreshToken -ne $false) { exit 33 }
        $workspace = if ($scenario -eq 'other-workspace') { 'workspace-synthetic-b' } else { 'workspace-synthetic-a' }
        $user = if ($scenario -eq 'other-user') { 'user-synthetic-b' } else { 'user-synthetic-a' }
        Account 2 $user $workspace
        if ($scenario -in 'startup-update', 'startup-then-auth-update') {
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
        }
        $baseline = Request 'account/read' 3
        if ($baseline.params.refreshToken -ne $false) { exit 39 }
        Account 3 $user $workspace
        if ($scenario.StartsWith('late-startup-')) {
            [System.Threading.Thread]::Sleep(100)
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
            $limits = [Console]::ReadLine() | ConvertFrom-Json
            if ($limits.method -ceq 'account/read' -and $limits.id -eq 6 -and $limits.params.refreshToken -eq $false) {
                $newUser = if ($scenario -eq 'late-startup-crossed-user') { 'user-synthetic-b' } else { $user }
                $newWorkspace = if ($scenario -eq 'late-startup-crossed-workspace') { 'workspace-synthetic-b' } else { $workspace }
                Account 6 $newUser $newWorkspace
                $limits = [Console]::ReadLine() | ConvertFrom-Json
            }
            if ($null -eq $limits) { exit 0 }
            if ($limits.method -cne 'account/rateLimits/read' -or $limits.id -ne 4) { exit 40 }
            [System.IO.File]::WriteAllText((Join-Path $env:CODEX_HOME 'limits-read'), 'ready')
        } else {
            $limits = Request 'account/rateLimits/read' 4
        }
        if (!$limits.params.excludeResetCreditDetails -or $limits.params.supportsLunaReserve -ne $false) { exit 34 }
        if ($scenario -eq 'timeout') {
            [System.IO.File]::WriteAllText((Join-Path $env:CODEX_HOME 'limits-read'), 'ready')
            [System.Threading.Thread]::Sleep(60000)
            exit 35
        }
        if ($scenario -eq 'oversize') { [Console]::WriteLine('x' * 66000); exit 36 }
        $startupDuringLimits = $scenario.StartsWith('startup-during-limits-')
        if ($startupDuringLimits) {
            # Receiving request 4 proves the startup wait has ended.
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
        }
        $owner = if ($scenario -eq 'wrong-limits-owner') { 'workspace-synthetic-b' } else { 'workspace-synthetic-a' }
        $proof = if ($scenario -eq 'no-owner-proof') { $null } else { $false }
        $shortDuration = if ($scenario -eq 'invalid-window') { 10080 } else { 300 }
        $bucket = @{
            limitId = 'codex'
            primary = @{ usedPercent = 27; windowDurationMins = $shortDuration; resetsAt = 1796304600 }
            secondary = @{ usedPercent = 55; windowDurationMins = 10080 }
        }
        if ($startupDuringLimits) { $bucket.primary.usedPercent = 90 }
        Reply 4 @{
            accountId = $owner
            ordinaryUsageAllowed = $proof
            rateLimits = @{limitId = 'different-bucket'}
            rateLimitsByLimitId = @{ codex = $bucket }
        }
        $post = Request 'account/read' 5
        if ($post.params.refreshToken -ne $false) { exit 37 }
        $workspace = if ($scenario -in 'changed-workspace', 'startup-during-limits-crossed-workspace') { 'workspace-synthetic-b' } else { 'workspace-synthetic-a' }
        if ($scenario -eq 'startup-during-limits-crossed-user') { $user = 'user-synthetic-b' }
        Account 5 $user $workspace
        if ($scenario -in 'auth-update', 'startup-then-auth-update') {
            [Console]::WriteLine('{"method":"account/updated","params":{"authMode":"chatgpt","planType":"pro"}}')
        }
        $retry = [Console]::ReadLine()
        if ($null -ne $retry) {
            if ($scenario -ne 'startup-during-limits-unchanged') { exit 38 }
            $retry = $retry | ConvertFrom-Json
            if ($retry.method -cne 'account/read' -or $retry.id -ne 7 -or $retry.params.refreshToken -ne $false) { exit 41 }
            Account 7 $user $workspace
            $limits = Request 'account/rateLimits/read' 8
            if (!$limits.params.excludeResetCreditDetails -or $limits.params.supportsLunaReserve -ne $false) { exit 42 }
            $bucket.primary.usedPercent = 27
            Reply 8 @{ accountId = $owner; ordinaryUsageAllowed = $proof; rateLimitsByLimitId = @{ codex = $bucket } }
            $post = Request 'account/read' 9
            if ($post.params.refreshToken -ne $false) { exit 43 }
            Account 9 $user $workspace
            if ($null -ne [Console]::ReadLine()) { exit 44 }
        }
        """;
}
