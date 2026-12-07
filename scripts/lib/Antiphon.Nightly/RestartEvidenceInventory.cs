// A restart decision is made against a snapshot of the run and its bound timing sibling.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;

namespace Antiphon.Nightly
{
    internal sealed class RestartEvidenceInventory
    {
        private sealed record FileStamp(string Identity, long Length, DateTime WriteTime);
        private sealed record Entry(string Name, string Path, FileStamp Stamp, string Digest);
        private static readonly IFileSystem Filesystem = new FileSystem();

        private readonly Dictionary<string, DateTime> _directories = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Entry> _entries;
        private readonly HistoryLinkCache _links;
        private readonly bool _force;

        public HistoryWalkFile[] Files { get; }
        public string Digest { get; }
        public bool Complete { get; }
        public DateTime NewestWrite { get; }

        public RestartEvidenceInventory(string root, string timing, HistoryLinkCache links, bool force, Action<string> afterVisit = null)
        {
            _links = links;
            _force = force;
            var walk = links.Walk(timing == null ? new[] { root } : new[] { root, timing }, force, afterVisit,
                directory => _directories.Add(directory, DirectoryStamp(directory)));
            if (walk.Refusal != null) throw new NightlyRefusal(walk.Refusal);
            Files = walk.Files;
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var file in Files.Where(Include))
            {
                var inRun = StoppedSeedFiles.UnderRoot(file.FullName, root);
                var relative = Path.GetRelativePath(inRun ? root : timing, file.FullName).Replace(Path.DirectorySeparatorChar, '/');
                var entry = Read((inRun ? "run/" : "timing/") + relative, file.FullName);
                _entries.Add(file.FullName, entry);
            }
            Complete = _entries.Values.All(entry => entry.Digest != null);
            Digest = Hash(_entries.Values);
            NewestWrite = _entries.Values.Where(entry => entry.Stamp != null)
                .Select(entry => entry.Stamp.WriteTime).DefaultIfEmpty(DateTime.MinValue).Max();
        }

        // Reports, manifests, receipt inventories, journal records and the receipt's execution diagnostic.
        private static bool Include(HistoryWalkFile file) =>
            file.Extension.Equals(".trx", StringComparison.OrdinalIgnoreCase)
            || file.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || file.Extension.Equals(".diag", StringComparison.OrdinalIgnoreCase);

        private Entry Read(string name, string path)
        {
            FileStamp before = null;
            try
            {
                before = Stamp(path);
                var digest = StoppedSeedFiles.Sha(path);
                if (Stamp(path) != before) throw new NightlyRefusal("seed-evidence-inventory-changed");
                return new Entry(name, path, before, digest);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return new Entry(name, path, before, null);
            }
        }

        private FileStamp Stamp(string path)
        {
            StoppedSeedFiles.NoLink(_links, path, _force);
            var identity = RcQualificationRecords.PathStamp(Filesystem, path);
            var file = new FileInfo(path);
            return new FileStamp(identity, file.Length, file.LastWriteTimeUtc);
        }

        private DateTime DirectoryStamp(string path)
        {
            var check = _links.Check(path, _force);
            if (check.Refusal != null) throw new NightlyRefusal(check.Refusal);
            if (!check.Leaf.Directory) throw new IOException("evidence-directory-missing");
            return Directory.GetLastWriteTimeUtc(path);
        }

        // A directory is stamped before it is visited, so an addition behind the walker is visible even
        // when the added name made neither inventory. Also recheck files already hashed by the final walk.
        public bool StillCurrent()
        {
            try
            {
                return _directories.All(entry => DirectoryStamp(entry.Key) == entry.Value)
                    && _entries.Values.Where(entry => entry.Digest != null).All(entry => Stamp(entry.Path) == entry.Stamp);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return false; }
        }

        public string InputDigest(string path) => _entries.TryGetValue(path, out var entry) ? entry.Digest : null;

        public (string Shared, Dictionary<string, string> Chunks) Divide(IEnumerable<string> stems)
        {
            var chunks = stems.Distinct(StringComparer.Ordinal).ToDictionary(stem => stem, _ => new List<Entry>(), StringComparer.Ordinal);
            var shared = new List<Entry>();
            foreach (var entry in _entries.Values)
            {
                var leaf = Path.GetFileName(entry.Path);
                var stem = leaf.EndsWith(".trx", StringComparison.Ordinal) ? leaf[..^4]
                    : leaf.EndsWith(".timing.json", StringComparison.Ordinal) ? leaf[..^12] : "";
                if (chunks.TryGetValue(stem, out var group)) group.Add(entry);
                else shared.Add(entry);
            }
            return (Hash(shared), chunks.ToDictionary(pair => pair.Key, pair => Hash(pair.Value), StringComparer.Ordinal));
        }

        private static string Hash(IEnumerable<Entry> entries) =>
            TestPhaseRecords.Sha256Text(JsonSerializer.Serialize(entries.OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .Select(entry => new { entry.Name, Length = entry.Stamp?.Length, WriteTicks = entry.Stamp?.WriteTime.Ticks, entry.Digest })));
    }
}
