// Shared by the release gate and server startup. Both use the same tag grammar and precedence.
#nullable disable
using System;
using System.Globalization;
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

        // PowerShell -match: case-insensitive. At most nine digits per number, so every accepted number fits an int.
        private static readonly Regex TagPattern = new Regex(@"^v(?<major>[1-9]\d{0,8})\.(?<y>\d{4})(?<m>\d{2})(?<d>\d{2})\.(?<n>0|[1-9]\d{0,8})(?:-rc\.(?<k>[1-9]\d{0,8}))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex LegacyTagPattern = new Regex(@"^v(?<y>\d{4})\.(?<m>\d{2})\.(?<d>\d{2})\.(?<n>[1-9]\d{0,8})(?:-rc\.(?<k>[1-9]\d{0,8}))?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static ReleaseGateTag Parse(string tag)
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

        internal static int Compare(ReleaseGateTag a, ReleaseGateTag b)
        {
            if (a == null || !a.Ok || b == null || !b.Ok) throw new ArgumentException("only accepted release tags are ordered");
            var c = a.Major.CompareTo(b.Major);
            if (c == 0) c = a.Date.CompareTo(b.Date);
            if (c == 0) c = a.Sequence.CompareTo(b.Sequence);
            if (c == 0) c = (a.Prerelease ? 0 : 1).CompareTo(b.Prerelease ? 0 : 1);
            if (c == 0 && a.Prerelease) c = a.Rc.CompareTo(b.Rc);
            return c;
        }
    }
}
