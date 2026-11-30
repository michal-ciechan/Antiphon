// Task 6ea4dc38: qualification-plan-restart (stub).
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;

namespace Antiphon.Nightly
{
    public static class QualificationRestart
    {
        public const string Command = "qualification-plan-restart";
        public const string SelectionFile = "restart-selection.json";
        public const string CarryFile = "restart-carry.json";
        public const string SeedFile = "prior-failures-seed.json";
        public const string SummaryFile = "restart-summary.txt";

        public static int Run(IReadOnlyList<string> rest, TextWriter output, TextWriter error)
        {
            error.WriteLine(Command + ": not implemented");
            return 1;
        }
    }
}
