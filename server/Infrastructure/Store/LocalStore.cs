using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Store;

/// <summary>
/// GitHub #323: <see cref="ILocalStore"/> on disk. One file per entry, <c>&lt;Root&gt;/&lt;ns&gt;/&lt;hash[0..2]&gt;/&lt;hash&gt;</c> (the hash is
/// the key's SHA-256): a small binary header (magic <c>ALS1</c>, flags, created, last read, expires, fetch time, key, version, the
/// payload's SHA-256, its length), then the payload, Brotli-compressed when that is smaller. Writes go to <c>_tmp</c> and are renamed
/// into place, so a reader sees a whole entry. The index is in memory, rebuilt per namespace from the headers on first use (the
/// sweeper touches every namespace at startup). The last read is written back in place at most once an hour per entry.
/// </summary>
public sealed class LocalStore : ILocalStore, IDisposable
{
    public const string MeterName = "Antiphon.Store";
    public const string ArchiveDirectory = "_archive";
    public const string TempDirectory = "_tmp";

    private static readonly byte[] Magic = "ALS1"u8.ToArray();
    private const int LastReadOffset = 13;
    private const int CompressFrom = 512;
    private static readonly long PersistReadEveryMs = (long)TimeSpan.FromHours(1).TotalMilliseconds;
    private static readonly long TempAgeMs = (long)TimeSpan.FromHours(1).TotalMilliseconds;

    private readonly IOptionsMonitor<StoreSettings> _settings;
    private readonly TimeProvider _time;
    private readonly ILogger<LocalStore> _logger;
    private readonly ConcurrentDictionary<string, Lazy<Space>> _spaces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Ns, string Key), Lazy<Task<LocalStoreEntry>>> _inflight = new();
    private readonly Meter _meter;
    private readonly Counter<long> _hits;
    private readonly Counter<long> _misses;
    private readonly Counter<long> _evictions;
    private readonly Counter<long> _archived;
    private readonly Counter<long> _unreadDeleted;
    private readonly Counter<long> _fetchSaved;
    private long _lastSweep;

    public LocalStore(string root, IOptionsMonitor<StoreSettings> settings, TimeProvider time, ILogger<LocalStore> logger)
    {
        Root = Path.GetFullPath(root);
        _settings = settings;
        _time = time;
        _logger = logger;
        _meter = new Meter(MeterName);
        _hits = _meter.CreateCounter<long>("antiphon.store.hits", description: "Store reads that found a live entry.");
        _misses = _meter.CreateCounter<long>("antiphon.store.misses", description: "Store reads that found none.");
        _evictions = _meter.CreateCounter<long>("antiphon.store.evictions", description: "Entries evicted by a byte cap.");
        _archived = _meter.CreateCounter<long>("antiphon.store.archived", description: "Expired entries moved to the archive.");
        _unreadDeleted = _meter.CreateCounter<long>("antiphon.store.unread_deleted", description: "Entries deleted after going unread.");
        _fetchSaved = _meter.CreateCounter<long>("antiphon.store.fetch_saved", unit: "ms",
            description: "The fetch time of the entries a hit served instead of fetching.");
        _meter.CreateObservableGauge("antiphon.store.bytes", () => Loaded().Select(space =>
            new Measurement<long>(space.Bytes, new KeyValuePair<string, object?>("namespace", space.Name))), unit: "By",
            description: "Bytes on disk per namespace.");
    }

    public string Root { get; }

    /// <summary>
    /// GitHub #323 follow-up: whether <see cref="Root"/> can be written: the directory is made and a probe file written and deleted.
    /// Null when it can; else why not (a read-only root file system or HOME, a path under a file, no permission).
    /// </summary>
    public string? RootProblem()
    {
        try
        {
            Directory.CreateDirectory(Root);
            var probe = Path.Combine(Root, $".write-probe-{Guid.NewGuid():N}.tmp");
            File.WriteAllBytes(probe, []);
            File.Delete(probe);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ex.Message;
        }
    }

    public async Task<LocalStoreEntry?> GetAsync(string ns, string key, CancellationToken ct, bool includeExpired = false)
    {
        var space = SpaceOf(ns);
        var now = Now();
        if (space.Entries.TryGetValue(key, out var meta) && (includeExpired || !Expired(meta, now))
            && await ReadAsync(space, meta, ct) is { } entry)
        {
            Hit(space, meta, now);
            return entry;
        }

        Miss(space);
        return null;
    }

    public async Task PutAsync(string ns, string key, byte[] value, LocalStorePut? options, CancellationToken ct) =>
        await WriteAsync(SpaceOf(ns), key, value, options ?? new LocalStorePut(), ct);

    public bool Touch(string ns, string key)
    {
        var space = SpaceOf(ns);
        if (!space.Entries.TryGetValue(key, out var meta))
            return false;
        MarkRead(meta, Now(), force: true);
        return true;
    }

    public bool Delete(string ns, string key)
    {
        var space = SpaceOf(ns);
        var removed = space.Entries.TryRemove(key, out _);
        return DeleteFile(PathOf(ns, key)) || removed;
    }

    public int DeletePrefix(string ns, string prefix)
    {
        var space = SpaceOf(ns);
        var count = 0;
        foreach (var key in space.Entries.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            if (Delete(ns, key))
                count++;
        return count;
    }

    /// <summary>Removes the whole namespace (its archive stays until pruned); how many entries it held.</summary>
    public int DeleteNamespace(string ns)
    {
        var space = SpaceOf(ns);
        var count = space.Entries.Count;
        space.Entries.Clear();
        var directory = Path.Combine(Root, ns);
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A file held by a concurrent write: the index is already empty, so what is left is never served; the next start indexes it
            // and the sweeper's rules apply to it.
            _logger.LogWarning(ex, "Could not remove every file of store namespace {Namespace}.", ns);
        }

        return count;
    }

    public IReadOnlyList<LocalStoreEntryInfo> Enumerate(string ns)
    {
        var space = SpaceOf(ns);
        return space.Entries.Values.Select(meta => Info(space.Name, meta)).OrderBy(info => info.Key, StringComparer.Ordinal).ToList();
    }

    public async Task<LocalStoreEntry> GetOrAddAsync(string ns, string key, Func<CancellationToken, Task<LocalStoreValue>> factory,
        CancellationToken ct)
    {
        var space = SpaceOf(ns);
        if (await LiveAsync(space, key, ct) is { } hit)
            return hit;
        var fetch = _inflight.GetOrAdd((ns, key), _ => new(() => FetchAsync(space, key, factory, ct)));
        return await fetch.Value.WaitAsync(ct);
    }

    public LocalStoreStats Stats()
    {
        LoadAll();
        var namespaces = Loaded().OrderBy(space => space.Name, StringComparer.Ordinal).Select(space => new LocalStoreNamespaceStats(
            space.Name, space.Entries.Count, space.Bytes, Interlocked.Read(ref space.Hits), Interlocked.Read(ref space.Misses),
            Interlocked.Read(ref space.Evictions), Interlocked.Read(ref space.Archived), Interlocked.Read(ref space.UnreadDeleted),
            Interlocked.Read(ref space.FetchMsSaved))).ToList();
        var last = Interlocked.Read(ref _lastSweep);
        return new(Root, namespaces.Sum(n => n.Bytes), _settings.CurrentValue.MaxBytes,
            last == 0 ? null : DateTimeOffset.FromUnixTimeMilliseconds(last), namespaces);
    }

    /// <summary>
    /// One sweep: entries unread for their namespace's <c>UnreadDeleteAfter</c> are deleted; expired ones are moved to
    /// <c>_archive/&lt;ns&gt;/&lt;yyyy-MM-dd&gt;/</c> (deleted when the retention is 0); each namespace, then the store, is cut to its
    /// byte cap by evicting the least recently read; archive days past their retention and stale temp files are removed.
    /// </summary>
    public LocalStoreSweep Sweep()
    {
        var settings = _settings.CurrentValue;
        var now = Now();
        var today = DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        LoadAll();
        int archived = 0, unread = 0, evicted = 0;
        foreach (var space in Loaded())
        {
            var options = settings.For(space.Name);
            var unreadMs = (long)options.UnreadDeleteAfterOrDefault.TotalMilliseconds;
            foreach (var meta in space.Entries.Values.ToList())
            {
                if (now - meta.LastRead >= unreadMs)
                {
                    if (!space.Entries.TryRemove(new KeyValuePair<string, Meta>(meta.Key, meta)))
                        continue;
                    DeleteFile(meta.Path);
                    unread++;
                    Interlocked.Increment(ref space.UnreadDeleted);
                    _unreadDeleted.Add(1, Tag(space));
                }
                else if (Expired(meta, now))
                {
                    if (!space.Entries.TryRemove(new KeyValuePair<string, Meta>(meta.Key, meta)))
                        continue;
                    Archive(space.Name, meta, today, options.ArchiveRetentionOrDefault);
                    archived++;
                    Interlocked.Increment(ref space.Archived);
                    _archived.Add(1, Tag(space));
                }
            }

            if (options.MaxBytes is { } cap)
                evicted += Evict([space], cap);
        }

        evicted += Evict(Loaded().ToList(), settings.MaxBytes);
        var pruned = PruneArchive(settings, now);
        CleanTemp(now);
        Interlocked.Exchange(ref _lastSweep, now);
        return new(archived, unread, evicted, pruned);
    }

    public void Dispose() => _meter.Dispose();

    private async Task<LocalStoreEntry?> LiveAsync(Space space, string key, CancellationToken ct)
    {
        var now = Now();
        if (!space.Entries.TryGetValue(key, out var meta) || Expired(meta, now) || await ReadAsync(space, meta, ct) is not { } entry)
            return null;
        Hit(space, meta, now);
        return entry;
    }

    private async Task<LocalStoreEntry> FetchAsync(Space space, string key, Func<CancellationToken, Task<LocalStoreValue>> factory,
        CancellationToken ct)
    {
        try
        {
            // A caller that missed just before another's write finds the entry here instead of fetching it again.
            if (await LiveAsync(space, key, ct) is { } written)
                return written;
            Miss(space);
            var start = Stopwatch.GetTimestamp();
            var value = await factory(ct);
            var fetchMs = (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return await WriteAsync(space, key, value.Value, new LocalStorePut(value.Ttl, value.Version, fetchMs), ct);
        }
        finally
        {
            _inflight.TryRemove((space.Name, key), out _);
        }
    }

    private async Task<LocalStoreEntry> WriteAsync(Space space, string key, byte[] value, LocalStorePut options, CancellationToken ct)
    {
        var now = Now();
        var ttl = options.Ttl ?? _settings.CurrentValue.For(space.Name).Ttl;
        var expires = ttl is { } t ? now + (long)t.TotalMilliseconds : 0;
        var digest = SHA256.HashData(value);
        var bytes = Encode(key, options.Version, value, digest, now, expires, options.FetchMs);
        var path = PathOf(space.Name, key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = Path.Combine(Root, TempDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
        await File.WriteAllBytesAsync(temp, bytes, ct);
        MoveReplace(temp, path);
        var meta = new Meta(key, path, Convert.ToHexStringLower(digest))
        {
            Created = now, LastRead = now, PersistedLastRead = now, Expires = expires, FetchMs = options.FetchMs,
            Version = options.Version, Bytes = bytes.Length,
        };
        space.Entries[key] = meta;
        return new LocalStoreEntry(Info(space.Name, meta), value);
    }

    private async Task<LocalStoreEntry?> ReadAsync(Space space, Meta meta, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            await using var stream = new FileStream(meta.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                4096, useAsync: true);
            bytes = new byte[stream.Length];
            await stream.ReadExactlyAsync(bytes, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            space.Entries.TryRemove(new KeyValuePair<string, Meta>(meta.Key, meta));
            return null;
        }

        try
        {
            using var reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8);
            var header = ReadHeader(reader);
            if (header.Key != meta.Key)
                return null;
            var payload = bytes.AsSpan((int)header.PayloadOffset, header.PayloadLength).ToArray();
            var value = (header.Flags & 1) != 0 ? Decompress(payload) : payload;
            if (!SHA256.HashData(value).AsSpan().SequenceEqual(header.Digest))
                throw new InvalidDataException("the payload does not match its hash");
            return new LocalStoreEntry(new LocalStoreEntryInfo(space.Name, header.Key, At(header.Created), At(Math.Max(header.LastRead, meta.LastRead)),
                header.Expires == 0 ? null : At(header.Expires), header.Version, bytes.Length, Convert.ToHexStringLower(header.Digest),
                header.FetchMs), value);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException)
        {
            _logger.LogWarning("Store entry {Path} ({Namespace}) is damaged ({Reason}); it is deleted and fetched again.", meta.Path,
                space.Name, ex.Message);
            space.Entries.TryRemove(new KeyValuePair<string, Meta>(meta.Key, meta));
            DeleteFile(meta.Path);
            return null;
        }
    }

    private void Hit(Space space, Meta meta, long now)
    {
        Interlocked.Increment(ref space.Hits);
        Interlocked.Add(ref space.FetchMsSaved, meta.FetchMs);
        _hits.Add(1, Tag(space));
        if (meta.FetchMs > 0)
            _fetchSaved.Add(meta.FetchMs, Tag(space));
        MarkRead(meta, now, force: false);
    }

    private void Miss(Space space)
    {
        Interlocked.Increment(ref space.Misses);
        _misses.Add(1, Tag(space));
    }

    private static void MarkRead(Meta meta, long now, bool force)
    {
        meta.LastRead = now;
        if (!force && now - meta.PersistedLastRead < PersistReadEveryMs)
            return;
        try
        {
            using var stream = new FileStream(meta.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> stamp = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(stamp, now);
            stream.Position = LastReadOffset;
            stream.Write(stamp);
            meta.PersistedLastRead = now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Moved or replaced meanwhile: the in-memory time stands, and the next read writes it.
        }
    }

    private int Evict(IReadOnlyList<Space> spaces, long cap)
    {
        var total = spaces.Sum(space => space.Bytes);
        if (total <= cap)
            return 0;
        var evicted = 0;
        foreach (var (space, meta) in spaces.SelectMany(space => space.Entries.Values.Select(meta => (space, meta)))
                     .OrderBy(pair => pair.meta.LastRead).ToList())
        {
            if (total <= cap)
                break;
            if (!space.Entries.TryRemove(new KeyValuePair<string, Meta>(meta.Key, meta)))
                continue;
            DeleteFile(meta.Path);
            total -= meta.Bytes;
            evicted++;
            Interlocked.Increment(ref space.Evictions);
            _evictions.Add(1, Tag(space));
        }

        return evicted;
    }

    private void Archive(string ns, Meta meta, string today, TimeSpan retention)
    {
        if (retention <= TimeSpan.Zero)
        {
            DeleteFile(meta.Path);
            return;
        }

        var target = Path.Combine(Root, ArchiveDirectory, ns, today, Path.GetFileName(meta.Path));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(meta.Path, target, overwrite: true);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
        }
        catch (IOException ex)
        {
            _logger.LogWarning(ex, "Could not archive store entry {Path}; it is deleted instead.", meta.Path);
            DeleteFile(meta.Path);
        }
    }

    private int PruneArchive(StoreSettings settings, long now)
    {
        var archive = Path.Combine(Root, ArchiveDirectory);
        if (!Directory.Exists(archive))
            return 0;
        var today = DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(now).UtcDateTime);
        var pruned = 0;
        foreach (var nsDirectory in Directory.EnumerateDirectories(archive))
        {
            var retention = settings.For(Path.GetFileName(nsDirectory)).ArchiveRetentionOrDefault;
            foreach (var day in Directory.EnumerateDirectories(nsDirectory))
            {
                if (!DateOnly.TryParseExact(Path.GetFileName(day), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                    || date.AddDays((int)Math.Ceiling(retention.TotalDays)) >= today)
                    continue;
                try
                {
                    Directory.Delete(day, recursive: true);
                    pruned++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not prune store archive day {Path}.", day);
                }
            }
        }

        return pruned;
    }

    private void CleanTemp(long now)
    {
        var temp = Path.Combine(Root, TempDirectory);
        if (!Directory.Exists(temp))
            return;
        foreach (var file in Directory.EnumerateFiles(temp))
            if (now - new DateTimeOffset(File.GetLastWriteTimeUtc(file)).ToUnixTimeMilliseconds() >= TempAgeMs)
                DeleteFile(file);
    }

    private Space SpaceOf(string ns)
    {
        if (!StoreSettings.IsNamespace(ns))
            throw new ArgumentException($"'{ns}' is not a store namespace (lower-case letters, digits and '-').", nameof(ns));
        return _spaces.GetOrAdd(ns, name => new Lazy<Space>(() => Load(name))).Value;
    }

    private IEnumerable<Space> Loaded() => _spaces.Values.Where(lazy => lazy.IsValueCreated).Select(lazy => lazy.Value);

    private void LoadAll()
    {
        if (!Directory.Exists(Root))
            return;
        foreach (var directory in Directory.EnumerateDirectories(Root))
            if (StoreSettings.IsNamespace(Path.GetFileName(directory)))
                SpaceOf(Path.GetFileName(directory));
    }

    private Space Load(string ns)
    {
        var space = new Space(ns);
        var directory = Path.Combine(Root, ns);
        if (!Directory.Exists(directory))
            return space;
        foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new BinaryReader(stream, Encoding.UTF8);
                var header = ReadHeader(reader);
                if (PathOf(ns, header.Key) != file)
                    throw new InvalidDataException("the file is not where its key puts it");
                space.Entries[header.Key] = new Meta(header.Key, file, Convert.ToHexStringLower(header.Digest))
                {
                    Created = header.Created, LastRead = header.LastRead, PersistedLastRead = header.LastRead, Expires = header.Expires,
                    FetchMs = header.FetchMs, Version = header.Version, Bytes = stream.Length,
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or ArgumentException)
            {
                _logger.LogWarning("Store file {Path} is not a readable entry ({Reason}); it is deleted.", file, ex.Message);
                DeleteFile(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not read store file {Path}; it is skipped.", file);
            }
        }

        return space;
    }

    private string PathOf(string ns, string key)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(Root, ns, hash[..2], hash);
    }

    private static byte[] Encode(string key, string? version, byte[] value, byte[] digest, long now, long expires, long fetchMs)
    {
        var payload = value;
        byte flags = 0;
        if (value.Length >= CompressFrom && Compress(value) is { } compressed && compressed.Length < value.Length)
        {
            payload = compressed;
            flags = 1;
        }

        using var buffer = new MemoryStream(payload.Length + key.Length + 128);
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write(flags);
            writer.Write(now);
            writer.Write(now);
            writer.Write(expires);
            writer.Write(fetchMs);
            writer.Write(key);
            writer.Write(version ?? "");
            writer.Write(digest);
            writer.Write(payload.Length);
            writer.Write(payload);
        }

        return buffer.ToArray();
    }

    private sealed record Header(byte Flags, long Created, long LastRead, long Expires, long FetchMs, string Key, string? Version,
        byte[] Digest, int PayloadLength, long PayloadOffset);

    private static Header ReadHeader(BinaryReader reader)
    {
        if (!reader.ReadBytes(Magic.Length).AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("no ALS1 header");
        var flags = reader.ReadByte();
        var created = reader.ReadInt64();
        var lastRead = reader.ReadInt64();
        var expires = reader.ReadInt64();
        var fetchMs = reader.ReadInt64();
        var key = reader.ReadString();
        var version = reader.ReadString();
        var digest = reader.ReadBytes(32);
        var length = reader.ReadInt32();
        if (digest.Length != 32 || length < 0 || reader.BaseStream.Position + length > reader.BaseStream.Length)
            throw new InvalidDataException("the header is cut short");
        return new(flags, created, lastRead, expires, fetchMs, key, version.Length == 0 ? null : version, digest, length,
            reader.BaseStream.Position);
    }

    private static byte[] Compress(byte[] value)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(output, CompressionLevel.Fastest, leaveOpen: true))
            brotli.Write(value);
        return output.ToArray();
    }

    private static byte[] Decompress(byte[] payload)
    {
        using var output = new MemoryStream();
        using (var brotli = new BrotliStream(new MemoryStream(payload), CompressionMode.Decompress))
            brotli.CopyTo(output);
        return output.ToArray();
    }

    private static void MoveReplace(string temp, string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (IOException) when (attempt < 5)
            {
                // Windows: a reader holding the old file without delete sharing; it lets go in a moment.
                Thread.Sleep(10 * attempt);
            }
            catch
            {
                DeleteFile(temp);
                throw;
            }
        }
    }

    private static bool DeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path))
                return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private long Now() => _time.GetUtcNow().ToUnixTimeMilliseconds();

    private static bool Expired(Meta meta, long now) => meta.Expires != 0 && meta.Expires <= now;

    private static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    private static KeyValuePair<string, object?> Tag(Space space) => new("namespace", space.Name);

    private static LocalStoreEntryInfo Info(string ns, Meta meta) => new(ns, meta.Key, At(meta.Created), At(meta.LastRead),
        meta.Expires == 0 ? null : At(meta.Expires), meta.Version, meta.Bytes, meta.Hash, meta.FetchMs);

    private sealed class Space(string name)
    {
        public readonly string Name = name;
        public readonly ConcurrentDictionary<string, Meta> Entries = new(StringComparer.Ordinal);
        public long Hits;
        public long Misses;
        public long Evictions;
        public long Archived;
        public long UnreadDeleted;
        public long FetchMsSaved;

        public long Bytes => Entries.Values.Sum(meta => meta.Bytes);
    }

    private sealed class Meta(string key, string path, string hash)
    {
        public string Key { get; } = key;
        public string Path { get; } = path;
        public string Hash { get; } = hash;
        public long Created { get; init; }
        public long LastRead { get; set; }
        public long PersistedLastRead { get; set; }
        public long Expires { get; init; }
        public long FetchMs { get; init; }
        public string? Version { get; init; }
        public long Bytes { get; init; }
    }
}
