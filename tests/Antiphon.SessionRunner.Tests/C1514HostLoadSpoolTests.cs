using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Integration"), Timeout(10_000)]
[ClassDataSource<C1514HostLoadFixture>(Shared = SharedType.PerTestSession)]
public class C1514HostLoadSpoolTests(C1514HostLoadFixture fixture)
{
    [Test]
    public void AppendSurvivesRestart()
    {
        var path = fixture.PrivatePath(); var settings = C1514HostLoadFixture.Config(path);
        var clock = new FakeTimeProvider(C1514HostLoadFixture.T0);
        var spool = new HostLoadSpool(path, settings, clock); var sample = C1514HostLoadFixture.Sample(spool);
        spool.Append(sample);
        var reopened = new HostLoadSpool(path, settings, clock);
        var page = reopened.ReadHistory(null, 120);
        page.Samples.Count.ShouldBe(1);
        page.Samples[0].Source.ShouldBe(sample.Source);
        page.Samples[0].CpuPercent.ShouldBe(40d);
        page.Samples[0].Load1.ShouldBe(24d);
        reopened.Append(sample);
        reopened.ReadHistory(null, 120).Samples.Count.ShouldBe(1);
    }
    [Test]
    public void PartialTailIsQuarantined()
    {
        var path = fixture.PrivatePath(); var settings = C1514HostLoadFixture.Config(path);
        var clock = new FakeTimeProvider(C1514HostLoadFixture.T0);
        var spool = new HostLoadSpool(path, settings, clock); spool.Append(C1514HostLoadFixture.Sample(spool));
        var source = new HostLoadSource("owned-runner", spool.RunnerStoreId, spool.BootId, 102);
        var tail = "{\"ordinal\":2,\"sample\":{\"source\":" + JsonSerializer.Serialize(source, PhoneHomeFraming.Json) + ",\"cpuPercent\":";
        using (var stream = new FileStream(Directory.GetFiles(path, "chunk-*.jsonl").Single(), FileMode.Append))
        { stream.Write(Encoding.UTF8.GetBytes(tail)); stream.WriteByte(0xc3); stream.Flush(true); }
        var page = new HostLoadSpool(path, settings, clock).ReadHistory(null, 120);
        page.Samples.Select(s => s.Source.Sequence).ShouldBe([101L]);
        page.Gaps.ShouldContain(g => g.BootId == source.BootId && g.FromSequence == 102 && g.ToSequence == 102);
        page.Complete.ShouldBeFalse();
        Directory.GetFiles(path, "*.quarantine-*").Length.ShouldBe(1);
    }
    [Test]
    public void CursorCannotSkipUncommitted()
    {
        var settings = C1514HostLoadFixture.Config(fixture.PrivatePath()); var clock = new FakeTimeProvider(C1514HostLoadFixture.T0);
        var spool = new HostLoadSpool(settings.HistoryPath!, settings, clock);
        spool.Append(C1514HostLoadFixture.Sample(spool, 101)); spool.Append(C1514HostLoadFixture.Sample(spool, 102));
        var first = spool.ReadHistory(null, 1); first.Samples.Single().Source.Sequence.ShouldBe(101);
        var parts = first.NextCursor!.Split('.');
        var payload = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0])).Replace("\"through\":1", "\"through\":2", StringComparison.Ordinal);
        var skipped = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)) + "." + parts[1];
        Should.Throw<ArgumentException>(() => spool.ReadHistory(skipped, 120));
        // Authenticate the negative vectors so the frontier/store checks, rather than the MAC,
        // must reject them. The key belongs only to this private fixture ledger.
        using var ledger = JsonDocument.Parse(File.ReadAllText(Path.Combine(settings.HistoryPath!, "cursor.json")));
        var secret = Convert.FromHexString(ledger.RootElement.GetProperty("secret").GetString()!);
        string Signed(Guid store, long from, long through)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new { store, from, through }, PhoneHomeFraming.Json);
            return Convert.ToBase64String(bytes) + "." + Convert.ToHexString(HMACSHA256.HashData(secret, bytes));
        }
        Should.Throw<ArgumentException>(() => spool.ReadHistory(Signed(spool.RunnerStoreId, 1, 2), 120));
        Should.Throw<ArgumentException>(() => spool.ReadHistory(Signed(Guid.NewGuid(), 0, 1), 120));
        spool.ReadHistory(null, 120).Samples.Select(s => s.Source.Sequence).ShouldBe([101L, 102L]);
        var otherSettings = C1514HostLoadFixture.Config(fixture.PrivatePath());
        var other = new HostLoadSpool(otherSettings.HistoryPath!, otherSettings, clock);
        other.Append(C1514HostLoadFixture.Sample(other));
        Should.Throw<ArgumentException>(() => spool.ReadHistory(other.ReadHistory(null, 1).NextCursor, 120));
        spool.ReadHistory(first.NextCursor, 120).Samples.Select(s => s.Source.Sequence).ShouldBe([102L]);
    }
    [Test]
    public void ReplayPreservesBootIdentity()
    {
        var settings = C1514HostLoadFixture.Config(fixture.PrivatePath()); var clock = new FakeTimeProvider(C1514HostLoadFixture.T0);
        var spool = new HostLoadSpool(settings.HistoryPath!, settings, clock); var old = C1514HostLoadFixture.Sample(spool);
        spool.Append(old);
        var restarted = new HostLoadSpool(settings.HistoryPath!, settings, clock);
        restarted.BootId.ShouldNotBe(spool.BootId);
        var fresh = C1514HostLoadFixture.Sample(restarted, 1); restarted.Append(fresh);
        var page = restarted.ReadHistory(null, 120);
        page.Samples.Select(s => s.Source).ShouldBe([old.Source, fresh.Source]);
        page.Samples.Select(s => s.CpuPercent).ShouldBe([40d, 40d]);
    }
    // Allow the durable writes and reopens to finish under load. The fake clock controls retention.
    [Test, Timeout(22_000)]
    public void CapsPersistExplicitGaps()
    {
        var settings = C1514HostLoadFixture.Config(fixture.PrivatePath()); settings.SpoolMaxBytes = 8192;
        var clock = new FakeTimeProvider(C1514HostLoadFixture.T0);
        var spool = new HostLoadSpool(settings.HistoryPath!, settings, clock);
        for (var i = 1; i <= 30; i++) spool.Append(C1514HostLoadFixture.Sample(spool, i));
        spool.Bytes.ShouldBeLessThanOrEqualTo(8192);
        var reopened = new HostLoadSpool(settings.HistoryPath!, settings, clock);
        reopened.ReadHistory(null, 120).Gaps.ShouldNotBeEmpty();
        clock.Advance(TimeSpan.FromHours(24));
        reopened.ReadHistory(null, 120).Samples.Count.ShouldBeGreaterThan(0);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        var expired = new HostLoadSpool(settings.HistoryPath!, settings, clock).ReadHistory(null, 120);
        expired.Samples.ShouldBeEmpty(); expired.Gaps.ShouldNotBeEmpty(); expired.Complete.ShouldBeFalse();
        var agedSettings = C1514HostLoadFixture.Config(fixture.PrivatePath());
        var agedClock = new FakeTimeProvider(C1514HostLoadFixture.T0);
        var aged = new HostLoadSpool(agedSettings.HistoryPath!, agedSettings, agedClock);
        aged.Append(C1514HostLoadFixture.Sample(aged, 1));
        agedClock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromMilliseconds(1));
        aged.Append(C1514HostLoadFixture.Sample(aged, 2) with { SampledAt = agedClock.GetUtcNow() });
        aged.ReadHistory(null, 120).Samples.Select(s => s.Source.Sequence).ShouldBe([2L], "A fresh append must not join an expired chunk.");
        aged.ReadHistory(null, 120).Gaps.ShouldContain(g => g.FromSequence == 1 && g.ToSequence == 1);
    }
    [Test]
    public async Task DiskFailurePreservesLiveSampling()
    {
        var settings = C1514HostLoadFixture.Config(fixture.PrivatePath()); settings.AppendQueueCapacity = 1;
        var clock = new FakeTimeProvider(C1514HostLoadFixture.T0); var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var available = false;
        using var capture = new HostLoadCaptureService(Options.Create(settings), clock, new UnknownAuthority(),
            NullLogger<HostLoadCaptureService>.Instance, open: () =>
            { if (!Volatile.Read(ref available)) { failed.TrySetResult(); throw new IOException(); } return new HostLoadSpool(settings.HistoryPath!, settings, clock); });
        await capture.StartAsync(CancellationToken.None); await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var store = new HostStatsStore(settings, clock);
        using var sampler = new HostStatsSamplerService(new ScriptedHostStatsProbe(), store, new MissingCpu(), () => [], _ => null,
            clock, Options.Create(settings), NullLogger<HostStatsSamplerService>.Instance, capture);
        var ticks = Task.Run(async () =>
        {
            await sampler.SampleOnceAsync(); clock.Advance(TimeSpan.FromSeconds(5)); await sampler.SampleOnceAsync();
            clock.Advance(TimeSpan.FromSeconds(5)); await sampler.SampleOnceAsync();
        });
        try
        {
            await Task.WhenAny(ticks, Task.Delay(TimeSpan.FromSeconds(30)));
            ticks.IsCompleted.ShouldBeTrue("preserved:PC-20:live-progress before releasing unavailable disk");
            await ticks;
            store.Latest().ShouldNotBeNull().At.ShouldBe(clock.GetUtcNow()); capture.DroppedSamples.ShouldBeGreaterThan(0);
        }
        finally
        {
            Volatile.Write(ref available, true); await Task.Delay(20); clock.Advance(TimeSpan.FromSeconds(5));
            await ticks.WaitAsync(TimeSpan.FromSeconds(30));
        }
        try
        {
            await C1514HostLoadFixture.EventuallyAsync(() => capture.LastAppendedAt is not null);
            var page = capture.ReadHistory(null, 120); page.Samples.Count.ShouldBe(1); page.Gaps.ShouldNotBeEmpty();
        }
        finally { await capture.StopAsync(CancellationToken.None); }
        // A reader also has bounded acquisition when a real append is held at its disk boundary.
        var heldSettings = C1514HostLoadFixture.Config(fixture.PrivatePath());
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldSpool = new HostLoadSpool(heldSettings.HistoryPath!, heldSettings, clock,
            appendObservation: (stage, _) => { if (stage == "before-flush") { entered.TrySetResult(); release.Wait(); } });
        var writer = Task.Run(() => heldSpool.Append(C1514HostLoadFixture.Sample(heldSpool)));
        Task<bool>? reader = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            reader = Task.Run(() => { try { heldSpool.ReadHistory(null, 120); return false; } catch (IOException) { return true; } });
            await Task.WhenAny(reader, Task.Delay(TimeSpan.FromSeconds(30)));
            reader.IsCompleted.ShouldBeTrue("history readers cannot wait indefinitely behind a stalled append");
            (await reader).ShouldBeTrue();
        }
        finally
        {
            release.Set(); await writer.WaitAsync(TimeSpan.FromSeconds(30));
            if (reader is not null) await reader.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>
    /// CARD-2914. An ordinary sample reaches the file without an fsync. The cursor stays at the
    /// last durable boundary until the capture service stops, which flushes the open chunk.
    /// A torn last line is still a gap (see <see cref="PartialTailIsQuarantined"/>).
    /// </summary>
    [Test]
    public async Task OrdinaryAppendDefersDiskFlushUntilStop()
    {
        var path = fixture.PrivatePath();
        var settings = C1514HostLoadFixture.Config(path);
        var clock = new FakeTimeProvider(C1514HostLoadFixture.T0);
        var spool = new HostLoadSpool(path, settings, clock);
        using var capture = new HostLoadCaptureService(Options.Create(settings), clock, new UnknownAuthority(),
            NullLogger<HostLoadCaptureService>.Instance, open: () => spool);
        await capture.StartAsync(CancellationToken.None);
        try
        {
            await C1514HostLoadFixture.EventuallyAsync(() =>
            {
                try { capture.ReadHistory(null, 1); return true; }
                catch (IOException) { return false; }
            });
            spool.Append(C1514HostLoadFixture.Sample(spool));
            CursorNext(path).ShouldBe(0);
            await capture.StopAsync(CancellationToken.None);
            CursorNext(path).ShouldBe(1);
            var reopened = new HostLoadSpool(path, settings, clock);
            var page = reopened.ReadHistory(null, 120);
            page.Samples.Count.ShouldBe(1);
            page.Gaps.ShouldBeEmpty();
            page.Complete.ShouldBeTrue();
        }
        finally { await capture.StopAsync(CancellationToken.None); }
    }

    private static long CursorNext(string path)
    {
        using var ledger = JsonDocument.Parse(File.ReadAllText(Path.Combine(path, "cursor.json")));
        return ledger.RootElement.GetProperty("next").GetInt64();
    }

    private sealed class MissingCpu : IProcessCpuProbe { public TimeSpan? TryGetTotalCpuTime(int pid, DateTime startedAt) => null; }
    private sealed class UnknownAuthority : IHostAdmissionSnapshotReader
    { public Task<HostAdmissionSnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(HostAdmissionSnapshot.Unknown()); }
}
