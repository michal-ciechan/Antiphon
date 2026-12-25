// Release tags, candidate ids and remote refs of the release gate (moved from release-gate.ps1). D-4 and D-8, re-spelt
// as semantic versions on 2026-12-01: release tags are vMAJOR.YYYYMMDD.PATCH - MAJOR read from version.json at the
// candidate SHA and bumped only on demand, MINOR the UTC cut date, PATCH a counter per MAJOR and date from 0 - and
// pre-releases add -rc.K. A two-part tag (vMAJOR.YYYYMMDD) is never produced and never accepted.
// Legacy CalVer tags vYYYY.MM.DD.N[-rc.K] still parse (Major 0, Legacy) and order before every semantic version. The credit
// verdict and the candidate ref are ReleaseGateCredit; the remote reads that use these are ReleaseGateRemote, the
// publication journal ReleaseGateJournal (unit 12 of 2026-11-22-remaining-ps1-to-csharp.md: the records are typed, no
// PowerShell objects). Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>
    /// A parsed release tag (Test-ReleaseGateTag). A refused tag has Ok false and Reason empty-tag, tag-shape or tag-date
    /// (Prerelease and Rc as far as they were read); an accepted one carries the Major, the UTC Date (MINOR), the
    /// Sequence (PATCH) and, for a pre-release, Rc K. A legacy CalVer tag has Major 0 and Legacy true.
    /// </summary>
    public sealed class ReleaseGateTag
    {
        /// <summary>The tag is vMAJOR.YYYYMMDD.PATCH[-rc.K], or legacy vYYYY.MM.DD.N[-rc.K], with a real date.</summary>
        public bool Ok { get; init; }

        /// <summary>MAJOR (positive); 0 for a legacy CalVer tag.</summary>
        public int Major { get; init; }

        /// <summary>The tag is spelt vYYYY.MM.DD.N[-rc.K] (cut before 2026-12-01).</summary>
        public bool Legacy { get; init; }

        /// <summary>Why a tag was refused; empty when Ok.</summary>
        public string Reason { get; init; } = "";

        /// <summary>The tag's day (MINOR), midnight UTC.</summary>
        public DateTime Date { get; init; }

        /// <summary>PATCH: the counter per major and day from 0 (a legacy tag's daily sequence N, from 1).</summary>
        public int Sequence { get; init; }

        /// <summary>The tag text as given.</summary>
        public string Tag { get; init; } = "";

        /// <summary>The tag carries -rc.K.</summary>
        public bool Prerelease { get; init; }

        /// <summary>K of a pre-release tag; 0 otherwise.</summary>
        public int Rc { get; init; }
    }

    /// <summary>One remote ref read (ConvertFrom-ReleaseGateRemoteRef): Status Found, Absent or Failed, and the SHA when Found.</summary>
    public sealed record ReleaseGateRef(string Status, string Sha)
    {
        /// <summary>The ref exists and names exactly one full SHA.</summary>
        public const string Found = "Found";

        /// <summary>The query succeeded and named no such ref.</summary>
        public const string Absent = "Absent";

        /// <summary>The query failed, or its answer was ambiguous or unusable. Never treated as absent.</summary>
        public const string Failed = "Failed";
    }

    /// <summary>A pre-release allocation (Get-ReleaseGatePreReleaseAllocation): PATCH (the daily sequence N) and the rc number K.</summary>
    public sealed record ReleaseGateAllocation(int Sequence, int Rc);

    public static class ReleaseGateTags
    {
        /// <summary>
        /// The repository-root file that names the MAJOR new tags are cut under, {"major": N}. The publisher reads it at the
        /// candidate SHA (never the working tree). A bump is a one-line commit made with that major's release note
        /// (docs/release-gates.md, Major versions and upgrades); nothing derives or bumps it automatically.
        /// </summary>
        public const string VersionFilePath = "version.json";

        // PowerShell -match: case-insensitive. At most nine digits per number, so every accepted number fits an int.
        private static readonly Regex TagPattern = new Regex(@"^v(?<major>[1-9]\d{0,8})\.(?<y>\d{4})(?<m>\d{2})(?<d>\d{2})\.(?<n>0|[1-9]\d{0,8})(?:-rc\.(?<k>[1-9]\d{0,8}))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex LegacyTagPattern = new Regex(@"^v(?<y>\d{4})\.(?<m>\d{2})\.(?<d>\d{2})\.(?<n>[1-9]\d{0,8})(?:-rc\.(?<k>[1-9]\d{0,8}))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // PowerShell -cmatch: case-sensitive.
        private static readonly Regex LongLivedCandidateIdPattern = new Regex(@"^rc-\d{4}-\d{2}-\d{2}(?:\.[1-9][0-9]*)?-[0-9a-f]{12}$", RegexOptions.CultureInvariant);
        private static readonly Regex Whitespace = new Regex(@"\s+", RegexOptions.CultureInvariant);

        /// <summary>Test-ReleaseGateTag: the tag parsed, or refused (empty-tag, tag-shape, tag-date).</summary>
        public static ReleaseGateTag Tag(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return new ReleaseGateTag { Reason = "empty-tag" };
            var m = TagPattern.Match(tag);
            var legacy = false;
            if (!m.Success)
            {
                m = LegacyTagPattern.Match(tag);
                if (!m.Success) return new ReleaseGateTag { Reason = "tag-shape" };
                legacy = true;
            }
            var major = legacy ? 0 : int.Parse(m.Groups["major"].Value, CultureInfo.InvariantCulture);
            var y = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
            var mo = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
            var d = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
            var n = int.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            var k = 0;
            var prerelease = false;
            if (m.Groups["k"].Success && !string.IsNullOrWhiteSpace(m.Groups["k"].Value))
            {
                k = int.Parse(m.Groups["k"].Value, CultureInfo.InvariantCulture);
                prerelease = true;
            }
            if (mo < 1 || mo > 12 || d < 1 || d > 31) return new ReleaseGateTag { Reason = "tag-date", Prerelease = prerelease, Rc = k };
            DateTime date;
            try { date = new DateTime(y, mo, d, 0, 0, 0, DateTimeKind.Utc); }
            catch (ArgumentOutOfRangeException) { return new ReleaseGateTag { Reason = "tag-date", Prerelease = prerelease, Rc = k }; }
            return new ReleaseGateTag { Ok = true, Major = major, Legacy = legacy, Date = date, Sequence = n, Tag = tag, Prerelease = prerelease, Rc = k };
        }

        /// <summary>New-ReleaseGateTag (D-8): vMAJOR.YYYYMMDD.PATCH from a positive major, the UTC cut date and PATCH 0 or more.</summary>
        public static string NewTag(int major, DateTime cutUtc, int sequence)
        {
            if (major < 1) throw new NightlyRefusal("release major must be positive, got " + major.ToString(CultureInfo.InvariantCulture));
            if (sequence < 0) throw new NightlyRefusal("release patch must not be negative, got " + sequence.ToString(CultureInfo.InvariantCulture));
            var u = cutUtc.ToUniversalTime();
            return string.Format(CultureInfo.InvariantCulture, "v{0}.{1:0000}{2:00}{3:00}.{4}", major, u.Year, u.Month, u.Day, sequence);
        }

        /// <summary>
        /// The final tag a parsed tag promotes to (or is): the same major, day and PATCH without -rc.K. A legacy tag keeps
        /// the legacy spelling vYYYY.MM.DD.N. Empty for a refused tag.
        /// </summary>
        public static string FinalTag(ReleaseGateTag parsed)
        {
            if (parsed == null || !parsed.Ok) return "";
            if (!parsed.Legacy) return NewTag(parsed.Major, parsed.Date, parsed.Sequence);
            var u = parsed.Date.ToUniversalTime();
            return string.Format(CultureInfo.InvariantCulture, "v{0:0000}.{1:00}.{2:00}.{3}", u.Year, u.Month, u.Day, parsed.Sequence);
        }

        /// <summary>
        /// SemVer precedence of two accepted tags: MAJOR, then MINOR (the day), then PATCH, then a pre-release before its
        /// final, then rc K numerically. A legacy tag is major 0, so it orders before every semantic version.
        /// </summary>
        public static int Compare(ReleaseGateTag a, ReleaseGateTag b)
        {
            if (a == null || !a.Ok || b == null || !b.Ok) throw new ArgumentException("only accepted release tags are ordered");
            var c = a.Major.CompareTo(b.Major);
            if (c == 0) c = a.Date.CompareTo(b.Date);
            if (c == 0) c = a.Sequence.CompareTo(b.Sequence);
            if (c == 0) c = (a.Prerelease ? 0 : 1).CompareTo(b.Prerelease ? 0 : 1);
            if (c == 0 && a.Prerelease) c = a.Rc.CompareTo(b.Rc);
            return c;
        }

        /// <summary>New-ReleaseGatePreReleaseTag (D-4): vMAJOR.YYYYMMDD.PATCH-rc.K, K a positive integer.</summary>
        public static string NewPreReleaseTag(int major, DateTime cutUtc, int sequence, int rc)
        {
            if (rc < 1) throw new NightlyRefusal("release rc number must be positive, got " + rc.ToString(CultureInfo.InvariantCulture));
            return NewTag(major, cutUtc, sequence) + "-rc." + rc.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// The MAJOR in a version.json body: exactly one property "major" holding an integer from 1 to 999999999. Anything
        /// else (not JSON, not an object, another or a misspelt key, a string, a fraction, zero) refuses version-file-malformed.
        /// </summary>
        public static int ParseVersionFile(string text)
        {
            const string malformed = "version-file-malformed";
            try
            {
                using var document = JsonDocument.Parse(text ?? "");
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) throw new NightlyRefusal(malformed);
                var count = 0;
                var major = 0;
                foreach (var property in root.EnumerateObject())
                {
                    count++;
                    if (!string.Equals(property.Name, "major", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.Number
                        || !property.Value.TryGetInt32(out major)) throw new NightlyRefusal(malformed);
                }
                if (count != 1 || major < 1 || major > 999999999) throw new NightlyRefusal(malformed);
                return major;
            }
            catch (JsonException)
            {
                throw new NightlyRefusal(malformed);
            }
        }

        /// <summary>
        /// The MAJOR at the candidate: version.json read from the commit sha in the checkout through git (cat-file, never
        /// the working tree). A sha that is not a full SHA, or a commit without the file, refuses version-file-missing; an
        /// unparsable body refuses version-file-malformed. Fail closed: there is no default major.
        /// </summary>
        public static int MajorAt(string checkout, string sha)
        {
            if (!ReleaseGateCredit.FullSha(sha)) throw new NightlyRefusal("version-file-missing");
            var run = ReleaseAuthority.Git(checkout, "cat-file", "blob", sha + ":" + VersionFilePath);
            if (run.ExitCode != 0) throw new NightlyRefusal("version-file-missing");
            return ParseVersionFile(Encoding.UTF8.GetString(run.Bytes ?? new byte[0]).TrimStart('\uFEFF'));
        }

        /// <summary>The canonical spelling of a parsed tag: its FinalTag, plus -rc.K for a pre-release.</summary>
        public static string Canonical(ReleaseGateTag parsed)
        {
            if (parsed == null || !parsed.Ok) return "";
            var canonical = FinalTag(parsed);
            return parsed.Prerelease ? canonical + "-rc." + parsed.Rc.ToString(CultureInfo.InvariantCulture) : canonical;
        }

        /// <summary>Test-ReleaseGateLongLivedCandidateId: rc-YYYY-MM-DD- or rc-YYYY-MM-DD.N- (N positive, no leading zero) plus 12 lower-case hex digits.</summary>
        public static bool LongLivedCandidateId(string candidateId) =>
            !string.IsNullOrWhiteSpace(candidateId) && LongLivedCandidateIdPattern.IsMatch(candidateId);

        /// <summary>
        /// ConvertFrom-ReleaseGateRemoteRef: Status and SHA from an ls-remote result. Patterns can match suffixes, so only
        /// the complete second field is identity (ordinal). A failed query or an unusable matching record is Failed, never
        /// Absent; two matching records are Failed; a malformed record that names the ref alone is Failed.
        /// </summary>
        public static ReleaseGateRef RemoteRef(NightlyGitResult result, string reference)
        {
            var failed = new ReleaseGateRef(ReleaseGateRef.Failed, "");
            if (result == null || result.ExitCode != 0) return failed;
            var matches = new List<string>();
            foreach (var line in (result.Output ?? "").Split('\n'))
            {
                var trimmed = line.Trim();
                var fields = Whitespace.Split(trimmed);
                if (fields.Length < 2)
                {
                    if (string.Equals(trimmed, reference ?? "", StringComparison.Ordinal)) return failed;
                    continue;
                }
                if (!string.Equals(fields[1], reference ?? "", StringComparison.Ordinal)) continue;
                if (fields.Length != 2 || !ReleaseGateCredit.FullSha(fields[0])) return failed;
                matches.Add(fields[0]);
            }
            if (matches.Count > 1) return failed;
            if (matches.Count == 0) return new ReleaseGateRef(ReleaseGateRef.Absent, "");
            return new ReleaseGateRef(ReleaseGateRef.Found, matches[0]);
        }

        /// <summary>
        /// Get-ReleaseGatePreReleaseAllocation (D-4): one open N (PATCH) per major and UTC day. The next new SHA takes the
        /// next K of the highest open N. A final tag, or a reservation whose finalTag names that N, closes it; the next
        /// pre-release then takes the next free N at K=1. A new UTC day starts at N=0. Only tags of this major occupy
        /// numbers; a legacy tag on the same day occupies none. occupancy is the journal's (tag, finalTag) pairs and the
        /// remote tags (with no finalTag), in that order.
        /// </summary>
        public static ReleaseGateAllocation Allocation(IEnumerable<(string Tag, string FinalTag)> occupancy, DateTime cutUtc, int major)
        {
            if (major < 1) throw new NightlyRefusal("release major must be positive, got " + major.ToString(CultureInfo.InvariantCulture));
            var day = cutUtc.ToUniversalTime().ToString("yyyy.MM.dd", CultureInfo.InvariantCulture);
            var closed = new List<int>();
            var used = new List<int>();
            var openN = new List<int>();
            var openK = new List<int>();
            foreach (var (tag, finalTag) in occupancy ?? Array.Empty<(string, string)>())
            {
                var parsed = Tag(tag);
                if (parsed.Ok && SameLine(parsed, major, day))
                {
                    if (!used.Contains(parsed.Sequence)) used.Add(parsed.Sequence);
                    if (parsed.Prerelease)
                    {
                        openN.Add(parsed.Sequence);
                        openK.Add(parsed.Rc);
                    }
                    else if (!closed.Contains(parsed.Sequence)) closed.Add(parsed.Sequence);
                }
                if (string.IsNullOrWhiteSpace(finalTag)) continue;
                var finalParsed = Tag(finalTag);
                if (finalParsed.Ok && !finalParsed.Prerelease && SameLine(finalParsed, major, day))
                {
                    if (!closed.Contains(finalParsed.Sequence)) closed.Add(finalParsed.Sequence);
                    if (!used.Contains(finalParsed.Sequence)) used.Add(finalParsed.Sequence);
                }
            }
            var bestN = -1;
            var bestK = 0;
            for (var i = 0; i < openN.Count; i++)
            {
                if (closed.Contains(openN[i])) continue;
                if (openN[i] > bestN || (openN[i] == bestN && openK[i] > bestK))
                {
                    bestN = openN[i];
                    bestK = openK[i];
                }
            }
            if (bestN >= 0) return new ReleaseGateAllocation(bestN, bestK + 1);
            var next = 0;
            while (used.Contains(next) || closed.Contains(next)) next++;
            return new ReleaseGateAllocation(next, 1);
        }

        /// <summary>The tag numbers PATCH on the same version line: the same non-legacy major and the same UTC day.</summary>
        internal static bool SameLine(ReleaseGateTag parsed, int major, string day) =>
            !parsed.Legacy && parsed.Major == major && parsed.Date.ToUniversalTime().ToString("yyyy.MM.dd", CultureInfo.InvariantCulture) == day;
    }
}
