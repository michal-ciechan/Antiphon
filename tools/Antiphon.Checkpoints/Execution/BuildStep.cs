namespace Antiphon.Checkpoints;

// Builds and test hosts use the project's standard output (bin/ and obj/ beside the project), the same output an
// ordinary `dotnet build` in the worktree uses, so every checkpoint build is warm and incremental across commits
// (operator, 2026-12-21: "reuse a standard worktree slot and standard build output to leverage caches"; a clean
// build is a manual delete of bin/ and obj/). The manifest's bin-<name>/ cell names the build, never a path.
public static class BuildStep
{
    public static IReadOnlyList<string> PropertyArguments(
        IEnumerable<KeyValuePair<string, string>> properties,
        int repeat = 1,
        string? canonicalProject = null)
    {
        if (repeat < 1 || repeat > 1 && string.IsNullOrWhiteSpace(canonicalProject))
            throw new ManifestValidationException("repeat", "repeat requires a selected canonical TUnit project");
        var copy = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in properties)
        {
            RepeatRequest.RejectReservedProperty(pair.Key, pair.Value);
            if (pair.Key.Equals("OutputPath", StringComparison.OrdinalIgnoreCase)
                || pair.Key.Equals("OutDir", StringComparison.OrdinalIgnoreCase)
                || pair.Key.Equals("BaseOutputPath", StringComparison.OrdinalIgnoreCase))
            {
                throw new ManifestValidationException("msbuildProperty",
                    $"MsBuildProperty '{pair.Key}={pair.Value}' may not set the output path");
            }

            copy[pair.Key] = pair.Value;
        }

        if (repeat > 1)
        {
            copy["AntiphonCheckpointRepeat"] = repeat.ToString(System.Globalization.CultureInfo.InvariantCulture);
            copy["AntiphonCheckpointRepeatProject"] = canonicalProject!;
        }

        return copy.Select(pair => "--property:" + pair.Key + "=" + pair.Value).ToList();
    }

    public static List<string> BuildArguments(
        string project,
        IReadOnlyList<string> propertyArguments,
        int maxCpuCount)
    {
        var args = new List<string> { "build", project };
        args.AddRange(propertyArguments);
        args.Add("-nodeReuse:false");
        if (maxCpuCount > 0)
            args.Add("-maxcpucount:" + maxCpuCount);
        args.Add("--nologo");
        return args;
    }

    public static List<string> RunArguments(
        string project,
        IReadOnlyList<string> propertyArguments,
        string filter,
        string resultsDirectory,
        string trxFileName)
    {
        var args = new List<string> { "run", "--project", project, "--no-build" };
        args.AddRange(propertyArguments);
        args.Add("--");
        args.Add("--treenode-filter");
        args.Add(filter);
        args.Add("--report-trx");
        args.Add("--report-trx-filename");
        args.Add(trxFileName);
        args.Add("--results-directory");
        args.Add(resultsDirectory);
        return args;
    }
}
