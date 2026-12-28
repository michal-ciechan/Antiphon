// CARD-2810: the release report names test classes with no Passed or Failed result in the last 14 days.
// The warning is advisory. A missing or unreadable TRX is evidence that is not there, and it never refuses publication.
// ASCII only.
#nullable disable
using System;
using System.Collections.Generic;

namespace Antiphon.Nightly
{
    /// <summary>The advisory list of test classes the release evidence did not actually run.</summary>
    public static class UnrunClassWarning
    {
        public const int WindowDays = 14;

        public const string LinuxOnly = "excluded on Windows as Linux-only";
        public const string OptInCanary = "opt-in canary";
        public const string Other = "other";

        public const string Heading = "Warning: test classes with no Passed or Failed result in the last 14 days. This does not block publication.";

        public sealed class ClassRow
        {
            public string Name;
            public int Methods;
            public string Reason;
        }

        public static string Bucket(string reason) => "";

        public static string Render(IEnumerable<ClassRow> classes, ISet<string> resulted) => "";

        public static string FromRelease(string releaseRoot, IEnumerable<AuthorityExclusion> exclusions, DateTimeOffset now) => "";
    }
}
