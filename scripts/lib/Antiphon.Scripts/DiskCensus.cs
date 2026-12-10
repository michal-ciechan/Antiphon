#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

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
        public DiskCensusNode(DiskCensusKind kind, int uid, DateTime lastWriteTimeUtc, string? symlinkTarget)
        {
            Kind = kind;
            Uid = uid;
            LastWriteTimeUtc = lastWriteTimeUtc;
            SymlinkTarget = symlinkTarget;
        }

        public DiskCensusKind Kind { get; }
        public int Uid { get; }
        public DateTime LastWriteTimeUtc { get; }
        public string? SymlinkTarget { get; }
    }

    internal interface DiskCensusIo
    {
        DiskCensusNode Stat(string path);
        IReadOnlyList<string> ListChildren(string path);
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
        internal const int DefaultMaxDepth = 8;

        internal static DiskCensusLimits Production { get; } = new(DefaultMaxDirectChildren, DefaultMaxWalkedEntries, DefaultMaxDepth);

        internal DiskCensusLimits(int maxDirectChildren, int maxWalkedEntries, int maxDepth)
        {
            MaxDirectChildren = maxDirectChildren;
            MaxWalkedEntries = maxWalkedEntries;
            MaxDepth = maxDepth;
        }

        internal int MaxDirectChildren { get; }
        internal int MaxWalkedEntries { get; }
        internal int MaxDepth { get; }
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
            "evidence", "review-evidence", "code-evidence", "merge-evidence", "test-evidence",
        };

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
            var incomplete = false;
            var unknown = false;
            var unclassified = false;
            var verdicts = new List<string>();
            var eligible = new List<string>();

            void MarkIncomplete() => incomplete = true;

            ConsiderPopulation(temp, evidence: false);
            foreach (var name in EvidenceNames)
                ConsiderPopulation(Join(root, name), evidence: true);

            var complete = !incomplete && !unknown && !unclassified;
            return new DiskCensusResult(complete, verdicts, eligible);

            void ConsiderPopulation(string population, bool evidence)
            {
                DiskCensusNode? rootNode = null;
                if (evidence)
                {
                    try
                    {
                        rootNode = io.Stat(population);
                    }
                    catch (IOException)
                    {
                        MarkIncomplete();
                        return;
                    }
                    if (rootNode.Kind != DiskCensusKind.Directory)
                        return;
                }

                IReadOnlyList<string> children;
                try
                {
                    children = io.ListChildren(population);
                }
                catch (IOException)
                {
                    MarkIncomplete();
                    return;
                }
                if (children.Count > limits.MaxDirectChildren)
                    MarkIncomplete();
                foreach (var name in children)
                {
                    if (!evidence && !InTempPopulation(name))
                        continue;
                    var path = Join(population, name);
                    if (!evidence && IsKeep(name))
                    {
                        verdicts.Add("keep " + path);
                        continue;
                    }
                    if (!evidence && !IsCandidate(name))
                    {
                        verdicts.Add("unclassified " + path);
                        unclassified = true;
                        continue;
                    }
                    ClassifyCandidate(path, evidence);
                }
            }

            void ClassifyCandidate(string path, bool evidence)
            {
                try
                {
                    var walked = 0;
                    DateTime? newest = null;
                    var sawSymlink = false;

                    void Visit(string current, int depth)
                    {
                        walked++;
                        if (walked > limits.MaxWalkedEntries)
                        {
                            MarkIncomplete();
                            return;
                        }
                        if (depth > limits.MaxDepth)
                        {
                            MarkIncomplete();
                            return;
                        }
                        var node = io.Stat(current);
                        if (node.Kind == DiskCensusKind.Symlink)
                        {
                            sawSymlink = true;
                            return;
                        }
                        if (node.Kind == DiskCensusKind.File)
                        {
                            if (newest is null || node.LastWriteTimeUtc > newest.Value)
                                newest = node.LastWriteTimeUtc;
                            return;
                        }
                        if (node.Kind != DiskCensusKind.Directory)
                            return;
                        foreach (var child in io.ListChildren(current))
                            Visit(Join(current, child), depth + 1);
                    }

                    walked++;
                    if (walked > limits.MaxWalkedEntries)
                    {
                        MarkIncomplete();
                        return;
                    }
                    var candidate = io.Stat(path);
                    if (candidate.Kind == DiskCensusKind.Symlink)
                    {
                        verdicts.Add("refused:symlink " + path);
                        return;
                    }
                    if (candidate.Kind != DiskCensusKind.Directory)
                    {
                        verdicts.Add("refused:not_directory " + path);
                        return;
                    }
                    if (candidate.Uid != expectedUid)
                    {
                        verdicts.Add("refused:wrong_uid " + path);
                        return;
                    }
                    foreach (var child in io.ListChildren(path))
                        Visit(Join(path, child), 1);

                    if (sawSymlink)
                    {
                        verdicts.Add("refused:symlink " + path);
                        return;
                    }
                    var cutoff = clock.GetUtcNow() - TimeSpan.FromHours(MinAgeHours);
                    if (newest is null)
                    {
                        verdicts.Add("refused:too_young " + path);
                        return;
                    }
                    var newestOffset = new DateTimeOffset(DateTime.SpecifyKind(newest.Value, DateTimeKind.Utc));
                    if (newestOffset > cutoff)
                    {
                        verdicts.Add("refused:too_young " + path);
                        return;
                    }
                    if (evidence && !HasExactProof(path, proofLines))
                    {
                        verdicts.Add("refused:owner_unproven " + path);
                        return;
                    }
                    switch (ClassifyProbe(probe(path)))
                    {
                        case DiskCensusProbeClass.Unknown:
                            unknown = true;
                            return;
                        case DiskCensusProbeClass.Holder:
                            verdicts.Add("refused:holder " + path);
                            return;
                        default:
                            verdicts.Add("eligible " + path);
                            eligible.Add(path);
                            return;
                    }
                }
                catch (IOException)
                {
                    MarkIncomplete();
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

        private static string Join(string parent, string name) => parent + "/" + name;

        private static bool InTempPopulation(string name) =>
            name.StartsWith("antiphon-", StringComparison.Ordinal);

        private static bool IsKeep(string name)
        {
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

        private static bool HasExactProof(string path, IReadOnlyList<string> proofLines)
        {
            if (proofLines is null)
                return false;
            for (var index = 0; index < proofLines.Count; index++)
            {
                if (string.Equals(proofLines[index], path, StringComparison.Ordinal))
                    return true;
            }
            return false;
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
