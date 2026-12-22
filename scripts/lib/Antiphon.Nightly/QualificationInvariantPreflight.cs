using System;
using System.IO.Abstractions;

namespace Antiphon.Nightly;

public static class QualificationInvariantPreflight
{
    public static int Run(string[] args, string checkout, IFileSystem files, NightlyHost host,
        Func<(int Exit, string Json)> select, Func<string[], int> checkpoints) =>
        throw new NightlyUsageException("Invariant preflight is not implemented");
}
