using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Store;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// GitHub #323: the on-disk store. Entries survive a restart (the index is rebuilt from the headers), large payloads are compressed, a
/// damaged file reads as a miss, concurrent misses fetch once and a failed fetch is never kept, the sweeper archives expired entries,
/// deletes unread ones, prunes the archive and keeps the byte caps, and the stats count hits, misses and the fetch time saved.
/// </summary>
[Category("Unit")]
public sealed class LocalStoreTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task C323_entries_survive_a_restart_are_compressed_and_a_damaged_file_reads_as_a_miss()
    {
        var root = Root();
        try
        {
            var time = new FakeTimeProvider(Start);
            var settings = new Monitor(new StoreSettings());
            var key = "github:acme/widgets@" + new string('a', 40);
            var big = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("/server/ @acme/backend alice\n", 200)));
            using (var store = Store(root, settings, time))
            {
                await store.PutAsync(StoreSettings.CodeOwners, key, big, new LocalStorePut(Version: "blob-1", FetchMs: 1200), default);
                await store.PutAsync(StoreSettings.CodeOwners, "small", "x"u8.ToArray(), null, default);
            }

            using var restarted = Store(root, settings, time);
            var entry = (await restarted.GetAsync(StoreSettings.CodeOwners, key, default)).ShouldNotBeNull();
            entry.Value.ShouldBe(big);
            entry.Info.Version.ShouldBe("blob-1");
            entry.Info.Expires.ShouldBe(Start.AddDays(7), "codeowners entries keep 7 days unless the writer says otherwise");
            entry.Info.Bytes.ShouldBeLessThan(big.Length, "a large payload is stored compressed");
            restarted.Enumerate(StoreSettings.CodeOwners).Select(e => e.Key).ShouldBe([key, "small"]);
            (await restarted.GetAsync(StoreSettings.CodeOwners, "absent", default)).ShouldBeNull();
            var stats = restarted.Stats().Namespaces.ShouldHaveSingleItem();
            (stats.Entries, stats.Hits, stats.Misses, stats.FetchMsSaved, stats.HitRate).ShouldBe((2, 1L, 1L, 1200L, 0.5));

            await File.WriteAllBytesAsync(PathOf(root, StoreSettings.CodeOwners, "small"), "junk"u8.ToArray());
            (await restarted.GetAsync(StoreSettings.CodeOwners, "small", default)).ShouldBeNull("a damaged entry is dropped and fetched again");
            File.Exists(PathOf(root, StoreSettings.CodeOwners, "small")).ShouldBeFalse();
            Should.Throw<ArgumentException>(() => restarted.Enumerate("../outside"));
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task C323_concurrent_misses_fetch_once_a_failed_fetch_is_not_kept_and_a_prefix_is_deleted()
    {
        var root = Root();
        try
        {
            using var store = Store(root, new Monitor(new StoreSettings()), new FakeTimeProvider(Start));
            var calls = 0;
            var gate = new TaskCompletionSource();
            async Task<LocalStoreValue> Fetch(CancellationToken ct)
            {
                Interlocked.Increment(ref calls);
                await gate.Task;
                return new LocalStoreValue("value"u8.ToArray(), TimeSpan.FromHours(1), "v1");
            }

            var waiters = Enumerable.Range(0, 8).Select(_ => store.GetOrAddAsync("pr-state", "acme/widgets#7", Fetch, default)).ToList();
            gate.SetResult();
            var expected = "value"u8.ToArray();
            (await Task.WhenAll(waiters)).ShouldAllBe(e => e.Value.SequenceEqual(expected) && e.Info.Version == "v1");
            calls.ShouldBe(1);
            (await store.GetOrAddAsync("pr-state", "acme/widgets#7", Fetch, default)).Info.Version.ShouldBe("v1");
            calls.ShouldBe(1);

            await Should.ThrowAsync<InvalidOperationException>(() =>
                store.GetOrAddAsync("pr-state", "acme/widgets#8", _ => throw new InvalidOperationException("host down"), default));
            (await store.GetOrAddJsonAsync("pr-state", "acme/widgets#8", _ => Task.FromResult(new[] { "ok" }), null, null, default))
                .ShouldBe(["ok"], "a failure is not kept, so the next call fetches");

            await store.PutAsync("pr-state", "acme/other#1", [1], null, default);
            store.DeletePrefix("pr-state", "acme/widgets#").ShouldBe(2);
            store.Enumerate("pr-state").Select(e => e.Key).ShouldBe(["acme/other#1"]);
            var stats = store.Stats().Namespaces.ShouldHaveSingleItem();
            (stats.Hits, stats.Misses).ShouldBe((1L, 3L), "the failed fetch and its retry each missed");
            store.DeleteNamespace("pr-state").ShouldBe(1);
            store.Enumerate("pr-state").ShouldBeEmpty();
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public async Task C323_the_sweeper_archives_expired_entries_deletes_unread_ones_prunes_the_archive_and_keeps_the_caps()
    {
        var root = Root();
        try
        {
            var time = new FakeTimeProvider(Start);
            var settings = new Monitor(new StoreSettings
            {
                Namespaces =
                {
                    ["state"] = new() { Ttl = TimeSpan.FromHours(1), UnreadDeleteAfter = TimeSpan.FromDays(2), ArchiveRetention = TimeSpan.FromDays(3) },
                    ["capped"] = new() { MaxBytes = 1600 },
                },
            });
            using var store = Store(root, settings, time);
            await store.PutAsync("state", "expires", [1], null, default);
            await store.PutAsync("state", "unread", [2], new LocalStorePut(TimeSpan.FromDays(10)), default);
            await store.PutAsync("state", "touched", [3], new LocalStorePut(TimeSpan.FromDays(10)), default);

            time.Advance(TimeSpan.FromHours(2));
            (await store.GetAsync("state", "expires", default)).ShouldBeNull("an expired entry is a miss");
            (await store.GetAsync("state", "expires", default, includeExpired: true)).ShouldNotBeNull("kept for a conditional revalidation");
            store.Sweep().ShouldBe(new LocalStoreSweep(1, 0, 0, 0));
            File.Exists(Path.Combine(root, LocalStore.ArchiveDirectory, "state", "2026-12-17", Hash("expires"))).ShouldBeTrue();

            time.Advance(TimeSpan.FromDays(1));
            store.Touch("state", "touched").ShouldBeTrue();
            time.Advance(TimeSpan.FromDays(1));
            store.Sweep().ShouldBe(new LocalStoreSweep(0, 1, 0, 0), "unread for 2 days goes; read a day ago stays");
            store.Enumerate("state").Select(e => e.Key).ShouldBe(["touched"]);

            time.Advance(TimeSpan.FromDays(2));
            store.Sweep().ArchiveDaysPruned.ShouldBe(1);
            Directory.Exists(Path.Combine(root, LocalStore.ArchiveDirectory, "state", "2026-12-17")).ShouldBeFalse();

            foreach (var key in new[] { "a", "b", "c" })
            {
                await store.PutAsync("capped", key, RandomNumberGenerator.GetBytes(600), null, default);
                time.Advance(TimeSpan.FromMinutes(1));
            }

            (await store.GetAsync("capped", "a", default)).ShouldNotBeNull();
            store.Sweep().Evicted.ShouldBe(1);
            store.Enumerate("capped").Select(e => e.Key).ShouldBe(["a", "c"], "the least recently read entry is evicted");
            store.Stats().Namespaces.Single(n => n.Namespace == "capped").Evictions.ShouldBe(1);
        }
        finally
        {
            Delete(root);
        }
    }

    [Test]
    public void C323_the_store_root_and_settings_are_checked()
    {
        var windows = new AgentTuiPathEnvironment(AgentTuiPlatform.Windows, @"C:\Users\dana\AppData\Local", null, @"C:\Users\dana");
        var linux = new AgentTuiPathEnvironment(AgentTuiPlatform.Linux, null, null, "/home/app");
        AntiphonDataPaths.ResolveStoreRoot(windows, null, null).ShouldBe(@"C:\Users\dana\AppData\Local\Antiphon\store");
        AntiphonDataPaths.ResolveStoreRoot(linux, null, null).ShouldBe("/home/app/.local/share/antiphon/store");
        AntiphonDataPaths.ResolveStoreRoot(linux, null, "/state/keyring").ShouldBe("/state/store", "beside the key ring on the state volume");
        AntiphonDataPaths.ResolveStoreRoot(linux, "/data/store", "/state/keyring").ShouldBe("/data/store");
        Should.Throw<InvalidOperationException>(() => AntiphonDataPaths.ResolveStoreRoot(linux, "store", null));

        var problems = new StoreSettings
        {
            MaxBytes = 0,
            SweepInterval = TimeSpan.FromSeconds(5),
            Namespaces = { ["Bad_NS"] = new() { Ttl = TimeSpan.Zero }, ["ok"] = new() { MaxBytes = -1 } },
        }.Problems();
        problems.ShouldBe(
        [
            "Store:MaxBytes 0 is not above 0.",
            "Store:SweepInterval 00:00:05 is under a minute.",
            "Store:Namespaces:Bad_NS: a namespace is lower-case letters, digits and '-', starting with a letter or digit (at most 63).",
            "Store:Namespaces:Bad_NS:Ttl 00:00:00 is not above 0.",
            "Store:Namespaces:ok:MaxBytes -1 is not above 0.",
        ]);
        new StoreSettings().For(StoreSettings.CodeOwners).Ttl.ShouldBe(TimeSpan.FromDays(7));
        new StoreSettings { Namespaces = { [StoreSettings.CodeOwners] = new() { MaxBytes = 10 } } }.For(StoreSettings.CodeOwners)
            .Ttl.ShouldBe(TimeSpan.FromDays(7), "a namespace setting keeps the built-in values it does not set");
    }

    /// <summary>
    /// GitHub #323 follow-up: at start the sweeper logs the resolved root and whether it can be written: information for a writable root
    /// (the probe file leaves nothing behind), a warning naming Store:Root for one that cannot be (here, a path under a file).
    /// </summary>
    [Test]
    public void C323_startup_reports_the_store_root_and_warns_when_it_cannot_be_written()
    {
        var root = Root();
        try
        {
            var settings = new Monitor(new StoreSettings());
            var log = new ListLogger();
            using (var store = Store(root, settings, TimeProvider.System))
            {
                LocalStoreSweeper.ReportRoot(store, log);
                log.Entries.ShouldBe([(LogLevel.Information, $"Store root: {store.Root} (writable).")]);
                Directory.EnumerateFileSystemEntries(store.Root).ShouldBeEmpty("the probe file is removed");
            }

            var file = Path.Combine(root, "not-a-directory");
            File.WriteAllText(file, "x");
            using var blocked = Store(Path.Combine(file, "store"), settings, TimeProvider.System);
            log.Entries.Clear();
            blocked.RootProblem().ShouldNotBeNull();
            LocalStoreSweeper.ReportRoot(blocked, log);
            var (level, message) = log.Entries.ShouldHaveSingleItem();
            level.ShouldBe(LogLevel.Warning);
            message.ShouldStartWith($"The store root {blocked.Root} cannot be written (");
            message.ShouldEndWith("Set Store:Root to a writable directory on a persistent volume.");
        }
        finally
        {
            Delete(root);
        }
    }

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    private static LocalStore Store(string root, IOptionsMonitor<StoreSettings> settings, TimeProvider time) =>
        new(root, settings, time, NullLogger<LocalStore>.Instance);

    private static string Root() => Path.Combine(Path.GetTempPath(), "antiphon-store-tests", Guid.NewGuid().ToString("N"));

    private static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    private static string PathOf(string root, string ns, string key) => Path.Combine(root, ns, Hash(key)[..2], Hash(key));

    private static void Delete(string root)
    {
        if (Directory.Exists(root))
            Directory.Delete(root, recursive: true);
    }

    private sealed class Monitor(StoreSettings value) : IOptionsMonitor<StoreSettings>
    {
        public StoreSettings CurrentValue => value;

        public StoreSettings Get(string? name) => value;

        public IDisposable? OnChange(Action<StoreSettings, string?> listener) => null;
    }
}
