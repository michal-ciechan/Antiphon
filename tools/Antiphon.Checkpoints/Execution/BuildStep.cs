namespace Antiphon.Checkpoints;

public static class BuildStep
{
    /// <summary>CARD-2368: the SDK property naming the copied reference-assembly folder under the build output.</summary>
    public const string ReferenceFolderProperty = "RefAssembliesFolderName";

    /// <summary>CARD-2368: the folder a native Linux checkpoint build names instead of the SDK default <c>refs</c>.</summary>
    public const string LinuxReferenceFolder = "compilation-references";

    public static IReadOnlyList<string> PropertyArguments(
        IEnumerable<KeyValuePair<string, string>> properties,
        bool isWindows,
        int repeat = 1,
        string? canonicalProject = null,
        string? workingDirectory = null,
        string? project = null)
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

        if (!isWindows && !copy.ContainsKey("UseAppHost"))
            copy["UseAppHost"] = "false";

        // CARD-2368: a native Linux checkpoint build names the SDK's copied reference assemblies on its command line, a
        // global property no tracked definition sets or reads, so fresh output holds no direct `refs` child, which the
        // runner's Linux slot reset protects as Git metadata. An explicit row value keeps its own name. Build, replay and
        // the stamp share this list, so every producer binds the same value. Review 85f3c8b8: a global property wins over
        // a project assignment, so a project that selects its own folder (or a scan that cannot tell) gets no default.
        if (!isWindows && OperatingSystem.IsLinux() && !copy.ContainsKey(ReferenceFolderProperty)
            && !(workingDirectory is not null && project is not null
                 && ReferenceFolderSelection.ProjectSelects(workingDirectory, project)))
        {
            copy[ReferenceFolderProperty] = LinuxReferenceFolder;
        }

        if (repeat > 1)
        {
            copy["AntiphonCheckpointRepeat"] = repeat.ToString(System.Globalization.CultureInfo.InvariantCulture);
            copy["AntiphonCheckpointRepeatProject"] = canonicalProject!;
        }

        return copy.Select(pair => "--property:" + pair.Key + "=" + pair.Value).ToList();
    }

    // Scheduler stamps and no-build checks both call this, so the recorded
    // properties stay the ones the run command receives.
    public static BuildConfinement.OutputLayout AppendSharedLayout(
        List<string> properties,
        string workingDirectory,
        string project,
        string relativeOutput,
        string? intermediateRoot = null)
    {
        var layout = BuildConfinement.LayoutFor(workingDirectory, project, relativeOutput);
        AppendMissing(properties, "ArtifactsPath", layout.Artifacts);
        AppendMissing(properties, "UseArtifactsOutput", "true");
        if (intermediateRoot is not null)
        {
            properties.Add("--property:CustomBeforeDirectoryBuildProps=" + Path.Combine(workingDirectory, CheckpointIntermediateCache.ProjectProps));
            properties.Add("--property:AntiphonCheckpointRepositoryRoot=" + workingDirectory);
            properties.Add("--property:" + CheckpointIntermediateCache.RootProperty + "=" + intermediateRoot);
        }
        return layout;
    }

    private static void AppendMissing(List<string> properties, string name, string value)
    {
        var prefix = "--property:" + name + "=";
        if (properties.Any(item => item.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
            return;
        properties.Add(prefix + value);
    }

    // The OutputPath token stays the relative manifest value. ProcessDriver and
    // run-checkpoint.ps1 rewrite a real dotnet build onto one absolute owned path.
    // That rewrite is defence in depth. The run and the stamp receive the same
    // output layout and MSBuild properties as the build.
    public static List<string> BuildArguments(
        string project,
        string outputPath,
        IReadOnlyList<string> propertyArguments,
        int maxCpuCount)
    {
        var args = new List<string> { "build", project, "--property:OutputPath=" + outputPath };
        args.AddRange(propertyArguments);
        args.Add("-nodeReuse:false");
        if (maxCpuCount > 0)
            args.Add("-maxcpucount:" + maxCpuCount);
        args.Add("--nologo");
        return args;
    }

    public static List<string> RunArguments(
        string project,
        string outputPath,
        IReadOnlyList<string> propertyArguments,
        string filter,
        string resultsDirectory,
        string trxFileName)
    {
        var args = new List<string>
        {
            "run", "--project", project, "--no-build", "--property:OutputPath=" + outputPath,
        };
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
