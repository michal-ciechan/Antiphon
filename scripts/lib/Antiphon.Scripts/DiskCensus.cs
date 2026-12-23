#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Antiphon.Scripts
{
    internal enum DiskCensusKind
    {
        Absent,
        Directory,
        File,
        Symlink,
        Other,
    }

    internal sealed class DiskCensusNode
    {
        public DiskCensusNode(DiskCensusKind kind, int uid, DateTime lastWriteTimeUtc, string? symlinkTarget, long size = 0, ulong device = 0)
        {
            Kind = kind;
            Uid = uid;
            LastWriteTimeUtc = lastWriteTimeUtc;
            SymlinkTarget = symlinkTarget;
            Size = size;
            Device = device;
        }

        public DiskCensusKind Kind { get; }
        public long Size { get; }
        public ulong Device { get; }
        public ulong Inode { get; init; }
        public bool MountPoint { get; init; }
        public int Uid { get; }
        public DateTime LastWriteTimeUtc { get; }
        public string? SymlinkTarget { get; }

        // Either inventory suffices to establish a boundary, even on the same device.
        internal bool IsMount(string path, HashSet<string>? nested) => MountPoint || nested?.Contains(path) == true;
    }

    internal interface DiskCensusIo
    {
        DiskCensusNode Stat(string path);
        IEnumerable<string> ReadMountInfo();
        IEnumerable<string> ListChildren(string path);
    }

    internal sealed class DiskCensusObservation
    {
        public bool PathExisted { get; set; }
        public bool TimedOut { get; set; }
        public bool Cancelled { get; set; }
        public int ExitCode { get; set; }
        public string? Stdout { get; set; }
    }

    internal enum DiskCensusProbeClass
    {
        Clear,
        Holder,
        Unknown,
    }

    internal sealed class DiskCensusLimits
    {
        internal const int DefaultMaxDirectChildren = 10000;
        internal const int DefaultMaxWalkedEntries = 100000;
        internal const int DefaultMaxDepth = 16;
        internal const int DefaultMaxRaw = 100000;

        internal static DiskCensusLimits Production { get; } = new(DefaultMaxDirectChildren, DefaultMaxWalkedEntries, DefaultMaxDepth);

        internal DiskCensusLimits(int maxDirectChildren, int maxWalkedEntries, int maxDepth, int maxRaw = DefaultMaxRaw)
        {
            MaxDirectChildren = maxDirectChildren;
            MaxWalkedEntries = maxWalkedEntries;
            MaxDepth = maxDepth;
            MaxRaw = maxRaw;
        }

        internal int MaxDirectChildren { get; }
        internal int MaxWalkedEntries { get; }
        internal int MaxDepth { get; }
        internal int MaxRaw { get; }
    }

    internal sealed class DiskCensusResult
    {
        public DiskCensusResult(bool complete, IReadOnlyList<string> verdicts, IReadOnlyList<string> eligiblePaths)
        {
            Complete = complete;
            Verdicts = verdicts;
            EligiblePaths = eligiblePaths;
        }

        public bool Complete { get; }
        public IReadOnlyList<string> Verdicts { get; }
        public IReadOnlyList<string> EligiblePaths { get; }
    }

    /// <summary>
    /// Read-only classifier for direct evidence children and antiphon-* temp names.
    /// A symlink target recorded on a node is never opened.
    /// </summary>
    internal static class DiskCensus
    {
        internal const int MinAgeHours = 48;

        private static readonly string[] EvidenceNames =
        {
            "evidence", "review-evidence", "code-evidence", "merge-evidence", "test-evidence", "debug-evidence", "retained",
        };

        private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".gitmodules", ".gitconfig", "checkout", ".ssh", ".env", ".codex", ".claude", ".grok",
            "pgdata", "postgres", "docker", "volumes", "secrets", "credentials", "keyring", "auth.json",
            "state", "workspace-slots", "quarantine", "quarantines", "recovery", "recovery-records",
        };

        private static bool ProtectedName(string name) =>
            Protected.Contains(name) || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("quarantine-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("recovery-", StringComparison.OrdinalIgnoreCase);

        private static readonly Regex TaskLeaf = new(
            @"^(?:task-)?(?:[0-9a-f]{8}|[0-9a-f]{32}|[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\z",
            RegexOptions.CultureInvariant);

        private static readonly Regex HistoricalKeep = new(
            @"^antiphon-(?:waf|checkpoints-baseline|(?:(?:c2571-)?[0-9a-f]{8}\.|tests-bin\.|c2554-(?:r1-)?[0-9a-f]{8}-|task-[0-9a-f]{8}-rescue-)[A-Za-z0-9]{8})\z",
            RegexOptions.CultureInvariant);

        internal static bool SafeName(string name)
        {
            if (name is "" or "." or "..") return false;
            foreach (var c in name)
                if (c == '/' || char.IsControl(c)) return false;
            return true;
        }

        internal static bool Below(string path, string ancestor) =>
            path.Length > ancestor.Length && path.StartsWith(ancestor == "/" ? "/" : ancestor + "/", StringComparison.Ordinal);

        private static bool Overlaps(string left, string right) =>
            left == right || Below(left, right) || Below(right, left);

        internal static DiskCensusResult Classify(
            DiskCensusIo io,
            TimeProvider clock,
            Func<string, DiskCensusObservation> probe,
            int expectedUid,
            DiskCensusLimits limits,
            string root,
            string temp,
            IReadOnlyList<string> proofLines)
        {
            var proofs = new HashSet<string>(proofLines, StringComparer.Ordinal);
            var cutoff = clock.GetUtcNow().UtcDateTime.AddHours(-MinAgeHours);
            var verdicts = new List<string>();
            var eligible = new List<string>();
            var complete = true;
            long totalBytes = 0;

            void Incomplete(string population, string cause)
            {
                complete = false;
                verdicts.Add($"incomplete population={population} cause={cause}");
            }

            var directories = new Dictionary<string, DiskCensusNode>(StringComparer.Ordinal);
            HashSet<string>? nestedMounts = null;
            DiskCensusNode? DirectoryRoot(string path, out string mount)
            {
                mount = "/";
                if (!path.StartsWith('/') || path == "/") return null;
                DiskCensusNode? node = null;
                var current = "";
                foreach (var part in path[1..].Split('/'))
                {
                    if (!SafeName(part)) return null;
                    current = Join(current, part);
                    var parent = node;
                    if (!directories.TryGetValue(current, out node))
                    {
                        node = io.Stat(current);
                        directories.Add(current, node);
                    }
                    if (node.Kind != DiskCensusKind.Directory) return null;
                    if (node.MountPoint || (parent != null && node.Device != parent.Device)) mount = current;
                }
                return node;
            }

            try
            {
                if (Array.Exists(EvidenceNames, name => Overlaps(temp, Join(root, name))))
                    Incomplete("temp", "overlapping_populations");
                else if (DirectoryRoot(temp, out var tempMount) is not { Inode: > 0 } tempNode)
                    Incomplete("temp", "invalid_root");
                else if (DirectoryRoot(root, out var workMount) is not { } work)
                    Incomplete("work", "invalid_root");
                else MeasurePopulations(tempNode, tempMount, work, workMount);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
            {
                Incomplete("roots", ex.GetType().Name);
            }
            verdicts.Add($"total bytes={totalBytes} rawCap={limits.MaxRaw} matchingCap={limits.MaxDirectChildren} "
                + $"walkCap={limits.MaxWalkedEntries} depthCap={limits.MaxDepth}");
            return new DiskCensusResult(complete, verdicts, eligible);

            void MeasurePopulations(DiskCensusNode tempNode, string tempMount, DiskCensusNode work, string workMount)
            {
                // A bind of an ancestor can hide nesting even with distinct population inodes.
                var compareBackingPaths = work.Device == tempNode.Device && workMount != tempMount;
                var tempMapping = new DiskCensusMount(temp, tempMount, tempNode.Device);
                string? projectedTemp = null, projectedWork = null;
                if (tempMapping.IsExactMount || compareBackingPaths)
                {
                    var inventory = DiskCensusMount.Project(io.ReadMountInfo(), tempMapping, new(root, workMount, work.Device));
                    // Either inventory can identify an exact temp mount, even with no evidence directories.
                    if (inventory is not { } mappings || (tempMapping.IsExactMount && mappings.Temp == null))
                    {
                        Incomplete(temp, "mount");
                        return;
                    }
                    (projectedTemp, projectedWork, nestedMounts) = mappings;
                }

                var identities = new HashSet<(ulong Device, ulong Inode)> { (tempNode.Device, tempNode.Inode) };
                var evidence = new List<(string Path, bool ReportOnly)>();
                foreach (var name in EvidenceNames)
                {
                    var path = Join(root, name);
                    var node = io.Stat(path);
                    var mounted = node.IsMount(path, nestedMounts);
                    if (node.Kind == DiskCensusKind.Absent && !mounted) continue;
                    if (node.Kind != DiskCensusKind.Directory || node.Inode == 0)
                        Incomplete(path, "invalid_root");
                    else if (mounted || node.Device != work.Device)
                        Incomplete(path, "mount");
                    else if (!identities.Add((node.Device, node.Inode))
                        || (compareBackingPaths && (projectedTemp == null || projectedWork == null
                            || Overlaps(projectedTemp, Join(projectedWork, name)))))
                        Incomplete(path, "overlapping_populations");
                    else evidence.Add((path, name is "debug-evidence" or "retained"));
                }
                if (!complete) return;
                ConsiderPopulation(temp, tempNode.Device, isTemp: true, reportOnly: false);
                foreach (var entry in evidence)
                    ConsiderPopulation(entry.Path, work.Device, isTemp: false, reportOnly: entry.ReportOnly);
            }

            void ConsiderPopulation(string population, ulong device, bool isTemp, bool reportOnly)
            {
                int raw = 0, matching = 0, measured = 0, skipped = 0, incomplete = 0, unattributed = 0;
                long bytes = 0, irregularBytes = 0;
                try
                {
                    foreach (var name in io.ListChildren(population))
                    {
                        if (++raw > limits.MaxRaw)
                        {
                            Incomplete(population, $"raw count={raw} cap={limits.MaxRaw}");
                            break;
                        }
                        if (isTemp && !InTempPopulation(name)) continue;
                        if (++matching > limits.MaxDirectChildren)
                        {
                            Incomplete(population, $"matching count={matching} cap={limits.MaxDirectChildren}");
                            break;
                        }
                        if (!SafeName(name))
                        {
                            Incomplete(population, "unsafe_name");
                            incomplete++;
                            continue;
                        }

                        var path = Join(population, name);
                        if (isTemp && IsKeep(name) || ProtectedName(name))
                        {
                            skipped++;
                            verdicts.Add("keep " + path);
                            continue;
                        }
                        if (isTemp && !IsCandidate(name))
                        {
                            incomplete++;
                            verdicts.Add("unclassified " + path);
                            Incomplete(population, "unclassified");
                            continue;
                        }

                        var tree = new Tree(device, nestedMounts);
                        try
                        {
                            tree.Visit(io, path, 0, expectedUid, limits);
                            if (tree.Refusal != null) skipped++;
                            else measured++;
                            var reason = tree.Refusal ?? (reportOnly ? "report_only"
                                : tree.Newest == null || tree.Newest > cutoff ? "too_young"
                                : !proofs.Contains(path) ? "owner_unproven" : null);
                            if (reason == null)
                            {
                                switch (ClassifyProbe(probe(path)))
                                {
                                    case DiskCensusProbeClass.Unknown:
                                        Incomplete(population, "probe_unknown path=" + path);
                                        reason = "probe_unknown";
                                        break;
                                    case DiskCensusProbeClass.Holder:
                                        reason = "holder";
                                        break;
                                    default:
                                        eligible.Add(path);
                                        break;
                                }
                            }
                            var verdict = reason == null ? "eligible" : "refused:" + reason;
                            verdicts.Add($"{verdict} {path} bytes={tree.Bytes}");
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
                        {
                            incomplete++;
                            var cause = ex is WalkFailure ? ex.Message : ex.GetType().Name;
                            Incomplete(population, $"{cause} path={path}");
                        }

                        bytes = checked(bytes + tree.Bytes);
                        if (!isTemp && !TaskLeaf.IsMatch(name))
                        {
                            unattributed++;
                            irregularBytes = checked(irregularBytes + tree.Bytes);
                        }
                    }
                    totalBytes = checked(totalBytes + bytes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
                {
                    Incomplete(population, ex.GetType().Name);
                }
                verdicts.Add($"population={population} bytes={bytes} measured={measured} skipped={skipped} incomplete={incomplete} "
                    + $"unattributed={unattributed} unattributedBytes={irregularBytes} raw={raw} matching={matching} skippedContent=unmeasured");
            }
        }

        private sealed class WalkFailure(string cause) : IOException(cause);

        private sealed class Tree(ulong device, HashSet<string>? nestedMounts)
        {
            private int _walked;
            internal string? Refusal { get; private set; }
            internal DateTime? Newest { get; private set; }
            internal long Bytes { get; private set; }

            internal void Visit(DiskCensusIo io, string path, int depth, int expectedUid, DiskCensusLimits limits, string? name = null)
            {
                if (++_walked > limits.MaxWalkedEntries)
                    throw new WalkFailure($"walk count={_walked} cap={limits.MaxWalkedEntries}");
                if (depth > limits.MaxDepth)
                    throw new WalkFailure($"depth count={depth} cap={limits.MaxDepth}");
                if (name != null && ProtectedName(name))
                {
                    Refusal ??= "protected";
                    return;
                }
                var node = io.Stat(path);
                if (node.Kind == DiskCensusKind.Absent) throw new WalkFailure("missing_entry");
                if (node.Kind == DiskCensusKind.Symlink) Refusal ??= "symlink";
                else if (node.Device != device || node.IsMount(path, nestedMounts)) Refusal ??= "mount";
                else if (node.Uid != expectedUid) Refusal ??= "wrong_uid";
                else if (node.Kind == DiskCensusKind.File)
                {
                    if (node.Size < 0) throw new WalkFailure("invalid_length");
                    Bytes = checked(Bytes + node.Size);
                    if (Newest == null || node.LastWriteTimeUtc > Newest) Newest = node.LastWriteTimeUtc;
                    if (depth == 0) Refusal = "not_directory";
                }
                else if (node.Kind != DiskCensusKind.Directory) Refusal ??= "not_directory";
                else
                {
                    foreach (var child in io.ListChildren(path))
                    {
                        if (!SafeName(child)) throw new WalkFailure("unsafe_name");
                        Visit(io, Join(path, child), depth + 1, expectedUid, limits, child);
                    }
                }
            }
        }

        internal static DiskCensusProbeClass ClassifyProbe(DiskCensusObservation observation)
        {
            if (observation is null || !observation.PathExisted || observation.TimedOut || observation.Cancelled || observation.ExitCode != 0)
                return DiskCensusProbeClass.Unknown;
            var holders = 0;
            foreach (var line in ProbeLines(observation.Stdout))
            {
                if (!IsHolderLine(line))
                    return DiskCensusProbeClass.Unknown;
                holders++;
            }
            return holders == 0 ? DiskCensusProbeClass.Clear : DiskCensusProbeClass.Holder;
        }

        private static string Join(string parent, string name) => parent == "/" ? "/" + name : parent + "/" + name;

        private static bool InTempPopulation(string name) =>
            name.StartsWith("antiphon-", StringComparison.Ordinal);

        private static bool IsKeep(string name)
        {
            if (HistoricalKeep.IsMatch(name)) return true;
            if (name.StartsWith("antiphon-pwsh-cache-", StringComparison.Ordinal)) return true;
            if (name.StartsWith("antiphon-checkpoint-libgit2-noconfig-", StringComparison.Ordinal)) return true;
            if (string.Equals(name, "antiphon-git-config-probe", StringComparison.Ordinal)) return true;
            if (string.Equals(name, "antiphon-libgit2-noconfig", StringComparison.Ordinal)) return true;
            if (string.Equals(name, "antiphon-pty-hosts", StringComparison.Ordinal)) return true;
            if (name.StartsWith("antiphon-pty-", StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool IsCandidate(string name)
        {
            const string prefix = "antiphon-";
            if (name.Length < prefix.Length + 9 || !name.StartsWith(prefix, StringComparison.Ordinal))
                return false;
            for (var index = 0; index < 8; index++)
            {
                if (!Uri.IsHexDigit(name[prefix.Length + index]))
                    return false;
            }
            return name[prefix.Length + 8] == '-';
        }

        private static IEnumerable<string> ProbeLines(string? stdout)
        {
            if (string.IsNullOrEmpty(stdout))
                yield break;
            foreach (var line in stdout.Split('\n'))
            {
                if (line.Length == 0)
                    continue;
                var text = line[line.Length - 1] == '\r' ? line[..^1] : line;
                if (text.Length != 0)
                    yield return text;
            }
        }

        private static bool IsHolderLine(string line)
        {
            var parts = line.Split(' ');
            if (parts.Length != 2 || (parts[1] != "c" && parts[1] != "f"))
                return false;
            return int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pid) && pid > 0;
        }
    }
}
