using System.Net;
using System.Net.Http.Json;
using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class RunSchedulerTests : CheckpointTestBase
{
    [Test]
    public void C2103_availability_is_bound_to_inputs_and_request_time()
    {
        var origin = new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset At(int seconds) => origin.AddSeconds(seconds);
        var inputs = new BuildInputDescriptor("antiphon", new string('a', 40), "source-fingerprint",
            "tests/Antiphon.Tests", "effective-properties", "evaluated-graph", "toolchain", "runner-1", "linux", "x64");
        var request = new BuildAvailabilityRequest("consumer", At(20), inputs);
        var producer = new ObservedBuild("producer", "build-1", inputs, At(1), At(10), "ok", "generation-1", true);
        var custody = new BuildCustodyEvidence("runner-1", "build-1", "generation-1", true,
            At(5), At(40), null, At(5), At(25), At(25));

        Check("verified-ready", request, producer, custody, new("eligible-ready", BuildId: "build-1"));
        Check("settlement-boundary", request with { RequestedAt = At(10) }, producer, custody,
            new("eligible-ready", BuildId: "build-1"));
        var unknownGraph = inputs with { GraphDigest = null };
        Check("unknown-graph", request with { Inputs = unknownGraph }, producer with { Inputs = unknownGraph }, custody,
            new("unknown", "key-incomplete"));
        var changedInputs = new (string Label, BuildInputDescriptor Inputs)[]
        {
            ("same-sha-changed-properties", inputs with { PropertiesDigest = "different-properties" }),
            ("different-sha", inputs with { SourceSha = new string('b', 40) }),
            ("different-fingerprint", inputs with { Fingerprint = "different-fingerprint" }),
            ("different-graph", inputs with { GraphDigest = "different-graph" }),
            ("different-toolchain", inputs with { ToolchainDigest = "different-toolchain" }),
            ("different-runner", inputs with { Runner = "runner-2" }),
            ("different-os", inputs with { OperatingSystem = "windows" }),
            ("different-architecture", inputs with { Architecture = "arm64" }),
        };
        foreach (var (label, changed) in changedInputs)
            Check(label, request with { Inputs = changed }, producer, custody, new("ineligible", "key-mismatch"));
        Check("future-settlement", request, producer with { SettledAt = At(30) }, custody,
            new("in-flight-candidate", BuildId: "build-1"));
        Check("future-failure", request, producer with { SettledAt = At(30), Outcome = "failed" }, custody,
            new("in-flight-candidate", BuildId: "build-1"));
        Check("active-no-lease", request,
            producer with { SettledAt = null, Outcome = null, LeaseVerified = false }, custody,
            new("unknown", "lease-unverified"));
        Check("before-start", request with { RequestedAt = At(0) }, producer, custody,
            new("ineligible", "producer-not-started"));
        Check("failed-producer", request, producer with { Outcome = "failed" }, custody,
            new("ineligible", "producer-failed"));
        Check("canceled-producer", request, producer with { Outcome = "canceled" }, custody,
            new("ineligible", "producer-failed"));
        Check("revoked-custody", request, producer, custody with { RevokedAt = At(20) },
            new("ineligible", "custody-revoked"));
        Check("unverified-custody", request, producer, custody with { Verified = false },
            new("unknown", "custody-unverified"));
        Check("expired-custody", request, producer, custody with { Until = At(20) },
            new("ineligible", "custody-expired"));
        Check("removed-at-request", request with { RequestedAt = At(25) }, producer, custody,
            new("ineligible", "output-absent"));
        Check("different-output-generation", request, producer, custody with { OutputGeneration = "generation-2" },
            new("unknown", "custody-binding-mismatch"));
        Check("gap-in-presence-proof", request with { RequestedAt = At(25) }, producer, custody with { RemovedAt = null },
            new("unknown", "output-presence-unknown"));
        Check("unaligned-clock", request with { ClockAligned = false }, producer, custody,
            new("unknown", "clock-unaligned"));
    }

    // A started row's first published state already carries its slot wait: the row is never published running
    // with no slot (the state RunRowAsync overwrote with "acquiring" in a second, back-to-back write).
    [Test]
    public async Task a_started_row_is_published_once_with_its_slot_acquiring()
    {
        var root = TempDir();
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-2", Command = "probe" });
        foreach (var row in manifest.Checkpoints) row.Expect = [];
        Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(root, "tests/Antiphon.Tests"))));
        var state = new RunState { RunId = "row-start", StartedAt = DateTimeOffset.UtcNow };
        var published = new List<string>();
        var driver = InstantDriver(driver =>
            driver.When(request => request.Arguments.Contains("probe"), (_, _) => Task.FromResult(new DriverResult(0, "", ""))));
        var result = await new RunScheduler(driver, new FakePlatform()).RunAsync(new SchedulerRequest
        {
            Manifest = manifest, Rows = manifest.Checkpoints, RunDirectory = root, WorkingDirectory = root,
            State = state, Slots = new FixedSlotClient("granted"), Width = 1,
            Commit = new string('a', 40), ExpectedSourceSha = new string('a', 40),
            TotalTimeout = TimeSpan.FromMinutes(5),
            Publish = () => published.Add(string.Join(",", state.Rows.Select(row => row.Id + "=" + row.State + "/" + (string.IsNullOrEmpty(row.Slot) ? "-" : row.Slot)))),
        }, CancellationToken.None);

        result.ExitCode.ShouldBe(ExitCodes.Green, string.Join(" | ", published));
        foreach (var id in new[] { "CP-1", "CP-2" })
        {
            var rowStates = published.Select(line => line.Split(',').Single(part => part.StartsWith(id + "=", StringComparison.Ordinal))).ToList();
            rowStates.ShouldNotContain(id + "=running/-", string.Join(" | ", published));
            var started = rowStates.FindIndex(part => part.StartsWith(id + "=running/", StringComparison.Ordinal));
            started.ShouldBeGreaterThan(0, string.Join(" | ", published));
            rowStates[started].ShouldBe(id + "=running/acquiring", string.Join(" | ", published));
            rowStates.Count(part => part == id + "=running/acquiring").ShouldBe(1, string.Join(" | ", published));
            rowStates[started + 1].ShouldNotBe(id + "=running/acquiring", string.Join(" | ", published));
        }
    }

    private static void Check(string label, BuildAvailabilityRequest request, ObservedBuild producer,
        BuildCustodyEvidence? custody, BuildAvailabilityResult expected)
        => BuildAvailability.Classify(request, producer, custody).ShouldBe(expected, label);

    [Test]
    public async Task rows_wait_for_the_build_source_receipt_before_readiness()
    {
        var root = TempDir();
        var receiptEntered = new TaskCompletionSource<CheckpointBuildBinding>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReceipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentinelEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var manifest = TwoBuildRows();
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-3", Command = "sentinel" });
        foreach (var row in manifest.Checkpoints) row.Expect = [];
        foreach (var build in manifest.Builds)
            Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(root, build.Project))));
        var state = new RunState { RunId = "receipt-order" };
        var driver = InstantDriver(driver =>
        {
            driver.When(request => CheckpointFixtures.IsRun(request) && HasProject(request, ProjectA), async (request, token) =>
            {
                await releaseFirstRow.Task.WaitAsync(token);
                CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
                return new DriverResult(0, "", "");
            });
            driver.When(request => request.Arguments.Contains("sentinel"), (_, _) =>
            {
                sentinelEntered.TrySetResult();
                return Task.FromResult(new DriverResult(0, "", ""));
            });
        });
        var task = new RunScheduler(driver, new FakePlatform()).RunAsync(new SchedulerRequest
        {
            Manifest = manifest, Rows = manifest.Checkpoints, RunDirectory = root, WorkingDirectory = root,
            State = state, Slots = new FixedSlotClient("granted"), Width = 2,
            Commit = new string('a', 40), ExpectedSourceSha = new string('a', 40),
            BeforeBuildReceiptWrite = async (binding, token) =>
            {
                if (!binding.Project.Replace('\\', '/').EndsWith(ProjectB, StringComparison.Ordinal)) return;
                receiptEntered.TrySetResult(binding);
                await releaseReceipt.Task.WaitAsync(token);
            },
        }, watchdog.Token);
        CheckpointBuildBinding? heldBinding = null;
        string? heldState = null;
        string? heldReceipt = null;
        try
        {
            heldBinding = await receiptEntered.Task.WaitAsync(watchdog.Token);
            // The sentinel proves the scheduler has visited CP-2 while its receipt writer is held.
            await sentinelEntered.Task.WaitAsync(watchdog.Token);
            heldState = state.Builds.Single(build => build.Id == "bin-b").State;
            heldReceipt = heldBinding.Check();
        }
        finally
        {
            releaseReceipt.TrySetResult();
            releaseFirstRow.TrySetResult();
            await task;
        }
        var result = await task;
        result.Rows.Single(row => row.Id == "CP-2").State.ShouldBe("green",
            string.Join(Environment.NewLine, result.Rows.Select(row => row.Line + Environment.NewLine + row.Output)));
        heldState.ShouldBe("building");
        heldReceipt.ShouldBe("unknown");
        heldBinding.ShouldNotBeNull().Check().ShouldBe("verified");
        result.Rows.ShouldAllBe(row => row.State == "green");
        driver.InFlight.ShouldBe(0);
    }

    [Test]
    public async Task builds_never_overlap_even_with_free_slots_and_width_two()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = InstantDriver(driver =>
        {
            driver.When(request => CheckpointFixtures.IsBuild(request) && HasProject(request, ProjectA),
                async (_, token) => { await first.Task.WaitAsync(token); return new DriverResult(0, "", ""); });
            driver.When(CheckpointFixtures.IsBuild,
                async (_, token) => { await second.Task.WaitAsync(token); return new DriverResult(0, "", ""); });
        });
        var manifest = TwoBuildRows();
        var task = Schedule(driver, manifest, manifest.Checkpoints, 2);
        try
        {
            await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsBuild) >= 1);
            await Task.Delay(100);
            driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
            first.TrySetResult();
            await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsBuild) == 2);
        }
        finally { first.TrySetResult(); second.TrySetResult(); }
        var result = await task;
        driver.MaxInFlightFor(CheckpointFixtures.IsBuild).ShouldBe(1);
        result.State.MaxConcurrentBuilds.ShouldBe(1);
        result.Rows.Count(row => row.State == "green").ShouldBe(2,
            string.Join(Environment.NewLine, result.Rows.Select(row =>
                $"{row.Id}: {row.State}; terminal={row.TerminalReason}; slot={row.SlotReason}; "
                + $"trx={row.Trx?.Error}; {row.Line}; {row.Output}")));
    }

    [Test]
    public async Task rows_of_a_finished_build_run_while_the_next_build_is_in_flight()
    {
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new FakeDriver();
        driver.When(request => CheckpointFixtures.IsBuild(request) && HasProject(request, ProjectB),
            async (_, token) => { await second.Task.WaitAsync(token); return new DriverResult(0, "", ""); });
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var manifest = TwoBuildRows();
        var task = Schedule(driver, manifest, manifest.Checkpoints, 2);
        try { await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsRun) == 1); }
        finally { second.TrySetResult(); }
        var result = await task;
        driver.Starts.Single(start => CheckpointFixtures.IsRun(start.Request) && HasProject(start.Request, ProjectA))
            .InFlight.Any(CheckpointFixtures.IsBuild).ShouldBeTrue();
        result.Rows.Count(row => row.State == "green").ShouldBe(2);
    }

    [Test]
    public async Task serial_runs_one_activity_at_a_time_builds_included()
    {
        var driver = InstantDriver();
        var manifest = TwoBuildRows();
        var result = await Schedule(driver, manifest, manifest.Checkpoints, 2, serialAll: true);
        result.Rows.Count(row => row.State == "green").ShouldBe(2);
        driver.Starts.Select(start => CheckpointFixtures.IsBuild(start.Request) ? "build" : "run")
            .ShouldBe(["build", "run", "build", "run"]);
        driver.MaxInFlight.ShouldBe(1);
    }

    [Test]
    public async Task an_exclusive_row_keeps_the_build_lane_idle_until_it_finishes()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = InstantDriver(driver => driver.When(CheckpointFixtures.IsRun, async (request, token) =>
        {
            if (HasProject(request, ProjectA)) await release.Task.WaitAsync(token);
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return new DriverResult(0, "", "");
        }));
        var manifest = TwoBuildRows();
        manifest.Checkpoints[0].Serial = true;
        var task = Schedule(driver, manifest, manifest.Checkpoints, 2);
        try
        {
            await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsRun) == 1);
            await Task.Delay(100);
            driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
        }
        finally { release.TrySetResult(); }
        var result = await task;
        result.Rows.Count(row => row.State == "green").ShouldBe(2);
        driver.MaxInFlight.ShouldBe(1);
    }

    // CARD-0789: CP-13's test-client install and CP-14's client build ran together. The build
    // has to wait for a sibling package install, listed first or not. A client lint may overlap.
    [Test]
    [Arguments("test-client")]
    [Arguments("typecheck-client")]
    [Arguments("lint-client")]
    public async Task C0789_a_client_build_waits_until_the_package_install_finishes(string installer)
    {
        var releaseInstall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new FakeDriver();
        driver.When(request => CommandHas(request, installer), async (_, token) =>
        {
            await releaseInstall.Task.WaitAsync(token);
            return new DriverResult(0, "", "");
        });
        var manifest = new CheckpointManifest();
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-build", Command = "npm run build --prefix client" });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-install", Command = installer == "test-client"
            ? "pwsh -NoProfile -File scripts/test-client.ps1" : "scripts/antiphon " + installer });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-lint", Command = "npm run lint --prefix client" });
        var task = Schedule(driver, manifest, manifest.Checkpoints, 2);
        try
        {
            await CheckpointFixtures.WaitUntil(() => driver.Count(request => CommandHas(request, installer)) == 1
                && driver.Count(request => CommandHas(request, "npm run lint")) == 1);
        }
        finally { releaseInstall.TrySetResult(); }

        var result = await task;
        result.ExitCode.ShouldBe(ExitCodes.Green);
        result.Rows.Count(row => row.State == "green").ShouldBe(3);
        var buildStart = driver.Starts.Single(start => CommandHas(start.Request, "npm run build"));
        buildStart.InFlight.Any(request => CommandHas(request, installer)).ShouldBeFalse();
        var order = driver.Starts.Select(start =>
            CommandHas(start.Request, installer) ? "install"
            : CommandHas(start.Request, "npm run build") ? "build"
            : "lint").ToList();
        order.IndexOf("install").ShouldBeLessThan(order.IndexOf("build"));
    }

    [Test]
    public async Task C0789_combined_install_and_build_commands_each_run_alone_in_order()
    {
        var driver = new FakeDriver();
        var manifest = new CheckpointManifest();
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-other", Command = "echo other" });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-app", Command = "cd client && npm ci && npm run build" });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-story", Command = "cd client && npm ci && npm run build-storybook" });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-build", Command = "cd client && npm run build" });

        var result = await Schedule(driver, manifest, manifest.Checkpoints, 4);

        result.ExitCode.ShouldBe(ExitCodes.Green);
        result.Rows.Count.ShouldBe(4);
        driver.Starts.Count.ShouldBe(4);
        CommandHas(driver.Starts[1].Request, manifest.Checkpoints[1].Command!).ShouldBeTrue();
        CommandHas(driver.Starts[2].Request, manifest.Checkpoints[2].Command!).ShouldBeTrue();
        result.State.MaxConcurrentRows.ShouldBe(1);
    }

    [Test]
    public async Task C0789_a_failed_install_releases_the_build_and_fails_the_run()
    {
        var driver = new FakeDriver();
        driver.When(request => CommandHas(request, "npm ci"), (_, _) => Task.FromResult(new DriverResult(1, "", "offline")));
        var manifest = new CheckpointManifest();
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-build", Command = "cd client && npm run build" });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-install", Command = "cd client && npm ci" });

        var result = await Schedule(driver, manifest, manifest.Checkpoints, 2);

        result.ExitCode.ShouldNotBe(ExitCodes.Green);
        result.Rows.Single(row => row.Id == "CP-install").ExitCode.ShouldNotBe(ExitCodes.Green);
        result.Rows.Single(row => row.Id == "CP-build").State.ShouldBe("green");
        CommandHas(driver.Starts[0].Request, "npm ci").ShouldBeTrue();
    }

    [Test]
    public async Task C0789_an_unrunnable_row_fails_even_if_another_row_passes()
    {
        var manifest = new CheckpointManifest();
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-ok", Command = "echo ok" });
        manifest.Checkpoints.Add(new CheckpointSpec { Id = "CP-missing", Build = "unknown" });

        var result = await Schedule(new FakeDriver(), manifest, manifest.Checkpoints, 2);

        result.ExitCode.ShouldBe(ExitCodes.Invalid);
        result.Rows.Single(row => row.Id == "CP-ok").State.ShouldBe("green");
        result.Rows.Single(row => row.Id == "CP-missing").ExitCode.ShouldBe(ExitCodes.Invalid);
        result.State.Rows.Single(row => row.Id == "CP-missing").State.ShouldBe("unfinished");
    }

    private static bool CommandHas(DriverRequest request, string text) =>
        request.Arguments.Any(arg => arg.Contains(text, StringComparison.Ordinal));

    [Test]
    public async Task an_exclusive_row_waits_for_the_in_flight_build_of_another_row()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = new FakeDriver();
        driver.When(request => CheckpointFixtures.IsBuild(request) && HasProject(request, ProjectB),
            async (_, token) => { await release.Task.WaitAsync(token); return new DriverResult(0, "", ""); });
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var manifest = TwoBuildRows();
        manifest.Checkpoints.Insert(1, CheckpointFixtures.Row("CP-3", "bin-a", serial: true));
        var task = Schedule(driver, manifest, manifest.Checkpoints, 2);
        try
        {
            await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsBuild) == 2
                && driver.Count(CheckpointFixtures.IsRun) == 1);
            await Task.Delay(100);
            driver.Count(CheckpointFixtures.IsRun).ShouldBe(1);
        }
        finally { release.TrySetResult(); }
        await task;
        driver.Starts.Single(start => CheckpointFixtures.IsRun(start.Request) && start.Request.Arguments.Any(arg => arg.Contains("CP-3Tests")))
            .InFlight.Any(CheckpointFixtures.IsBuild).ShouldBeFalse();
    }

    [Test]
    public async Task builds_start_in_the_order_rows_first_need_them()
    {
        var driver = InstantDriver();
        var manifest = TwoBuildRows();
        manifest.Builds.Reverse();
        await Schedule(driver, manifest, manifest.Checkpoints, 2);
        driver.Starts.Where(start => CheckpointFixtures.IsBuild(start.Request))
            .Select(start => start.Request.Arguments[1])
            .ShouldBe([ProjectA, ProjectB]);
    }

    [Test]
    public async Task unreferenced_builds_end_unused_and_state_records_one_concurrent_build()
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = InstantDriver(driver =>
        {
            driver.When(request => CheckpointFixtures.IsBuild(request) && HasProject(request, ProjectA),
                async (_, token) => { await first.Task.WaitAsync(token); return new DriverResult(0, "", ""); });
            driver.When(CheckpointFixtures.IsBuild,
                async (_, token) => { await second.Task.WaitAsync(token); return new DriverResult(0, "", ""); });
        });
        var manifest = TwoBuildRows();
        manifest.Builds.Add(new BuildSpec { Id = "bin-unused", Project = "tests/Antiphon.Tests", OutputPath = "bin-unused/" });
        var task = Schedule(driver, manifest, manifest.Checkpoints, 2);
        try
        {
            await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsBuild) >= 1);
            await Task.Delay(100);
            first.TrySetResult();
            await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsBuild) >= 2);
        }
        finally { first.TrySetResult(); second.TrySetResult(); }
        var result = await task;
        result.State.Builds.Single(build => build.Id == "bin-unused").State.ShouldBe("unused");
        result.State.Builds.Count(build => build.State == "ok").ShouldBe(2);
        result.State.MaxConcurrentBuilds.ShouldBe(1);
    }

    [Test]
    public async Task builds_each_output_once()
    {
        var driver = InstantDriver();
        var manifest = OneBuildTwoRows();
        await Schedule(driver, manifest, manifest.Checkpoints, width: 2);
        driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(2);
        // Build and test host use the project's standard output: no output or artifacts property on either.
        var buildArgs = driver.Starts.Single(start => CheckpointFixtures.IsBuild(start.Request)).Request.Arguments;
        var runArgs = driver.Starts.First(start => CheckpointFixtures.IsRun(start.Request)).Request.Arguments;
        foreach (var args in new[] { buildArgs, runArgs })
            args.ShouldNotContain(arg => arg.StartsWith("--property:OutputPath=", StringComparison.Ordinal)
                || arg.StartsWith("--property:ArtifactsPath=", StringComparison.Ordinal)
                || arg.StartsWith("--property:UseArtifactsOutput=", StringComparison.Ordinal));
        HasProject(driver.Starts.First(start => CheckpointFixtures.IsRun(start.Request)).Request, ProjectA).ShouldBeTrue();
    }

    [Test]
    public async Task rows_wait_for_their_build()
    {
        DateTimeOffset? buildEnded = null;
        DateTimeOffset? runStarted = null;
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) =>
        {
            buildEnded = DateTimeOffset.UtcNow;
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            runStarted ??= DateTimeOffset.UtcNow;
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        await Schedule(driver, OneBuildTwoRows(), OneBuildTwoRows().Checkpoints, width: 1);
        runStarted.ShouldNotBeNull();
        buildEnded.ShouldNotBeNull();
        runStarted.Value.ShouldBeGreaterThanOrEqualTo(buildEnded.Value);
    }

    [Test]
    public async Task width_two_runs_two_rows_at_once()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = BlockingDriver(release);
        var manifest = OneBuildTwoRows();
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-3", "bin-a"));
        var task = Schedule(driver, manifest, manifest.Checkpoints, width: 2);
        await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsRun) >= 2);
        driver.MaxInFlight.ShouldBeGreaterThanOrEqualTo(2);
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(2);
        release.TrySetResult();
        var result = await task;
        result.Rows.Count(row => row.ExitCode == 0).ShouldBe(3);
        driver.MaxInFlight.ShouldBeLessThanOrEqualTo(3);
    }

    [Test]
    public async Task pty_project_rows_run_alone()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = BlockingDriver(release);
        var manifest = OneBuildTwoRows();
        manifest.Builds[0].Project = "tests/Antiphon.PtyHost.Tests";
        var task = Schedule(driver, manifest, manifest.Checkpoints, width: 2);
        await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsRun) >= 1);
        await Task.Delay(150);
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(1);
        release.TrySetResult();
        await task;
        driver.MaxInFlight.ShouldBe(1);
    }

    [Test]
    public async Task serial_rows_run_alone()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = BlockingDriver(release);
        var manifest = OneBuildTwoRows();
        manifest.Checkpoints[0].Serial = true;
        var task = Schedule(driver, manifest, manifest.Checkpoints, width: 2);
        await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsRun) >= 1);
        await Task.Delay(150);
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(1);
        release.TrySetResult();
        await task;
        driver.MaxInFlight.ShouldBe(1);
    }

    [Test]
    public async Task failed_build_fails_only_its_rows()
    {
        var driver = new FakeDriver();
        driver.When(request => CheckpointFixtures.IsBuild(request) && request.Arguments.Contains("tests/Broken.Tests"),
            (_, _) => Task.FromResult(new DriverResult(3, "", "fail")));
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Broken.Tests", OutputPath = "bin-a/" });
        manifest.Builds.Add(new BuildSpec { Id = "bin-b", Project = "tests/Antiphon.Tests", OutputPath = "bin-b/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-2", "bin-b"));
        var result = await Schedule(driver, manifest, manifest.Checkpoints, width: 2);
        result.Rows.Single(row => row.Id == "CP-1").State.ShouldBe("build-failed");
        result.Rows.Single(row => row.Id == "CP-1").ExitCode.ShouldBe(2);
        result.Rows.Single(row => row.Id == "CP-2").ExitCode.ShouldBe(0);
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(1);
    }

    [Test]
    public async Task concurrent_rows_hold_distinct_leases_and_their_lines_say_granted()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = BlockingDriver(release);
        var handler = new PidIdempotentSlotHandler();
        var manifest = OneBuildTwoRows();
        var root = TempDir();
        foreach (var row in manifest.Checkpoints)
            row.Expect = [];
        // The 2 s admission deadline runs on the controlled clock the retry delay advances, not on
        // a loaded host's real time (CARD-2072).
        var time = new ControlledTimeProvider(DateTimeOffset.UtcNow);
        var client = new BuildSlotClient(
            handler,
            "http://slots.test/build-slots",
            TimeSpan.FromMilliseconds(1),
            TimeSpan.FromSeconds(2),
            delay: (span, _) => { time.Advance(span); return Task.CompletedTask; },
            holders: new SlotPids(11, 22, 33),
            timeProvider: time);
        foreach (var build in manifest.Builds) Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(root, build.Project))));
        var task = new RunScheduler(driver, new FakePlatform()).RunAsync(new SchedulerRequest
        {
            Manifest = manifest,
            Rows = manifest.Checkpoints,
            RunDirectory = root,
            WorkingDirectory = root,
            State = new RunState { RunId = "test", StartedAt = DateTimeOffset.UtcNow },
            Slots = client,
            Commit = new string('a', 40),
            Width = 2,
            TotalTimeout = TimeSpan.FromMinutes(5),
        }, CancellationToken.None);
        await CheckpointFixtures.WaitUntil(() => driver.Count(CheckpointFixtures.IsRun) >= 2 && handler.LiveCount >= 2);
        handler.LiveCount.ShouldBe(2);
        release.TrySetResult();
        var result = await task;
        result.Rows.Count.ShouldBe(2);
        foreach (var row in result.Rows)
        {
            row.Line.ShouldContain("slot=granted");
            row.Line.ShouldNotContain("slot=unleased");
        }

        handler.LiveCount.ShouldBe(0);
    }

    // Operator, 2026-12-23: a finished build's slot goes to the first row that runs on it, once; every other row queues.
    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task the_first_row_runs_on_its_builds_slot_and_the_second_row_queues(int width)
    {
        var slots = new OneSlotBroker();
        var ran = new List<string>();
        var driver = InstantDriver(driver => driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            lock (ran) ran.Add(slots.Holder ?? "none");
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        }));

        var result = await ScheduleOn(slots, driver, OneBuildTwoRows(), width);

        result.ExitCode.ShouldBe(ExitCodes.Green, slots.Trace);
        slots.Events.ShouldBe(["grant L1 build:bin-a", "confirm L1", "release L1", "grant L2 CP-2@bin-a", "release L2"]);
        ran.ShouldBe(["L1", "L2"], "each row ran while exactly its own lease was held");
        slots.Log.Count(line => line.StartsWith("BUILD SLOT carried lease=L1 label=\"CP-1@bin-a\" from=\"build:bin-a\" waited=0s", StringComparison.Ordinal)).ShouldBe(1);
        slots.Log.ShouldContain("BUILD SLOT released lease=L1 label=\"CP-1@bin-a\"");
        var first = result.Rows.Single(row => row.Id == "CP-1");
        (first.Slot, first.SlotReason, first.WaitedSeconds).ShouldBe(("granted", null, 0));
        first.Line.ShouldContain("slot=granted waited=0s");
        result.Rows.Single(row => row.Id == "CP-2").Slot.ShouldBe("granted");
    }

    // No row of the finished build can start: its slot goes back before anything else runs or asks.
    [Test]
    [Arguments("width")]
    [Arguments("exclusive")]
    public async Task a_builds_slot_is_released_at_once_when_its_row_cannot_start(string reason)
    {
        var slots = new OneSlotBroker(capacity: 2);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var driver = InstantDriver(driver => driver.When(request => CheckpointFixtures.IsRun(request) && HasProject(request, ProjectA), async (request, token) =>
        {
            await releaseFirst.Task.WaitAsync(token);
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return new DriverResult(0, "", "");
        }));
        var manifest = TwoBuildRows();
        manifest.Checkpoints[1].Serial = reason == "exclusive";
        var task = ScheduleOn(slots, driver, manifest, reason == "width" ? 1 : 2);
        string[] whileBusy;
        try
        {
            await CheckpointFixtures.WaitUntil(() => slots.Events.Contains("release L2"));
            whileBusy = slots.Events;
        }
        finally { releaseFirst.TrySetResult(); }
        var result = await task;

        whileBusy.ShouldBe(["grant L1 build:bin-a", "confirm L1", "grant L2 build:bin-b", "release L2"], "the first row still holds L1");
        result.ExitCode.ShouldBe(ExitCodes.Green, slots.Trace);
        slots.Events.Skip(4).ShouldBe(["release L1", "grant L3 CP-2@bin-b", "release L3"]);
    }

    [Test]
    [Arguments("failed")]
    [Arguments("canceled")]
    [Arguments("source")]
    [Arguments("budget")]
    public async Task a_build_without_a_row_to_run_releases_its_slot(string outcome)
    {
        var slots = new OneSlotBroker();
        using var cancel = new CancellationTokenSource();
        var block = false;
        var clock = new ControlledTimeProvider(DateTimeOffset.UtcNow);
        var driver = InstantDriver(driver => driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(outcome == "failed" ? 1 : 0, "", ""))));

        var result = await ScheduleOn(slots, driver, OneBuildTwoRows(), 2, cancel.Token, clock, () => block ? "source_changed" : null,
            // The build has succeeded here, with its slot still held for the first row.
            () =>
            {
                if (outcome == "canceled") cancel.Cancel();
                if (outcome == "source") block = true;
                if (outcome == "budget") clock.Advance(TimeSpan.FromMinutes(6));
            });

        slots.Events.ShouldBe(["grant L1 build:bin-a", "release L1"], outcome);
        driver.Count(CheckpointFixtures.IsRun).ShouldBe(0, outcome);
        result.ExitCode.ShouldNotBe(ExitCodes.Green, outcome);
    }

    [Test]
    public async Task a_row_whose_builds_lease_the_broker_lost_takes_its_own()
    {
        var slots = new OneSlotBroker { LoseOnConfirm = true };
        var result = await ScheduleOn(slots, InstantDriver(), OneBuildTwoRows(), 1);

        result.ExitCode.ShouldBe(ExitCodes.Green, slots.Trace);
        slots.Events.ShouldBe(["grant L1 build:bin-a", "lost L1", "release-unknown L1", "grant L2 CP-1@bin-a", "release L2",
            "grant L3 CP-2@bin-a", "release L3"]);
        slots.Log.ShouldNotContain(line => line.StartsWith("BUILD SLOT carried", StringComparison.Ordinal));
        slots.Log.ShouldContain(line => line.Contains("operation=carry status=404", StringComparison.Ordinal));
    }

    [Test]
    public async Task a_state_write_that_fails_as_the_first_row_starts_still_releases_the_builds_slot()
    {
        var slots = new OneSlotBroker();
        SchedulerRequest? scheduled = null;
        await Should.ThrowAsync<StatePublicationException>(ScheduleOn(slots, InstantDriver(), OneBuildTwoRows(), 1,
            configure: request => scheduled = request, publish: () =>
            {
                if (scheduled!.State.Rows.Any(row => row.State == "running")) throw new StatePublicationException(new IOException("full"));
            }));
        slots.Events.ShouldBe(["grant L1 build:bin-a", "release L1"]);
    }

    private async Task<SchedulerResult> ScheduleOn(OneSlotBroker slots, FakeDriver driver, CheckpointManifest manifest, int width,
        CancellationToken cancellationToken = default, TimeProvider? clock = null, Func<string?>? block = null, Action? built = null,
        Action<SchedulerRequest>? configure = null, Action? publish = null)
    {
        var root = TempDir();
        foreach (var row in manifest.Checkpoints) row.Expect = [];
        foreach (var build in manifest.Builds)
            Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(root, build.Project))));
        var request = new SchedulerRequest
        {
            Manifest = manifest, Rows = manifest.Checkpoints, RunDirectory = root, WorkingDirectory = root,
            State = new RunState { RunId = "carry", StartedAt = DateTimeOffset.UtcNow }, Slots = slots.Client(),
            Commit = new string('a', 40), Width = width, TotalTimeout = TimeSpan.FromMinutes(5), AdmissionBlock = block, Publish = publish,
            BeforeBuildReceiptWrite = built is null ? null : (_, _) => { built(); return Task.CompletedTask; },
        };
        configure?.Invoke(request);
        return await new RunScheduler(driver, new FakePlatform(), clock ?? TimeProvider.System).RunAsync(request, cancellationToken)
            .WaitAsync(TimeSpan.FromSeconds(30));
    }

    // The broker's contract with a small budget: POST grants or answers busy, /renew answers 204 for a live lease and 404
    // for any other, DELETE releases.
    private sealed class OneSlotBroker(int capacity = 1) : HttpMessageHandler
    {
        private readonly object _gate = new();
        private readonly List<string> _live = [];
        private readonly List<string> _events = [];
        private int _next;

        public bool LoseOnConfirm { get; init; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Log { get; } = new();
        public string[] Events { get { lock (_gate) return _events.ToArray(); } }
        public string Trace => string.Join(" | ", Events);
        public string? Holder { get { lock (_gate) return _live.Count == 1 ? _live[0] : string.Join("+", _live); } }

        public BuildSlotClient Client() => new(this, "http://slots.test/build-slots", pid: 11, processStartUtc: "2026-12-23T00:00:00.0000000Z",
            delay: (_, token) => Task.Delay(1, token), log: Log.Enqueue);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
                return Answer(HttpStatusCode.OK, """{"enabled":true,"budget":1,"maxCpuCount":4}""");
            var parts = request.RequestUri!.AbsolutePath.Trim('/').Split('/');
            if (request.Method == HttpMethod.Delete)
                lock (_gate)
                {
                    var known = _live.Remove(parts[1]);
                    _events.Add((known ? "release " : "release-unknown ") + parts[1]);
                    return known ? new(HttpStatusCode.NoContent) : Answer(HttpStatusCode.NotFound, """{"type":"build_slot_unknown"}""");
                }
            if (parts[^1] == "renew")
                lock (_gate)
                {
                    if (LoseOnConfirm) _live.Remove(parts[1]);
                    var known = _live.Contains(parts[1]);
                    _events.Add((known ? "confirm " : "lost ") + parts[1]);
                    return known ? new(HttpStatusCode.NoContent) : Answer(HttpStatusCode.NotFound, """{"type":"build_slot_unknown"}""");
                }
            using var body = System.Text.Json.JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var label = body.RootElement.GetProperty("label").GetString();
            lock (_gate)
            {
                if (_live.Count >= capacity)
                    return Answer(HttpStatusCode.Conflict, """{"type":"build_slot_busy","queuePosition":1,"occupied":1,"budget":1,"retryAfterMs":5}""");
                var lease = "L" + ++_next;
                _live.Add(lease);
                _events.Add("grant " + lease + " " + label);
                return Answer(HttpStatusCode.OK, "{\"leaseId\":\"" + lease + "\",\"maxCpuCount\":4}");
            }
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }

    [Test]
    public void build_deadline_is_the_largest_dependent_row_timeout_and_the_row_override_replaces_it()
    {
        // red (CARD-1356): the build deadline is max(15, timeouts.rowMinutes) whatever its rows need, and
        // --row-timeout never reaches it.
        var manifest = TwoBuildRows();
        manifest.Checkpoints[0].TimeoutMinutes = 40;            // CP-1 on bin-a: explicit 40
        manifest.Checkpoints[1].Build = "bin-a";                // CP-2 on bin-a: estimate 10, derived 30
        manifest.Checkpoints[1].TimeoutMinutes = null;
        manifest.Checkpoints[1].EstimatedMinutes = 10;
        var third = CheckpointFixtures.Row("CP-3", "bin-b");    // CP-3 on bin-b: estimate 1, derived floor 15
        third.TimeoutMinutes = null;
        third.EstimatedMinutes = 1;
        manifest.Checkpoints.Add(third);

        RunScheduler.BuildDeadlineMinutes(manifest, manifest.Checkpoints, "bin-a", null).ShouldBe(40);
        RunScheduler.BuildDeadlineMinutes(manifest, manifest.Checkpoints, "bin-b", null).ShouldBe(15);
        RunScheduler.BuildDeadlineMinutes(manifest, manifest.Checkpoints, "bin-a", TimeSpan.FromMinutes(7)).ShouldBe(7);
        RunScheduler.BuildDeadlineMinutes(manifest, manifest.Checkpoints, "bin-b", TimeSpan.FromMinutes(7)).ShouldBe(7);
        manifest.Timeouts.RowMinutes = 20;
        RunScheduler.BuildDeadlineMinutes(manifest, manifest.Checkpoints, "bin-b", null).ShouldBe(20);
        RunScheduler.BuildDeadlineMinutes(manifest, manifest.Checkpoints, "bin-a", null).ShouldBe(40);
    }

    [Test]
    public async Task scheduler_passes_the_derived_build_deadline_and_records_it()
    {
        // red (CARD-1356): BuildProgress.DeadlineMinutes stays 0 and report.json records 0; the build ran under
        // the 15-minute floor whatever CP-1 needs.
        var driver = InstantDriver();
        var manifest = TwoBuildRows();
        manifest.Checkpoints[0].TimeoutMinutes = 40;
        var result = await Schedule(driver, manifest, manifest.Checkpoints, 2);
        result.Rows.Count(row => row.State == "green").ShouldBe(2);
        result.State.Builds.Single(build => build.Id == "bin-a").DeadlineMinutes.ShouldBe(40);
        result.State.Builds.Single(build => build.Id == "bin-b").DeadlineMinutes.ShouldBe(15);

        var run = TempDir();
        File.WriteAllText(Path.Combine(run, "manifest.resolved.yaml"), ManifestLoader.ToYaml(manifest)); // the report hashes the resolved manifest
        var report = CheckpointApp.BuildReport(run, run, new RunRequest { Commit = new string('a', 40), Branch = "fixture" }, manifest, result.State, result);
        report.Builds.Single(build => build.Id == "bin-a").DeadlineMinutes.ShouldBe(40);
        report.Builds.Single(build => build.Id == "bin-b").DeadlineMinutes.ShouldBe(15);
    }

    [Test]
    public async Task build_timer_uses_selected_row_deadlines_and_override()
    {
        // First arm is the behavioral witness for the former fixed 15-minute build deadline.
        await BuildArm(null, 15, null, 30, 16, 20);
        await BuildArm(15, 15, null, 40, 35, 35, shared: true);
        await BuildArm(null, 15, 40, 40, 35, 35);
        await BuildArm(40, 20, 7, 7, 6, 7, expires: true);

        // Caller cancellation must propagate even when the deadline is disabled.
        foreach (var minutes in new[] { 40, 0, -1 })
        {
            var root = TempDir();
            var clock = new ControlledTimeProvider();
            using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var driver = new FakeDriver();
            driver.When(_ => true, async (_, token) =>
            {
                entered.TrySetResult(token);
                await release.Task.WaitAsync(token);
                return new DriverResult(0, "", "");
            });
            var task = RowTimeout.RunWithDeadlineAsync(driver,
                new DriverRequest("dotnet", ["build"], root, Path.Combine(root, "build.log")),
                TimeSpan.FromMinutes(minutes), clock, caller.Token);
            try
            {
                var token = await entered.Task.WaitAsync(caller.Token);
                clock.Advance(TimeSpan.FromMinutes(1));
                token.IsCancellationRequested.ShouldBeFalse();
                if (minutes <= 0)
                    clock.Events.ShouldBeEmpty();
                caller.Cancel();
                await Should.ThrowAsync<OperationCanceledException>(async () => await task);
            }
            finally
            {
                release.TrySetResult();
                caller.Cancel();
                try { await task; }
                catch (OperationCanceledException) when (caller.IsCancellationRequested) { }
            }
            driver.InFlight.ShouldBe(0);
            driver.KillCount.ShouldBe(0);
        }

        async Task BuildArm(int? rowMinutes, int manifestMinutes, int? overrideMinutes,
            int expectedMinutes, int aliveAt, int finishAt, bool shared = false, bool expires = false)
        {
            var root = TempDir();
            var clock = new ControlledTimeProvider();
            using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var driver = InstantDriver(driver => driver.When(CheckpointFixtures.IsBuild, async (_, token) =>
            {
                entered.TrySetResult(token);
                await release.Task.WaitAsync(token);
                return new DriverResult(0, "", "");
            }));
            var manifest = OneBuildTwoRows();
            manifest.Timeouts.RowMinutes = manifestMinutes;
            manifest.Checkpoints[0].TimeoutMinutes = rowMinutes;
            manifest.Checkpoints[0].EstimatedMinutes = 10;
            manifest.Checkpoints[1].TimeoutMinutes = 40;
            var unselected = CheckpointFixtures.Row("CP-3", "bin-a");
            unselected.TimeoutMinutes = 90;
            manifest.Checkpoints.Add(unselected);
            var selected = manifest.Checkpoints.Take(shared ? 2 : 1).ToList();
            foreach (var row in selected)
                row.Expect = [];
            foreach (var build in manifest.Builds)
                Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(root, build.Project))));
            var task = new RunScheduler(driver, new FakePlatform(), clock).RunAsync(new SchedulerRequest
            {
                Manifest = manifest,
                Rows = selected,
                RunDirectory = root,
                WorkingDirectory = root,
                State = new RunState { RunId = "deadline", StartedAt = DateTimeOffset.UtcNow },
                Slots = new FixedSlotClient("granted"),
                Commit = new string('a', 40),
                ExpectedSourceSha = new string('a', 40),
                RowTimeoutOverride = overrideMinutes is int minutes ? TimeSpan.FromMinutes(minutes) : null,
                Width = 1,
            }, watchdog.Token);
            SchedulerResult result;
            try
            {
                var token = await entered.Task.WaitAsync(watchdog.Token);
                var timer = await clock.WaitForTimerAsync(e => e.Action == "create" && e.DueTime == TimeSpan.FromMinutes(expectedMinutes), ct: watchdog.Token);
                clock.Advance(TimeSpan.FromMinutes(aliveAt));
                token.IsCancellationRequested.ShouldBeFalse("the held build is still within its selected row deadline");
                timer.DueTime.ShouldBe(TimeSpan.FromMinutes(expectedMinutes));
                clock.Advance(TimeSpan.FromMinutes(finishAt - aliveAt));
                token.IsCancellationRequested.ShouldBe(expires);
                if (!expires)
                    release.TrySetResult();
                result = await task;
            }
            finally
            {
                release.TrySetResult();
                await task;
            }
            driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1);
            driver.InFlight.ShouldBe(0);
            driver.KillCount.ShouldBe(0);
            result.State.Builds.Single().DeadlineMinutes.ShouldBe(expectedMinutes);
            result.State.Builds.Single().State.ShouldBe(expires ? "failed" : "ok");
            result.ExitCode.ShouldBe(expires ? ExitCodes.Timeout : ExitCodes.Green);
            driver.Count(CheckpointFixtures.IsRun).ShouldBe(expires ? 0 : selected.Count);
            result.Rows.Count.ShouldBe(selected.Count);
            if (!expires)
                result.Rows.ShouldAllBe(row => row.State == "green");
            clock.TimerStates.Values.ShouldAllBe(state => state == "dispose");
        }
    }

    private static CheckpointManifest OneBuildTwoRows()
    {
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = "tests/Antiphon.Tests", OutputPath = "bin-a/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-2", "bin-a"));
        return manifest;
    }

    private static CheckpointManifest TwoBuildRows()
    {
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = ProjectA, OutputPath = "bin-a/" });
        manifest.Builds.Add(new BuildSpec { Id = "bin-b", Project = ProjectB, OutputPath = "bin-b/" });
        manifest.Checkpoints.Add(CheckpointFixtures.Row("CP-1", "bin-a"));
        var second = CheckpointFixtures.Row("CP-2", "bin-b");
        second.After = ["S2"];
        manifest.Checkpoints.Add(second);
        return manifest;
    }

    private static FakeDriver InstantDriver(Action<FakeDriver>? beforeDefaults = null)
    {
        var driver = new FakeDriver();
        beforeDefaults?.Invoke(driver);
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        return driver;
    }

    private static FakeDriver BlockingDriver(TaskCompletionSource release)
    {
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, async (request, token) =>
        {
            await release.Task.WaitAsync(token);
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return new DriverResult(0, "", "");
        });
        return driver;
    }

    private sealed class SlotPids(params int[] pids) : ILeaseHolderSource
    {
        private readonly Queue<int> _pids = new(pids);

        public ILeaseHolder Open() => new Holder(_pids.Dequeue());

        private sealed class Holder(int pid) : ILeaseHolder
        {
            public int Pid { get; } = pid;

            public string? ProcessStartUtc => "2026-09-30T00:00:00.0000000Z";

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    [Test]
    public async Task C2378_SameAfterGroup_second_row_reuses_the_first_bin()
    {
        var same = await ScheduleRows(Pair("tests/Antiphon.Tests", "tests/Antiphon.Tests", ["S1"], ["S1"]));
        same.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1, "one producing build for the group");
        HasProject(same.Driver.Calls.Single(CheckpointFixtures.IsBuild), ProjectA).ShouldBeTrue();
        var sameRuns = same.Driver.Calls.Where(CheckpointFixtures.IsRun).ToArray();
        sameRuns.Length.ShouldBe(2);
        sameRuns.ShouldAllBe(run => HasProject(run, ProjectA), "both rows run the one build's standard output");
        var sameAlias = same.Result.Rows.Single(row => row.Id == "CP-2");
        sameAlias.BuildState.ShouldBe("reused");
        sameAlias.Line.ShouldContain("build=reused");
        sameAlias.Line.ShouldContain("buildSource=verified");

        // Every build writes the project's standard bin/ and obj/ (operator, 2026-12-21), so a different After group
        // reuses the run's build of the same project too.
        var otherAfter = await ScheduleRows(Pair("tests/Antiphon.Tests", "tests/Antiphon.Tests", ["S1"], ["S2"]));
        otherAfter.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(1, "a different After reuses the project's build");
        otherAfter.Result.Rows.Single(row => row.Id == "CP-2").BuildState.ShouldBe("reused");

        var otherRepeat = await ScheduleRows(Pair("tests/Antiphon.Tests", "tests/Antiphon.Tests", ["S1"], ["S1"], repeatB: 2), WriteTUnitProject);
        otherRepeat.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(2, "a different Repeat is a second build");
        otherRepeat.Driver.Calls.Where(CheckpointFixtures.IsBuild).SelectMany(call => call.Arguments)
            .ShouldContain("--property:AntiphonCheckpointRepeat=2");

        var otherProject = await ScheduleRows(Pair("tests/Antiphon.Tests", "tests/Other.Tests", ["S1"], ["S1"]));
        otherProject.Driver.Count(CheckpointFixtures.IsBuild).ShouldBe(2, "a different project keeps its own build");
        otherProject.Driver.Calls.Count(call => CheckpointFixtures.IsBuild(call) && HasProject(call, "tests/Other.Tests")).ShouldBe(1);
        otherProject.Result.Rows.Single(row => row.Id == "CP-2").BuildState.ShouldBe("ok");

        var failedDriver = InstantDriver(driver => driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(1, "", ""))));
        var failedManifest = Pair("tests/Antiphon.Tests", "tests/Antiphon.Tests", ["S1"], ["S1"]);
        var failed = await Schedule(failedDriver, failedManifest, failedManifest.Checkpoints, width: 2);
        failedDriver.Count(CheckpointFixtures.IsBuild).ShouldBe(1, "the alias is not launched after the producer fails");
        failedDriver.Count(CheckpointFixtures.IsRun).ShouldBe(0);
        var failedAlias = failed.Rows.Single(row => row.Id == "CP-2");
        failedAlias.BuildState.ShouldNotBe("reused");
        failedAlias.Line.ShouldNotContain("build=reused");
    }

    // A repeat build needs one real TUnit project file.
    private static void WriteTUnitProject(string root)
    {
        var project = Path.Combine(root, "tests", "Antiphon.Tests");
        Directory.CreateDirectory(project);
        File.WriteAllText(Path.Combine(project, "Antiphon.Tests.csproj"), """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="TUnit" Version="0.0.0" />
              </ItemGroup>
            </Project>
            """);
    }

    // Both builds write the project's one output: the repeat build starts only after the plain build's row has ended.
    [Test]
    public async Task A_second_build_of_a_project_waits_for_the_first_builds_rows()
    {
        var order = new List<string>();
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (request, _) =>
        {
            lock (order) order.Add(request.Arguments.Contains("--property:AntiphonCheckpointRepeat=2") ? "build-repeat" : "build");
            return Task.FromResult(new DriverResult(0, "", ""));
        });
        driver.When(CheckpointFixtures.IsRun, async (request, token) =>
        {
            lock (order) order.Add("run");
            await Task.Delay(50, token);
            lock (order) order.Add("ended");
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Passed"));
            return new DriverResult(0, "", "");
        });
        var manifest = Pair("tests/Antiphon.Tests", "tests/Antiphon.Tests", ["S1"], ["S1"], repeatB: 2);
        await Schedule(driver, manifest, manifest.Checkpoints, width: 2, prepare: WriteTUnitProject);
        order.Take(4).ShouldBe(["build", "run", "ended", "build-repeat"]);
    }

    private static CheckpointManifest Pair(string projectA, string projectB, string[] afterA, string[] afterB, int repeatB = 1)
    {
        var manifest = new CheckpointManifest();
        manifest.Builds.Add(new BuildSpec { Id = "bin-a", Project = projectA, OutputPath = "bin-a/" });
        manifest.Builds.Add(new BuildSpec { Id = "bin-b", Project = projectB, OutputPath = "bin-b/" });
        var first = CheckpointFixtures.Row("CP-1", "bin-a");
        first.After = [.. afterA];
        var second = CheckpointFixtures.Row("CP-2", "bin-b");
        second.After = [.. afterB];
        second.Repeat = repeatB;
        manifest.Checkpoints.Add(first);
        manifest.Checkpoints.Add(second);
        return manifest;
    }

    private async Task<(SchedulerResult Result, FakeDriver Driver)> ScheduleRows(CheckpointManifest manifest, Action<string>? prepare = null)
    {
        var driver = InstantDriver();
        var result = await Schedule(driver, manifest, manifest.Checkpoints, width: 2, prepare: prepare);
        return (result, driver);
    }

    private Task<SchedulerResult> Schedule(FakeDriver driver, CheckpointManifest manifest, IReadOnlyList<CheckpointSpec> rows, int width, bool serialAll = false, Action<string>? prepare = null)
    {
        var root = TempDir();
        foreach (var row in rows)
            row.Expect = [];
        foreach (var build in manifest.Builds) Directory.CreateDirectory(ProjectWriteRoots.DirectoryOf(Path.GetFullPath(Path.Combine(root, build.Project))));
        prepare?.Invoke(root);
        var scheduler = new RunScheduler(driver, new FakePlatform());
        return scheduler.RunAsync(new SchedulerRequest
        {
            Manifest = manifest,
            Rows = rows,
            RunDirectory = root,
            WorkingDirectory = root,
            State = new RunState { RunId = "test", StartedAt = DateTimeOffset.UtcNow },
            Slots = new FixedSlotClient("unavailable"),
            Commit = new string('a', 40),
            ExpectedSourceSha = new string('a', 40),
            Width = width,
            SerialAll = serialAll,
            TotalTimeout = TimeSpan.FromMinutes(5),
        }, CancellationToken.None);
    }

    // Two builds in one run stay two builds only for two projects (or repeats): every build writes its project's
    // standard bin/ and obj/, so one build per project and repeat serves every row (operator, 2026-12-21).
    private const string ProjectA = "tests/Antiphon.Tests";
    private const string ProjectB = "tests/Other.Tests";

    // The project a build (`build <project>`) or a row's test host (`run --project <project>`) uses.
    private static bool HasProject(DriverRequest request, string project)
    {
        var index = CheckpointFixtures.IsBuild(request) ? 1 : request.Arguments.ToList().IndexOf("--project") + 1;
        return index > 0 && index < request.Arguments.Count
            && string.Equals(request.Arguments[index].Replace('\\', '/'), project, StringComparison.Ordinal);
    }

    private const string ObservationBuild = "bin-c2103-observe";
    private const string ObservationFilter = "/*/*/ExampleSurfaceTests/case";
    private static readonly DateTimeOffset ObservationEpoch = new(2026, 11, 27, 0, 0, 0, TimeSpan.Zero);
    // Hang guard only: every timed behaviour of an observation arm runs on its manual clock. A grouped arm is
    // in-process (no child processes) but file-I/O bound: about 1 s on a quiet host, 14 s or more in the full
    // project's parallel phase.
    // The old 10 s bound cancelled the arm itself there (exit 130, observation-missing), so keep it far above that.
    private static readonly TimeSpan ArmHangBound = TimeSpan.FromSeconds(60);
    private static readonly Guid ObservationTask = Guid.Parse("9750517d-c558-46fd-913f-d0a530661490");
    private static readonly Guid ObservationSession = Guid.Parse("be8e637d-973b-4345-a6e1-30499ea89e84");
    private static readonly Guid ObservationLease = Guid.Parse("680dd065-b0f2-4c44-925f-6dda1e331d5e");
    private static readonly SourceObservation ObservationSource = new(new string('a', 40), 0,
        new string('b', 64), ObservationEpoch, "known");

    [Test]
    public async Task C2103_observation_preserves_command_and_receipt_bytes()
    {
        foreach (var grouped in new[] { true, false })
        foreach (var fails in new[] { false, true })
        {
            var root = TempDir();
            var repo = Path.Combine(root, "repo");
            var project = Path.Combine(repo, "sample");
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "sample.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
            var results = Path.Combine(repo, ".antiphon", "checkpoints");
            var baseline = await RunObservationArmAsync(repo, results, grouped, fails, null);
            var positive = await RunObservationArmAsync(repo, results, grouped, fails, TimingFault.None);
            var sinkFailure = await RunObservationArmAsync(repo, results, grouped, fails, TimingFault.BeforeSpool);
            var label = (grouped ? "grouped" : "standalone") + "-" + (fails ? "red" : "green");
            baseline.Exit.ShouldBe(fails ? 1 : 0, label + "-baseline-exit");
            positive.Exit.ShouldBe(baseline.Exit, label + "-exit");
            sinkFailure.Exit.ShouldBe(baseline.Exit, label + "-exit-with-sink-failure");
            baseline.Commands.Count.ShouldBe(2, label + "-build-and-test-invocation-count");
            baseline.Commands[0].Arguments.ShouldContain("-maxcpucount:6");
            baseline.Commands[1].Arguments.ShouldContain(ObservationFilter);
            baseline.Trx.Failed.ShouldBe(fails ? 1 : 0);
            baseline.Trx.Passed.ShouldBe(fails ? 0 : 1);
            baseline.Trx.Executed.ShouldBe(1);
            foreach (var other in new[] { positive, sinkFailure })
            {
                other.Commands.Count.ShouldBe(baseline.Commands.Count);
                other.Commands[0].Arguments.ShouldContain("-maxcpucount:6", label + "-argv");
                foreach (var (original, observed) in baseline.Commands.Zip(other.Commands))
                {
                    observed.FileName.ShouldBe(original.FileName);
                    observed.Arguments.ShouldBe(original.Arguments, label + "-argv");
                    observed.WorkingDirectory.ShouldBe(original.WorkingDirectory);
                    (observed.Environment ?? new Dictionary<string, string>()).ToArray()
                        .ShouldBe((original.Environment ?? new Dictionary<string, string>()).ToArray());
                    observed.ClearedEnvironmentPrefixes.ShouldBe(original.ClearedEnvironmentPrefixes);
                }
                other.Slots.ShouldBe(baseline.Slots);
                other.Json.ShouldBe(baseline.Json, label + "-json-bytes");
                other.Markdown.ShouldBe(baseline.Markdown, label + "-markdown-bytes");
                other.Line.ShouldBe(baseline.Line, label + "-checkpoint-line");
            }
            positive.Read.Events.Single().BuildPhase!.BuildId.ShouldBe(ObservationBuild);
            positive.Read.Events.Single().BuildPhase!.Invocation.ShouldBe(grouped ? "grouped-producer" : "standalone-composite");
            baseline.Read.CoverageReason.ShouldBe("observation-missing");
            sinkFailure.Read.CoverageReason.ShouldBe("observation-batch-incomplete");
            Console.WriteLine(FormattableString.Invariant(
                $"C2103 parity {label} offMs={baseline.ExecutionMilliseconds:F2} onMs={positive.ExecutionMilliseconds:F2} sinkFailureMs={sinkFailure.ExecutionMilliseconds:F2}"));
        }
    }

    [Test]
    public async Task C2103_stalled_sink_does_not_hold_checkpoint_completion()
    {
        foreach (var grouped in new[] { true, false })
        {
            var repo = TempDir();
            Directory.CreateDirectory(Path.Combine(repo, "sample"));
            File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var publication = new BuildObservationPublication();
            var results = Path.Combine(repo, ".antiphon", "checkpoints");
            // The publication deadline runs on the runtime clock, so the witness does not depend on host speed.
            var clock = new ControlledTimeProvider(ObservationEpoch);
            var arm = Task.Run(() => RunObservationArmAsync(repo, results,
                grouped, fails: true, TimingFault.None, journal => journal.FlushGate = () =>
                {
                    entered.TrySetResult();
                    return release.Task;
                }, stalledPublication: publication, clock: clock));
            try
            {
                await entered.Task.WaitAsync(ArmHangBound);
                arm.IsCompleted.ShouldBeFalse("the exit flush waits for the sink until its deadline");
                clock.Advance(TimeSpan.FromSeconds(2));
                var result = await arm.WaitAsync(ArmHangBound);
                result.Exit.ShouldBe(ExitCodes.FailedTests);
                publication.Completion.IsCompleted.ShouldBeFalse("the verdict is available while the sink is blocked");
            }
            finally
            {
                release.TrySetResult();
                await arm;
                await publication.Completion;
            }
        }
    }

    [Test]
    public async Task C2103_stalled_journal_leaves_observation_batch_incomplete()
    {
        foreach (var grouped in new[] { true, false })
        {
            var repo = TempDir();
            Directory.CreateDirectory(Path.Combine(repo, "sample"));
            File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
            var results = Path.Combine(repo, ".antiphon", "checkpoints");
            var publication = new BuildObservationPublication();
            var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new CancellationTokenSource();
            using var watchdog = new CancellationTokenSource(ArmHangBound);
            var unlock = release.Token;
            // The publication budget runs on the runtime clock: the fixture expires it, not host speed.
            var clock = new ControlledTimeProvider(ObservationEpoch);
            var arm = Task.Run(() => RunObservationArmAsync(repo, results, grouped, fails: true, TimingFault.None,
                journal =>
                {
                    var journalLock = new FileStream(Path.Combine(journal.Root, ".journal.lock"),
                        FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    unlock.Register(journalLock.Dispose);
                    locked.SetResult();
                }, stalledPublication: publication, clock: clock));
            try
            {
                await locked.Task.WaitAsync(watchdog.Token);
                // Queue assigns Completion only when Task.Factory.StartNew returns, and the publisher's own thread can
                // reach this lock (and release this test) first; until then Completion is still the initial
                // Task.CompletedTask. Under CPU load that read raced (group-110 round 12 saw it in 2 of 3 runs).
                while (ReferenceEquals(publication.Completion, Task.CompletedTask))
                    await Task.Delay(1, watchdog.Token);
                publication.Completion.IsCompleted.ShouldBeFalse("the publisher waits on the held journal lock until its budget");
                clock.Advance(TimeSpan.FromSeconds(2));
                (await arm.WaitAsync(watchdog.Token)).Exit.ShouldBe(ExitCodes.FailedTests);
                // The worker must stop waiting for the journal before the fixture unlocks it.
                await publication.Completion.WaitAsync(watchdog.Token);
            }
            finally
            {
                release.Cancel();
                await arm;
                await publication.Completion;
            }
            var run = Directory.GetDirectories(results).Single();
            var read = await BuildObservationReplay.ReadAsync(run, CancellationToken.None);
            read.CoverageReason.ShouldBe("observation-batch-incomplete");
        }
    }

    [Test]
    public async Task C2103_produced_attempt_is_bound_to_the_lease()
    {
        var repo = TempDir();
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
        var result = await RunObservationArmAsync(repo, Path.Combine(repo, ".antiphon", "checkpoints"),
            grouped: false, fails: false, TimingFault.None);
        var phase = result.Read.Events.Single().BuildPhase!;
        phase.TaskId.ShouldBe(ObservationTask.ToString("D"));
        phase.AttemptId.ShouldBe(ObservationSession.ToString("D"), "owner-attempt-from-the-production-row");
        phase.LeaseId.ShouldBe(ObservationLease.ToString("D"));
    }

    [Test]
    public async Task C2103_standalone_refusal_does_not_retain_raw_project_path()
    {
        var repo = TempDir();
        const string project = "customer-private/sample.csproj";
        var result = await RunObservationArmAsync(repo, Path.Combine(repo, ".antiphon", "checkpoints"),
            grouped: false, fails: false, TimingFault.None, project: project, refuse: true);
        result.Exit.ShouldBe(ExitCodes.Invalid);
        result.Commands.ShouldBeEmpty();
        var observation = result.Read.Events.Single();
        System.Text.Json.JsonSerializer.Serialize(observation, TimingJournal.Json).ShouldNotContain(project);
        observation.BuildPhase!.Project.ShouldNotBeNull().ShouldMatch("^[0-9a-f]{64}$");
    }

    private static async Task<ObservationArm> RunObservationArmAsync(string repo, string results,
        bool grouped, bool fails, TimingFault? fault, Action<TimingJournal>? configureJournal = null,
        string project = "sample", bool refuse = false, BuildObservationPublication? stalledPublication = null, SlotLease? suppliedLease = null,
        ControlledTimeProvider? clock = null)
    {
        clock ??= new ControlledTimeProvider(ObservationEpoch);
        var driver = new FakeDriver();
        var slots = new ObservationSlotTrace(refuse, suppliedLease);
        var console = new StringWriter();
        var boundProducer = grouped && suppliedLease is not null;
        var runtime = new CheckpointApp.Runtime
        {
            RepoRoot = repo, Driver = driver, Slots = slots, SourceCapture = _ => ObservationSource,
            EnvironmentLookup = name => name switch
            {
                "ANTIPHON_TASK_ID" when !grouped || boundProducer => ObservationTask.ToString("D"),
                "ANTIPHON_SESSION_ID" when !grouped || boundProducer => ObservationSession.ToString("D"),
                "ANTIPHON_API" when boundProducer => "http://owner.test",
                "ANTIPHON_TASK_TOKEN" when boundProducer => "fixture",
                _ => null,
            },
            OwnerHandler = boundProducer ? new ObservationOwner() : null,
            TimeProvider = clock, Output = console,
            CleanupContext = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner(), clock),
            RowStamp = () => "20261127-000000-abcd", RunStamp = () => "20261127-000000-abcd",
            ReportHost = new ReportHost { Os = "fixture", Cores = 6, MemAvailableMb = 65536, LoadAvg = "fixture" },
            HostSnapshotText = "fixture", GitSnapshotText = "fixture",
            BuildObservationPublication = stalledPublication ?? new(),
            BuildObservationJournal = path =>
            {
                var journal = TimingJournal.Open(path);
                journal.Fault = fault.GetValueOrDefault();
                configureJournal?.Invoke(journal);
                return journal;
            },
        };
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request),
                ("Antiphon.Tests.ExampleSurfaceTests.case", fails ? "Failed" : "Passed"));
            return Task.FromResult(new DriverResult(fails ? 2 : 0, "", ""));
        });
        using var deadline = new CancellationTokenSource(ArmHangBound);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        string run;
        int exit;
        if (grouped)
        {
            var manifest = new CheckpointManifest
            {
                ResultsRoot = results,
                Builds = [new BuildSpec { Id = ObservationBuild, Project = "sample", OutputPath = ObservationBuild + "/" }],
                Checkpoints = [new CheckpointSpec
                {
                    Id = "CP-1", After = ["S0"], Build = ObservationBuild, Filter = ObservationFilter, MinExecuted = 1,
                }],
            };
            run = CheckpointApp.CreateRun(manifest, new RunRequest
            {
                Commit = ObservationSource.Commit!, Branch = "fixture", ObserveBuilds = fault.HasValue,
                OwnerTaskId = boundProducer ? ObservationTask.ToString("D") : null,
                OwnerSessionId = boundProducer ? ObservationSession.ToString("D") : null,
            }, repo, runtime);
            exit = await CheckpointApp.ExecuteAsync(run, deadline.Token, runtime);
            await runtime.BuildObservationPublication.FlushOnExitAsync();
        }
        else
        {
            string[] args = ["row", "--name", "CP-1", "--project", project, "--output-path", ObservationBuild + "/",
                "--filter", ObservationFilter, "--results-root", results, "--min-executed", "1"];
            if (fault.HasValue)
                args = [.. args, "--observe-builds"];
            exit = await Antiphon.Checkpoints.Program.MainAsync(args, runtimeFactory: _ => runtime);
            run = Path.Combine(results, "CP-1-20261127-000000-abcd");
        }
        var milliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var json = File.ReadAllBytes(Path.Combine(run, "report.json"));
        var markdown = File.ReadAllBytes(Path.Combine(run, "report.md"));
        var report = ReceiptJson.Parse<ReportModel>(System.Text.Encoding.UTF8.GetString(json), ReportWriter.Json);
        var row = report.Rows.Single();
        var trx = refuse ? new TrxParseResult() : TrxReport.Parse(row.Trx!);
        if (stalledPublication is not null)
            return new(exit, driver.Calls, slots.Events, json, markdown, row.Line!, trx, new([], null), milliseconds);
        var read = await BuildObservationReplay.ReadAsync(run, deadline.Token, clock);
        if (fault == TimingFault.None)
            read.Events.Count.ShouldBe(1, read.CoverageReason);
        if (grouped)
            RunOwnershipStore.Read(run, runtime.CleanupContext).ShouldNotBeNull().Launched.ShouldBeNull();
        // The in-process arm has joined and its bytes are in memory. Dispose its artifacts
        // through an owned scratch root so the next arm can use the same logical paths.
        var archive = OwnedTempRoot.CreateOwned();
        try
        {
            Directory.Move(run, Path.Combine(archive, "results"));
            // The build wrote the project's standard bin/ and obj/ (the build record is obj/checkpoint-build-source.json).
            foreach (var output in new[] { "bin", "obj" })
                if (Directory.Exists(Path.Combine(repo, "sample", output)))
                    Directory.Move(Path.Combine(repo, "sample", output), Path.Combine(archive, output));
        }
        finally
        {
            OwnedTempRoot.Release(archive);
        }
        return new(exit, driver.Calls, slots.Events, json, markdown, row.Line!, trx, read, milliseconds);
    }

    private sealed record ObservationArm(int Exit, IReadOnlyList<DriverRequest> Commands, IReadOnlyList<string> Slots,
        byte[] Json, byte[] Markdown, string Line, TrxParseResult Trx, BuildObservationRead Read, double ExecutionMilliseconds);

    private sealed class ObservationOwner : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    summary = new { id = ObservationTask, status = "Working", agentSessionId = ObservationSession },
                    session = new { sessionId = ObservationSession, status = "Running" },
                }),
            });
    }

    private sealed class ObservationSlotTrace(bool refuse, SlotLease? suppliedLease) : IBuildSlotClient
    {
        internal List<string> Events { get; } = [];
        public Task<SlotSession> ProbeAsync(CancellationToken cancellationToken) => Task.FromResult(new SlotSession("enabled", 6));

        public Task<SlotLease> AcquireAsync(SlotSession session, string label, CancellationToken cancellationToken)
        {
            if (refuse)
                return Task.FromResult(new SlotLease { State = "refused", ExitCode = ExitCodes.Invalid });
            Events.Add("grant " + label);
            if (suppliedLease is not null && label == "build:" + ObservationBuild)
                return Task.FromResult(suppliedLease);
            return Task.FromResult(new SlotLease
            {
                State = "granted", MaxCpuCount = session.MaxCpuCount, LeaseId = ObservationLease.ToString(),
                BrokerEndpoint = "http://slots.test/build-slots",
                ReleaseAsync = _ =>
                {
                    Events.Add("release " + label);
                    return Task.CompletedTask;
                },
            });
        }
    }

    // One real broker grant and grouped producer arm (ObserveBrokerAndCustodyAsync); the coverage rules are pure
    // functions of what it observed, so each scenario is checked on a fresh copy of that one observation.
    [Test]
    public async Task C2103_broker_and_custody_telemetry_gaps_are_explicit()
    {
        var capture = await ObserveBrokerAndCustodyAsync();
        foreach (var scenario in new[] { "matching", "authority", "lease", "task", "attempt", "run", "build", "journal-only" })
            BrokerTelemetryGapIsExplicit(capture, scenario);
        CustodyTelemetryGapIsExplicit(capture);
    }

    private static void BrokerTelemetryGapIsExplicit(BrokerCapture capture, string scenario)
    {
        var (observation, binding, history, request, producer, custody) =
            capture.Fresh(authenticateProducerRole: scenario != "journal-only");
        var phase = observation.BuildPhase.ShouldNotBeNull();
        if (scenario == "journal-only")
        {
            BuildObservationReplay.MeasureProducerHold(observation, binding, history)
                .ShouldBe(new BrokerCoverage("unknown", "producer-role-unverified", null), scenario);
            return;
        }
        if (scenario != "matching")
        {
            observation.BuildPhase = scenario switch
            {
                "authority" => phase with { BrokerAuthority = CheckpointBuildObservation.BrokerAuthority("http://another-broker.test/build-slots") },
                "lease" => phase with { LeaseId = Guid.NewGuid().ToString("D") },
                "task" => phase with { TaskId = Guid.NewGuid().ToString("D") },
                "attempt" => phase with { AttemptId = Guid.NewGuid().ToString("D") },
                "build" => phase with { BuildId = "another-build" },
                _ => phase,
            };
            if (scenario == "run")
                observation.RunId = "another-run";
            BuildObservationReplay.MeasureProducerHold(observation, binding, history)
                .ShouldBe(new BrokerCoverage("unknown", "identity-mismatch:" + scenario, null), scenario);
            return;
        }

        var held = BuildObservationReplay.MeasureProducerHold(observation, binding, history);
        held.ShouldBe(new BrokerCoverage("known", null, 5, binding));

        foreach (var invocation in new[] { "standalone-composite", "standalone-replay" })
        {
            observation.BuildPhase = phase with { Invocation = invocation };
            BuildObservationReplay.MeasureProducerHold(observation, binding, history)
                .ShouldBe(new BrokerCoverage("unknown", "producer-lease-required", null), invocation);
            BuildObservationReplay.Classify(observation, producer, request, held, custody)
                .ShouldBe(new BuildAvailabilityResult("ineligible", "producer-lease-required"), invocation);
        }
        observation.BuildPhase = phase;
        BuildObservationReplay.Classify(observation, producer, request, held, custody).Status.ShouldBe("eligible-ready");

        var unknown = BuildObservationReplay.MeasureProducerHold(observation, binding, null);
        unknown.ShouldBe(new BrokerCoverage("unknown", "broker-telemetry-unreachable", null), "broker-405");
        BuildObservationReplay.Classify(observation, producer, request, unknown, custody).Status.ShouldBe("unknown");
        BuildObservationReplay.MeasureProducerHold(observation, binding, []).Reason.ShouldBe("broker-pair-missing");
        foreach (var other in new ProducerLeaseBinding?[]
                 {
                     null, binding with { AttemptId = Guid.NewGuid().ToString("D") },
                     binding with { LeaseId = Guid.NewGuid() }, binding with { Authority = "another-broker" },
                 })
        {
            var mismatched = held with { Binding = other };
            BuildObservationReplay.Classify(observation, producer, request, mismatched, custody)
                .ShouldBe(new BuildAvailabilityResult("unknown", "broker-binding-unverified"));
        }
    }

    private static void CustodyTelemetryGapIsExplicit(BrokerCapture capture)
    {
        var (observation, binding, history, request, producer, custody) = capture.Fresh(authenticateProducerRole: true);
        var held = BuildObservationReplay.MeasureProducerHold(observation, binding, history);
        held.HeldSeconds.ShouldBe(5);
        BuildObservationReplay.Classify(observation, producer, request, held, custody).Status.ShouldBe("eligible-ready");
        BuildObservationReplay.Classify(observation, producer, request, held, null)
            .ShouldBe(new BuildAvailabilityResult("unknown", "custody-record-unreachable"), "custody-access-denied");
        BuildObservationReplay.Classify(observation, producer, request, held, custody with { RemovedAt = request.RequestedAt })
            .ShouldBe(new BuildAvailabilityResult("ineligible", "output-absent"));
    }

    private sealed record BrokerCapture(TimingEvent Observation, CheckpointBuildPhase Phase, string RunId, ProducerLeaseBinding Binding,
        DateTimeOffset GrantedAt, DateTimeOffset ReleasedAt, BuildAvailabilityRequest Request, ObservedBuild Producer,
        BuildCustodyEvidence Custody)
    {
        // A scenario may rewrite the observation's phase or run; each starts from the captured values.
        public (TimingEvent Observation, ProducerLeaseBinding Binding, ProducerLeaseTransition[] History, BuildAvailabilityRequest Request,
            ObservedBuild Producer, BuildCustodyEvidence Custody) Fresh(bool authenticateProducerRole)
        {
            Observation.BuildPhase = Phase;
            Observation.RunId = RunId;
            // Simulate role-attested grant telemetry. The broker fixture's live response carries no role.
            var grantTransition = new ProducerLeaseTransition(Binding, "grant", GrantedAt)
            {
                AuthenticatedGrantRole = authenticateProducerRole ? BrokerLeaseRole.GroupedProducer : BrokerLeaseRole.Unverified,
            };
            return (Observation, Binding, [grantTransition, new(Binding, "release", ReleasedAt)], Request, Producer, Custody);
        }
    }

    private async Task<BrokerCapture> ObserveBrokerAndCustodyAsync()
    {
        using var deadline = new CancellationTokenSource(ArmHangBound);
        var clock = new ControlledTimeProvider(ObservationEpoch);
        var transitions = new LeaseLog();
        await using var fixture = await BuildSlotBrokerFixture.StartAsync(clock: clock, log: transitions);
        var label = "build:" + ObservationBuild;
        using var acquired = await fixture.Http.PostAsJsonAsync("build-slots",
            new BuildSlotRequest(20, clock.GetUtcNow().UtcDateTime.AddSeconds(-1), label,
                SessionId: ObservationSession.ToString("D"), TaskId: ObservationTask.ToString("D")),
            deadline.Token);
        acquired.StatusCode.ShouldBe(HttpStatusCode.OK);
        var lease = (await acquired.Content.ReadFromJsonAsync<BuildSlotGrant>(deadline.Token))!.LeaseId!.Value;
        var grant = fixture.Broker.List().Leases.Single();
        grant.LeaseId.ShouldBe(lease);
        grant.TaskId.ShouldBe(ObservationTask.ToString("D"));
        grant.SessionId.ShouldBe(ObservationSession.ToString("D"));
        var endpoint = new Uri(fixture.Http.BaseAddress!, "build-slots").AbsoluteUri;
        var repo = TempDir();
        Directory.CreateDirectory(Path.Combine(repo, "sample"));
        File.WriteAllText(Path.Combine(repo, "sample", "sample.csproj"), """<Project Sdk="Microsoft.NET.Sdk" />""");
        var arm = await RunObservationArmAsync(repo, Path.Combine(repo, ".antiphon", "checkpoints"), grouped: true,
            fails: false, TimingFault.None, suppliedLease: new SlotLease
            {
                State = "granted", MaxCpuCount = 6, LeaseId = lease.ToString("D"), BrokerEndpoint = endpoint,
                ReleaseAsync = async token =>
                {
                    clock.Advance(TimeSpan.FromSeconds(5));
                    using var released = await fixture.Http.DeleteAsync("build-slots/" + lease, token);
                    released.StatusCode.ShouldBe(HttpStatusCode.NoContent);
                },
            });
        arm.Exit.ShouldBe(ExitCodes.Green);
        arm.Slots.ShouldBe(["grant " + label, "grant CP-1@" + ObservationBuild, "release CP-1@" + ObservationBuild]);
        arm.Commands.Single(CheckpointFixtures.IsRun).Arguments.ShouldContain("--no-build");
        var observation = arm.Read.Events.Single();
        var phase = observation.BuildPhase.ShouldNotBeNull();
        phase.Invocation.ShouldBe("grouped-producer");
        var terminal = transitions.Entries.Single(entry => entry.Id == lease && entry.Held is not null);
        terminal.Held.ShouldBe(5);
        fixture.Broker.List().Occupied.ShouldBe(0);
        using var denied = await fixture.Http.GetAsync("build-slots/" + lease, deadline.Token);
        denied.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);

        var binding = new ProducerLeaseBinding(CheckpointBuildObservation.BrokerAuthority(endpoint)!,
            fixture.Broker.Metrics().BrokerStartedAtUtc.ToString("O"), lease, grant.TaskId!,
            "20261127-000000-abcd", ObservationBuild, grant.SessionId!);
        var grantedAt = new DateTimeOffset(grant.GrantedAtUtc);
        var releasedAt = grantedAt.AddSeconds(terminal.Held!.Value);
        var input = new BuildInputDescriptor("antiphon", ObservationSource.Commit!, ObservationSource.Fingerprint!,
            phase.Project!, phase.RequestedPropertiesDigest!, "graph", "toolchain", "fixture-runner", "linux", "x64");
        var output = Path.Combine(TempDir(), "fixture-runtime");
        File.WriteAllText(output, "fixture-owned runtime");
        File.Exists(output).ShouldBeTrue();
        var at = releasedAt.AddSeconds(1);
        return new(observation, phase, observation.RunId, binding, grantedAt, releasedAt,
            new("consumer", at, input), new(phase.TaskId!, phase.BuildId, input, phase.RequestedAt, phase.SettledAt,
                phase.Outcome, "generation", false),
            new(input.Runner, ObservationBuild, "generation", true, releasedAt, at.AddSeconds(2), null,
                releasedAt, at.AddSeconds(2), null));
    }

    private sealed class LeaseLog : ILoggerProvider, ILogger
    {
        public List<(Guid Id, double? Held)> Entries { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Dispose() { }

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> fields)
                return;
            if (fields.FirstOrDefault(field => field.Key == "LeaseId").Value is Guid id)
                Entries.Add((id, fields.FirstOrDefault(field => field.Key == "HeldSeconds").Value as double?));
        }
    }

    [Test]
    public async Task C2103_observation_reaches_the_reader_after_handoff()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var clock = new ControlledTimeProvider(ObservationEpoch);
        TimingEvent? replaySample = null;
        foreach (var fault in new[] { TimingFault.AfterSpoolBeforeAppend, TimingFault.AfterFlushBeforeAck,
                     TimingFault.None, TimingFault.BeforeSpool })
        {
            var root = Directory.CreateDirectory(Path.Combine(TempDir(), "run")).FullName;
            var writer = new CheckpointBuildObservation(root, "run", null, null, clock);
            var attempted = writer.Begin("grouped-producer", "build-1", "sample", ObservationSource);
            writer.Complete(attempted, "ok", "verified");
            var diagnostics = new List<string>();
            await writer.PublishAsync(path =>
            {
                var journal = TimingJournal.Open(path);
                journal.Fault = fault;
                return journal;
            }, diagnostics.Add);
            var journalRoot = CheckpointBuildObservation.JournalRoot(root);
            var spooled = Directory.Exists(Path.Combine(journalRoot, "spool"))
                ? Directory.GetFiles(Path.Combine(journalRoot, "spool"), "*.json")
                : [];
            var before = TimingJournal.Read(journalRoot);
            if (fault == TimingFault.BeforeSpool)
            {
                diagnostics.Single().ShouldContain("coverage=unknown");
                (await BuildObservationReplay.ReadAsync(root, deadline.Token, clock)).CoverageReason.ShouldBe("observation-batch-incomplete");
                continue;
            }
            if (fault == TimingFault.AfterSpoolBeforeAppend)
                before.Events.Count.ShouldBe(0, "after-spool-before-append");
            var eventId = spooled.Length == 1 ? Path.GetFileNameWithoutExtension(spooled[0]) : before.Events.Single().EventId;
            var reopened = await BuildObservationReplay.ReadAsync(root, deadline.Token, clock);
            var recorded = reopened.Events.Single();
            recorded.EventId.ShouldBe(eventId, "after-spool-before-append");
            recorded.BuildPhase!.BuildId.ShouldBe("build-1");
            recorded.BuildPhase.RequestedAt.ShouldBe(ObservationEpoch);
            reopened.CoverageReason.ShouldBe(fault == TimingFault.None ? null : "observation-batch-incomplete");
            (await BuildObservationReplay.ReadAsync(root, deadline.Token, clock)).Events.Count.ShouldBe(1);
            if (fault == TimingFault.None)
                replaySample = recorded;
            if (fault == TimingFault.AfterFlushBeforeAck)
            {
                var digest = recorded.PayloadIdentity;
                recorded.BuildPhase = recorded.BuildPhase with { RequestedPropertiesDigest = "different" };
                var conflict = await Should.ThrowAsync<TimingIntegrityException>(
                    () => TimingJournal.Open(journalRoot).AppendAsync(recorded, deadline.Token));
                conflict.Message.ShouldBe("event-conflict", "conflicting-replay");
                TimingJournal.Read(journalRoot).Events.Single().PayloadIdentity.ShouldBe(digest);
            }
        }

        var busyRoot = Directory.CreateDirectory(Path.Combine(TempDir(), "run")).FullName;
        var busyPath = CheckpointBuildObservation.JournalRoot(busyRoot);
        var heldShard = TimingJournal.Open(busyPath);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        heldShard.AfterSequenceAssigned = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(deadline.Token);
        };
        var staging = TimingJournal.Open(busyPath);
        staging.Fault = TimingFault.AfterSpoolBeforeAppend;
        var staged = replaySample.ShouldNotBeNull();
        await Should.ThrowAsync<TimingPersistenceException>(() => staging.AppendAsync(staged, deadline.Token));
        File.Exists(Path.Combine(busyPath, "spool", staged.EventId + ".json")).ShouldBeTrue();

        var held = heldShard.AppendAsync(new TimingEvent
        {
            RunId = "run", EventId = "busy-fixture", EventKind = "fixture", StartedAt = ObservationEpoch,
        }, deadline.Token);
        Task<BuildObservationRead>? reading = null;
        try
        {
            await entered.Task.WaitAsync(deadline.Token);
            reading = BuildObservationReplay.ReadAsync(busyRoot, deadline.Token, clock);
            reading.IsCompleted.ShouldBeFalse("busy-shard-awaits-release");
        }
        finally
        {
            release.TrySetResult();
            await held;
            if (reading is not null)
                await reading;
        }
        (await reading!).Events.Single().EventId.ShouldBe(replaySample!.EventId, "busy-shard-readback");

        var quotaRoot = Directory.CreateDirectory(Path.Combine(TempDir(), "run")).FullName;
        var capped = new CheckpointBuildObservation(quotaRoot, "quota", null, null, clock, eventLimit: 3);
        foreach (var build in new[] { "first", "second", "overflow" })
            capped.Complete(capped.Begin("grouped-producer", build, "sample", ObservationSource), "ok", "verified");
        await capped.PublishAsync(null, TextWriter.Null.WriteLine);
        var retained = await BuildObservationReplay.ReadAsync(quotaRoot, deadline.Token, clock);
        retained.Events.Count.ShouldBe(2, "full-observation-shard");
        retained.Events.Select(item => item.BuildPhase!.BuildId).ShouldBe(["first", "second"]);
        retained.CoverageReason.ShouldBe("observation-truncated");

        var byteQuotaRoot = Directory.CreateDirectory(Path.Combine(TempDir(), "run")).FullName;
        var byteCapped = new CheckpointBuildObservation(byteQuotaRoot, "byte-quota", null, null, clock, byteLimit: 6000);
        foreach (var build in Enumerable.Range(0, 10))
            byteCapped.Complete(byteCapped.Begin("grouped-producer", $"build-{build}", new string('p', 240),
                ObservationSource), "ok", "verified");
        await byteCapped.PublishAsync(null, TextWriter.Null.WriteLine);
        var byteRetained = await BuildObservationReplay.ReadAsync(byteQuotaRoot, deadline.Token, clock);
        byteRetained.Events.Count.ShouldBeGreaterThan(0);
        byteRetained.Events.Count.ShouldBeLessThan(10);
        byteRetained.CoverageReason.ShouldBe("observation-truncated");
    }
}
