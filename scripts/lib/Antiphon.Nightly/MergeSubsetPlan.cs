// The merge-subset checkpoint plan. Fixed is the fill the Windows cut used when a row had no
// table minutes: every selector row stays one row at 8 minutes, and the importer's 3x limit is 24.
// Plan still returns that fill. The cost repair replaces the body of Plan.
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace Antiphon.Nightly
{
    public static class MergeSubsetPlan
    {
        public const int SplitAtMinutes = 30;
        public const int FixedMinutes = 8;
        public const int FixedTimeoutMinutes = 24;

        public sealed class RequestRow
        {
            public string Id;
            public string Project;
            public string Filter;
        }

        public sealed class MethodInfo
        {
            public string Name;
            public int Cases = 1;
            public bool LinuxOnly;
            public bool WindowsOnly;
            public int Lanes;
        }

        public sealed class ClassInfo
        {
            public string Name;
            public int Lanes = 1;
            public bool LinuxOnly;
            public bool WindowsOnly;
            public int Nodes;
            public double? Seconds;
            public List<MethodInfo> Methods = new List<MethodInfo>();
        }

        public sealed class PlannedRow
        {
            public string Id;
            public string Project;
            public string Filter;
            public int Min;
            public int EstimatedMinutes;
            public int TimeoutMinutes;
            public string Covers = "";
        }

        public sealed class PlanResult
        {
            public List<PlannedRow> Rows = new List<PlannedRow>();
            public List<string> Unpriced = new List<string>();
            public int Longest => Rows.Count == 0 ? 0 : Rows.Max(row => row.EstimatedMinutes);
            public int Sum => Rows.Sum(row => row.EstimatedMinutes);
        }

        public static PlanResult Fixed(IReadOnlyList<RequestRow> rows)
        {
            var result = new PlanResult();
            if (rows == null) return result;
            foreach (var row in rows)
            {
                result.Rows.Add(new PlannedRow
                {
                    Id = row.Id,
                    Project = row.Project,
                    Filter = row.Filter,
                    Min = 1,
                    EstimatedMinutes = FixedMinutes,
                    TimeoutMinutes = FixedTimeoutMinutes,
                });
            }
            return result;
        }

        public static PlanResult Plan(IReadOnlyList<RequestRow> rows, IReadOnlyDictionary<string, ClassInfo> classes, string platform) =>
            Fixed(rows);

        public static int TimeoutFor(int estimatedMinutes) => Math.Max(15, 2 * estimatedMinutes);
    }
}
