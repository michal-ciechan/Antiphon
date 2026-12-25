using System.Diagnostics;
using System.Runtime.InteropServices;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

[Category("Integration")]
[Category("Slow")]
[NotInParallel("C1514Choke")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class TestTimingChokePointTests
{
    // Both arms stop once each has this much in-process wall. The old loop
    // also required a repetition count taken from one hot sample, so under
    // load a 10 s arm stretched to about 24 s and ten pairs passed 300 s.
    // Two seconds keeps nine pairs near a minute even when each repetition
    // slows, and the ratios are still taken over equal work.
    private const double ArmFloorMilliseconds = 2_000d;

    // Do not start another repetition once either arm is already past this.
    private const double ArmCeilingMilliseconds = 4_000d;

    // The pair loop stops here and fails the nine-pair count, inside the
    // 300 s test timeout.
    private const double PairCollectionBudgetMilliseconds = 180_000d;

    // October V-13, opt-in only. Windows took 14-16 reps per two seconds.
    // Fix the work before warmup and reject a short arm instead of topping it up.
    private const int V13Repetitions = 86;
    private const double V13FloorMilliseconds = 10_000d;

    [Test]
    [Timeout(300_000)]
    public async Task C1514T_DbHostGit(CancellationToken cancellationToken)
    {
        var root = C1514Support.FreshRoot();
        using var session = C1514Support.Open(root);
        var testId = TestContext.Current!.Metadata.TestDetails.TestId;
        using (TestTiming.Install(session))
        {
            session.BeginCase(testId, "TestTimingChokePointTests", "C1514T_DbHostGit", [], session.NowTicks());
            // The assembly hook already started the shared store. Disable this lifecycle's
            // schema cache so start and migrate run after this session is installed.
            var lifecycle = new TestDbFixtureLifecycle(new TestDbOperations(), TestSchemaCache.Disabled);
            try
            {
                await using (var schema = await lifecycle.CreateIsolatedSchemaAsync())
                {
                    schema.ShouldNotBeNull();
                }

                await using (var host = new AntiphonWebAppFactory())
                {
                    using var client = host.CreateClient();
                    using var response = await client.GetAsync("/health", cancellationToken);
                    response.IsSuccessStatusCode.ShouldBeTrue();
                    (await response.Content.ReadAsStringAsync(cancellationToken)).ShouldBe("Healthy");
                }

                await using var git = new LandingGitFixture();
                var scratch = Path.Combine(git.Root, "scratch");
                Directory.CreateDirectory(scratch);
                var init = await git.Git.RunAsync(scratch, ["init", "-b", "master"], cancellationToken);
                init.Succeeded.ShouldBeTrue(init.Diagnostic);
                var rev = await git.Git.RunAsync(scratch, ["rev-parse", "--is-inside-work-tree"], cancellationToken);
                rev.Succeeded.ShouldBeTrue(rev.Diagnostic);
                session.EndCase(testId, "Passed", session.NowTicks());
            }
            catch
            {
                session.EndCase(testId, "Failed", session.NowTicks());
                throw;
            }
            finally
            {
                await lifecycle.DisposeAsync();
            }
        }

        session.Dispose();
        var bytes = File.ReadAllText(session.ShardPath!);
        bytes.ShouldNotContain("Password=", Case.Sensitive);
        bytes.ShouldNotContain("rev-parse", Case.Sensitive);
        bytes.ShouldNotContain("db-snapshot", Case.Sensitive);
        bytes.ShouldNotContain("db-restore", Case.Sensitive);
        foreach (var token in new[]
                 {
                     "db-create", "db-migrate", "db-cleanup", "host-startup", "host-shutdown",
                     "\"operation\":\"queue\"", "\"operation\":\"clone\"", "\"operation\":\"drop\"",
                     "\"operation\":\"spawn\"", "\"operation\":\"wait\"",
                 })
            bytes.ShouldContain(token, Case.Sensitive);
    }

    [Test]
    [Timeout(300_000)]
    public async Task C1514T_ReadOnlyTree(CancellationToken cancellationToken)
    {
        var root = C1514Support.FreshRoot();
        var tree = Path.Combine(root, "tree");
        var objects = Path.Combine(tree, "objects");
        Directory.CreateDirectory(objects);
        var loose = Path.Combine(objects, "loose");
        await File.WriteAllTextAsync(loose, "loose", cancellationToken);
        File.SetAttributes(loose, FileAttributes.ReadOnly);
        var outside = Path.Combine(root, "outside-target");
        Directory.CreateDirectory(outside);
        var marker = Path.Combine(outside, "keep.txt");
        await File.WriteAllTextAsync(marker, "keep", cancellationToken);
        Directory.CreateSymbolicLink(Path.Combine(tree, "link"), outside);

        var timing = Path.Combine(root, "timing");
        using var session = C1514Support.Open(timing);
        var testId = TestContext.Current!.Metadata.TestDetails.TestId;
        using (TestTiming.Install(session))
        {
            session.BeginCase(testId, "TestTimingChokePointTests", "C1514T_ReadOnlyTree", [], session.NowTicks());
            ReadOnlyDirectory.Delete(tree);
            session.EndCase(testId, "Passed", session.NowTicks());
        }

        session.Dispose();
        Directory.Exists(tree).ShouldBeFalse();
        File.Exists(marker).ShouldBeTrue();
        var bytes = File.ReadAllText(session.ShardPath!);
        bytes.ShouldContain("\"phase\":\"filesystem\"", Case.Sensitive);
        bytes.ShouldContain("\"operation\":\"delete-tree\"", Case.Sensitive);
        bytes.ShouldNotContain(outside, Case.Sensitive);
    }

    [Test]
    // TotalProcessorTime includes unrelated tests in this process. The class's
    // named constraint only excludes its own group; this method must run alone.
    [NotInParallel]
    [Timeout(300_000)]
    public async Task C1514T_Overhead(CancellationToken cancellationToken)
    {
        var v13Root = Environment.GetEnvironmentVariable("ANTIPHON_C1514_V13_ROOT");
        var certify = !string.IsNullOrWhiteSpace(v13Root);
        var evidence = certify
            ? Directory.CreateDirectory(Path.Combine(v13Root!, Guid.NewGuid().ToString("N"))).FullName
            : C1514Support.FreshRoot();
        string SampleRoot(string name) => certify ? Path.Combine(evidence, name) : C1514Support.FreshRoot();
        var floor = certify ? V13FloorMilliseconds : ArmFloorMilliseconds;
        Console.WriteLine("C1514_OVERHEAD " + evidence);
        // An instrumented rc parent must not accidentally enable the OFF arm.
        using var disabled = TestTimingSession.TryOpen(new TestTimingConfig());
        using var offLease = TestTiming.Install(disabled);
        TestTiming.Resolve()!.Enabled.ShouldBeFalse("off-recorder-disabled");
        // Pin one CPU, leave the idle P-state before the clocks, and interleave
        // OFF/ON repetitions so both walls share one frequency window. Acceptance
        // is the paired wall median under 10% and the paired processor-time
        // median under 5%. Routine runs report a hot-sample estimate only.
        // V-13 fixes the repetition count and also checks both 2% bounds.
        PinCurrentCpu();
        HeatUntilFast();
        var one = TimeInProcessRep();
        var reps = certify ? V13Repetitions
            : Math.Clamp((int)Math.Ceiling(floor / Math.Max(one.TotalMilliseconds, 0.01d)), 4, 80);
        var testClock = Stopwatch.StartNew();
        var lifecycle = new TestDbFixtureLifecycle();
        var setup = Stopwatch.StartNew();
        try
        {
            await using (var schema = await lifecycle.CreateIsolatedSchemaAsync())
                schema.ShouldNotBeNull();
            // V-13 shares one isolated TestServer and charges a health request to each arm.
            await using var host = certify ? new AntiphonWebAppFactory() : null;
            using var client = host?.CreateClient();
            if (!certify)
                await RecordHostStartupAsync(cancellationToken);
            setup.Stop();
            var warm = await PairedSampleAsync(lifecycle, client, SampleRoot("warm"), offFirst: true, cancellationToken);
            var ratios = new List<double>();
            var cpuRatios = new List<double>();
            var samples = new List<object>();
            // Nine pairs are required. Stop on the wall budget and fail the
            // count; do not accept a shorter sample because the ratio looks small.
            for (var pairIndex = 0; pairIndex < PairedOverheadStatistics.MinimumPairs; pairIndex++)
            {
                // Twenty fixed arms including warmup already exceed the routine budget.
                // V-13 stays under the method's original 300 s timeout.
                if (!certify && testClock.Elapsed.TotalMilliseconds >= PairCollectionBudgetMilliseconds)
                    break;
                var offFirst = pairIndex % 2 == 0;
                var pair = await PairedSampleAsync(
                    lifecycle, client, SampleRoot($"pair-{pairIndex + 1}"), offFirst, cancellationToken);
                samples.Add(new
                {
                    offFirst,
                    offMs = pair.Off.Wall.TotalMilliseconds,
                    onMs = pair.On.Wall.TotalMilliseconds,
                    reachedArmFloor = pair.ReachedArmFloor,
                    dropped = pair.On.Dropped,
                    shardBytes = pair.On.ShardBytes,
                    repetitions = pair.On.Repetitions,
                    offCpuMs = pair.Off.Cpu.TotalMilliseconds,
                    onCpuMs = pair.On.Cpu.TotalMilliseconds,
                    offAllocatedBytes = pair.Off.AllocatedBytes,
                    onAllocatedBytes = pair.On.AllocatedBytes,
                    records = pair.On.Records,
                });
                // Keep observed numbers even if a later acceptance assertion fails.
                await File.WriteAllTextAsync(Path.Combine(evidence, "overhead-raw.json"),
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        status = "collecting", setupMs = setup.Elapsed.TotalMilliseconds, warm, samples,
                    }), cancellationToken);
                if (!pair.ReachedArmFloor)
                    break;
                pair.Off.Wall.TotalMilliseconds.ShouldBeGreaterThanOrEqualTo(floor);
                pair.On.Wall.TotalMilliseconds.ShouldBeGreaterThanOrEqualTo(floor);
                pair.Off.Repetitions.ShouldBe(pair.On.Repetitions, "paired-work-matches");
                pair.On.Dropped.ShouldBe(0);
                ratios.Add(OverheadAcceptance.Ratio(pair.On.Wall.TotalMilliseconds, pair.Off.Wall.TotalMilliseconds));
                cpuRatios.Add(OverheadAcceptance.Ratio(pair.On.Cpu.TotalMilliseconds, pair.Off.Cpu.TotalMilliseconds));
            }

            ratios.Count.ShouldBeGreaterThanOrEqualTo(
                PairedOverheadStatistics.MinimumPairs,
                "pairs that reached the arm floor inside the wall budget");

            var emptyOff = TimeEmptyScopes(SampleRoot("empty-off"), enabled: false);
            var emptyOn = TimeEmptyScopes(SampleRoot("empty-on"), enabled: true);
            var median = PairedOverheadStatistics.Median(ratios);
            var cpuMedian = PairedOverheadStatistics.Median(cpuRatios);
            var upper = PairedOverheadStatistics.BootstrapUpper(ratios);
            var payload = new
            {
                oneMs = one.TotalMilliseconds,
                reps,
                armFloorMs = floor,
                armCeilingMs = certify ? (double?)null : ArmCeilingMilliseconds,
                elapsedMs = testClock.Elapsed.TotalMilliseconds,
                setupMs = setup.Elapsed.TotalMilliseconds,
                warmMs = warm.On.Wall.TotalMilliseconds,
                warmDropped = warm.On.Dropped,
                warm,
                ratios,
                cpuRatios,
                median,
                cpuMedian,
                bootstrapUpper = upper,
                emptyOffNsPerScope = emptyOff.NsPerScope,
                emptyOnNsPerScope = emptyOn.NsPerScope,
                emptyOnBytesPerCase = emptyOn.BytesPerCase,
                emptyOffScopeNs = emptyOff.ScopeNs,
                emptyOnScopeNs = emptyOn.ScopeNs,
                emptyOffAllocatedBytesPerScope = emptyOff.AllocatedBytesPerScope,
                emptyOnAllocatedBytesPerScope = emptyOn.AllocatedBytesPerScope,
                samples,
            };
            await File.WriteAllTextAsync(Path.Combine(evidence, "overhead-raw.json"),
                System.Text.Json.JsonSerializer.Serialize(payload), cancellationToken);
            warm.On.Dropped.ShouldBe(0);
            median.ShouldBeLessThan(OverheadAcceptance.WallMedianBound);
            cpuMedian.ShouldBeLessThan(OverheadAcceptance.CpuMedianBound);
            OverheadAcceptance.Accepts(ratios, cpuRatios).ShouldBeTrue();
            if (certify)
            {
                median.ShouldBeLessThan(0.02d);
                upper.ShouldBeLessThan(0.02d);
            }
            emptyOn.BytesPerCase.ShouldBeGreaterThan(0d);
            // Worst observed empty-scope ON cost was 5.5 us. 50 us is about 9x.
            emptyOn.ScopeNs.ShouldBeLessThan(50_000d);
        }
        finally
        {
            await lifecycle.DisposeAsync();
        }
    }

    [Test]
    [Timeout(120_000)]
    public async Task C1514T_SlowRecorderExceedsOverhead(CancellationToken cancellationToken)
    {
        var wall = new List<double>();
        var cpu = new List<double>();
        for (var pair = 0; pair < PairedOverheadStatistics.MinimumPairs; pair++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sample = MeasureDelayedPair(pair % 2 == 0);
            wall.Add(OverheadAcceptance.Ratio(sample.OnWallMs, sample.OffWallMs));
            cpu.Add(OverheadAcceptance.Ratio(sample.OnCpuMs, sample.OffCpuMs));
        }

        // Eight phases per repetition, 50 ms each, against a few hundred
        // milliseconds of work. The wall median has to clear the acceptance
        // bound or the injection did not land on the ON arm. Processor time
        // barely moves, so the wall median is what rejects the sleep.
        PairedOverheadStatistics.Median(wall).ShouldBeGreaterThanOrEqualTo(OverheadAcceptance.WallMedianBound);
        OverheadAcceptance.Accepts(wall, cpu).ShouldBeFalse();
    }

    private readonly record struct DelayedPair(double OffWallMs, double OnWallMs, double OffCpuMs, double OnCpuMs);

    private static DelayedPair MeasureDelayedPair(bool offFirst)
    {
        var root = C1514Support.FreshRoot();
        var session = OpenReal(Path.Combine(root, "timing"), "slow");
        session.EventDelayMilliseconds = 50;
        using var process = Process.GetCurrentProcess();
        double offWall = 0;
        double onWall = 0;
        double offCpu = 0;
        double onCpu = 0;
        void Measure(bool enabled)
        {
            var cpuStart = process.TotalProcessorTime;
            var watch = Stopwatch.StartNew();
            if (enabled)
            {
                using (TestTiming.Install(session))
                    InProcessRep();
            }
            else
            {
                InProcessRep();
            }

            watch.Stop();
            var elapsedCpu = (process.TotalProcessorTime - cpuStart).TotalMilliseconds;
            if (enabled)
            {
                onWall += watch.Elapsed.TotalMilliseconds;
                onCpu += elapsedCpu;
            }
            else
            {
                offWall += watch.Elapsed.TotalMilliseconds;
                offCpu += elapsedCpu;
            }
        }

        try
        {
            if (offFirst)
            {
                Measure(false);
                Measure(true);
            }
            else
            {
                Measure(true);
                Measure(false);
            }
        }
        finally
        {
            session.Dispose();
        }

        return new DelayedPair(offWall, onWall, offCpu, onCpu);
    }

    // The host's background probes move pair walls by about a second. Record one
    // start and request here, then keep that process out of the paired interval.
    private static async Task RecordHostStartupAsync(CancellationToken cancellationToken)
    {
        var root = C1514Support.FreshRoot();
        var session = OpenReal(Path.Combine(root, "timing"), "host");
        var path = session.ShardPath!;
        using (var lease = TestTiming.Install(session))
        {
            var testId = TestContext.Current!.Metadata.TestDetails.TestId;
            TestTiming.BindTestId(testId);
            try
            {
                session.BeginCase(testId, "TestTimingChokePointTests", "C1514T_Overhead", [], session.NowTicks());
                await using var host = new AntiphonWebAppFactory();
                using var client = host.CreateClient();
                using var response = await client.GetAsync("/health", cancellationToken);
                response.IsSuccessStatusCode.ShouldBeTrue();
                session.EndCase(testId, "Passed", session.NowTicks());
            }
            finally
            {
                TestTiming.BindTestId(null);
            }
        }

        session.Dispose();
        var text = File.ReadAllText(path);
        text.ShouldContain("host-startup", Case.Sensitive);
        text.ShouldContain("host-shutdown", Case.Sensitive);
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_getcpu();

    [DllImport("libc", SetLastError = true)]
    private static extern int sched_setaffinity(int pid, IntPtr cpusetsize, ref ulong mask);

    private static void PinCurrentCpu()
    {
        if (!OperatingSystem.IsLinux())
            return;
        var cpu = sched_getcpu();
        if ((uint)cpu >= 64)
            return;
        ulong mask = 1UL << cpu;
        _ = sched_setaffinity(0, (IntPtr)sizeof(ulong), ref mask);
    }

    // A cold rep on the idle P-state is about 370ms; a hot rep is about 160ms.
    private static void HeatUntilFast()
    {
        for (var n = 0; n < 16; n++)
        {
            if (TimeInProcessRep().TotalMilliseconds < 220d)
                return;
        }
    }

    private static TimeSpan TimeInProcessRep()
    {
        var watch = Stopwatch.StartNew();
        InProcessRep();
        watch.Stop();
        return watch.Elapsed;
    }

    private static void InProcessRep()
    {
        for (var slice = 0; slice < 8; slice++)
        {
            using (TestTiming.BeginPhase(TestPhaseKind.OurCode, "span"))
            {
                var acc = slice;
                // One rep stays near a few hundred milliseconds so eighty reps still
                // cover ten seconds while eight spans per rep stay under the 4096 cap.
                for (var i = 0; i < 8_000_000; i++)
                    acc = unchecked(acc * 31 + i);
                if (acc == int.MinValue)
                    _ = acc.ToString();
            }
        }
    }

    private static async Task<PairResult> PairedSampleAsync(
        TestDbFixtureLifecycle lifecycle, HttpClient? client, string root, bool offFirst, CancellationToken cancellationToken)
    {
        var certify = client is not null;
        var floor = certify ? V13FloorMilliseconds : ArmFloorMilliseconds;
        var session = OpenReal(Path.Combine(root, "timing"), Guid.NewGuid().ToString("N"));
        var path = session.ShardPath!;
        if (!certify)
            HeatUntilFast();
        var testId = TestContext.Current!.Metadata.TestDetails.TestId;
        TestTiming.BindTestId(testId);
        session.BeginCase(testId, "TestTimingChokePointTests", "C1514T_Overhead", [], session.NowTicks());
        var off = TimeSpan.Zero;
        var on = TimeSpan.Zero;
        var offCpu = TimeSpan.Zero;
        var onCpu = TimeSpan.Zero;
        long offAllocated = 0;
        long onAllocated = 0;
        var completedRepetitions = 0;
        var reachedArmFloor = false;
        using var process = Process.GetCurrentProcess();
        async Task MeasureIoAsync(bool enabled)
        {
            var cpu = process.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes(precise: false);
            var wall = await TimeIoAsync(lifecycle, client, session, enabled, cancellationToken);
            var elapsedCpu = process.TotalProcessorTime - cpu;
            var elapsedAllocated = GC.GetTotalAllocatedBytes(precise: false) - allocated;
            if (enabled) { on += wall; onCpu += elapsedCpu; onAllocated += elapsedAllocated; }
            else { off += wall; offCpu += elapsedCpu; offAllocated += elapsedAllocated; }
        }
        try
        {
            // In routine runs stop at the first equal repetition where both arms have reached
            // the floor. Eight spans per repetition and a 400-repetition cap
            // stay under SpanCap. The ceiling refuses another repetition once
            // either arm is already past it, so a slow host cannot be kept on
            // a fast-sample repetition count.
            var limit = certify ? V13Repetitions : 400;
            for (var repetition = 0; repetition < limit; repetition++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!certify && (Math.Min(off.TotalMilliseconds, on.TotalMilliseconds) >= floor
                    || Math.Max(off.TotalMilliseconds, on.TotalMilliseconds) >= ArmCeilingMilliseconds))
                    break;
                for (var step = 0; step < 2; step++)
                {
                    var onStep = offFirst ? step == 1 : step == 0;
                    var cpu = process.TotalProcessorTime;
                    var allocated = GC.GetTotalAllocatedBytes(precise: false);
                    var watch = Stopwatch.StartNew();
                    if (onStep)
                    {
                        using (TestTiming.Install(session))
                            InProcessRep();
                    }
                    else
                        InProcessRep();
                    watch.Stop();
                    var elapsedCpu = process.TotalProcessorTime - cpu;
                    var elapsedAllocated = GC.GetTotalAllocatedBytes(precise: false) - allocated;
                    if (onStep) { on += watch.Elapsed; onCpu += elapsedCpu; onAllocated += elapsedAllocated; }
                    else { off += watch.Elapsed; offCpu += elapsedCpu; offAllocated += elapsedAllocated; }
                }

                completedRepetitions++;
            }

            reachedArmFloor = off.TotalMilliseconds >= floor && on.TotalMilliseconds >= floor;

            if (offFirst)
            {
                await MeasureIoAsync(enabled: false);
                await MeasureIoAsync(enabled: true);
            }
            else
            {
                await MeasureIoAsync(enabled: true);
                await MeasureIoAsync(enabled: false);
            }
        }
        finally
        {
            var flush = Stopwatch.StartNew();
            var cpu = process.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes(precise: false);
            session.Dispose();
            flush.Stop();
            on += flush.Elapsed;
            onCpu += process.TotalProcessorTime - cpu;
            onAllocated += GC.GetTotalAllocatedBytes(precise: false) - allocated;
            TestTiming.BindTestId(null);
        }

        var dropped = 0;
        var bytes = new FileInfo(path).Length;
        foreach (var line in File.ReadLines(path))
        {
            if (!line.Contains("\"droppedPhaseCount\":", StringComparison.Ordinal))
                continue;
            var marker = "\"droppedPhaseCount\":";
            var at = line.IndexOf(marker, StringComparison.Ordinal);
            var tail = line[(at + marker.Length)..];
            var end = 0;
            while (end < tail.Length && char.IsDigit(tail[end]))
                end++;
            if (end > 0)
                dropped = int.Parse(tail[..end], System.Globalization.CultureInfo.InvariantCulture);
        }

        var text = File.ReadAllText(path);
        text.ShouldContain("db-create", Case.Sensitive);
        text.ShouldContain("filesystem", Case.Sensitive);
        text.ShouldContain("process-spawn", Case.Sensitive);
        var records = File.ReadLines(path).Count();
        return new PairResult(
            new SampleResult(off, 0, 0, completedRepetitions, offCpu, offAllocated, 0),
            new SampleResult(on, dropped, bytes, completedRepetitions, onCpu, onAllocated, records),
            reachedArmFloor);
    }

    private static async Task<TimeSpan> TimeIoAsync(
        TestDbFixtureLifecycle lifecycle, HttpClient? client, TestTimingSession session, bool enabled, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        if (!enabled)
        {
            await IoWorkloadAsync(lifecycle, client, cancellationToken);
            watch.Stop();
            return watch.Elapsed;
        }

        using (TestTiming.Install(session))
        {
            await IoWorkloadAsync(lifecycle, client, cancellationToken);
            var testId = TestContext.Current!.Metadata.TestDetails.TestId;
            session.EndCase(testId, "Passed", session.NowTicks());
        }

        watch.Stop();
        return watch.Elapsed;
    }

    private static async Task IoWorkloadAsync(TestDbFixtureLifecycle lifecycle, HttpClient? client, CancellationToken cancellationToken)
    {
        await using (var schema = await lifecycle.CreateIsolatedSchemaAsync())
            schema.ShouldNotBeNull();

        if (client is not null)
            (await client.GetStringAsync("/health", cancellationToken)).ShouldBe("Healthy");

        await using var git = new LandingGitFixture();
        var scratch = Path.Combine(git.Root, "scratch");
        Directory.CreateDirectory(scratch);
        var init = await git.Git.RunAsync(scratch, ["init", "-b", "master"], cancellationToken);
        init.Succeeded.ShouldBeTrue(init.Diagnostic);
        var tree = Path.Combine(git.Root, "fs");
        Directory.CreateDirectory(tree);
        var file = Path.Combine(tree, "obj");
        await File.WriteAllTextAsync(file, "x", cancellationToken);
        File.SetAttributes(file, FileAttributes.ReadOnly);
        ReadOnlyDirectory.Delete(tree);
    }

    private static EmptyCost TimeEmptyScopes(string root, bool enabled)
    {
        var watch = Stopwatch.StartNew();
        TestTimingSession? session = null;
        IDisposable? lease = null;
        long scopeTicks = 0;
        long scopeAllocated = 0;
        if (enabled)
        {
            session = OpenReal(Path.Combine(root, "timing"), "empty");
            lease = TestTiming.Install(session);
        }

        try
        {
            for (var state = 0; state < 1000; state++)
            {
                var id = "empty-" + state.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (session is not null)
                {
                    TestTiming.BindTestId(id);
                    session.BeginCase(id, "Empty", "Scopes", [], session.NowTicks());
                }

                var allocated = GC.GetAllocatedBytesForCurrentThread();
                var started = Stopwatch.GetTimestamp();
                for (var scope = 0; scope < 100; scope++)
                {
                    using var phase = TestTiming.BeginPhase(TestPhaseKind.OurCode, "span");
                }

                scopeTicks += Stopwatch.GetTimestamp() - started;
                scopeAllocated += GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (session is not null)
                    session.EndCase(id, "Passed", session.NowTicks());
            }
        }
        finally
        {
            session?.Dispose();
            lease?.Dispose();
            TestTiming.BindTestId(null);
            watch.Stop();
        }
        var bytes = session?.ShardPath is not null && File.Exists(session.ShardPath) ? new FileInfo(session.ShardPath).Length : 0L;
        return new EmptyCost(watch.Elapsed.TotalNanoseconds / 100_000d, enabled ? bytes / 1000d : 0d,
            Stopwatch.GetElapsedTime(0, scopeTicks).TotalNanoseconds / 100_000d, scopeAllocated / 100_000d);
    }

    private static TestTimingSession OpenReal(string root, string nonce)
    {
        var session = TestTimingSession.TryOpen(new TestTimingConfig
        {
            Root = root,
            RunId = "run-a",
            GroupId = "group-a",
            Attempt = "1",
            Suite = "suite-a",
            Pid = 4242,
            Nonce = nonce,
            AssemblyId = "asm1",
        });
        session.Enabled.ShouldBeTrue(session.FailureCode ?? "recorder disabled");
        return session;
    }

    private readonly record struct SampleResult(TimeSpan Wall, int Dropped, long ShardBytes,
        int Repetitions, TimeSpan Cpu, long AllocatedBytes, int Records);

    private readonly record struct PairResult(SampleResult Off, SampleResult On, bool ReachedArmFloor);

    private readonly record struct EmptyCost(double NsPerScope, double BytesPerCase,
        double ScopeNs, double AllocatedBytesPerScope);
}
