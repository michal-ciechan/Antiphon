using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// The impacted-classes selector in this process: the antiphon-scripts impacted-classes command line on a host whose
/// stdout and stderr are captured. The checkout given is the selector's source root (its default repository and the
/// release evidence's algorithm source) and the directory a relative --repo or --file-list resolves against. Until
/// 2026-11-22 the tests ran scripts/impacted-classes.ps1 under pwsh (DerivedSelectorReplay kept one host per class).
/// </summary>
internal static class ImpactedClassesRun
{
    /// <summary>
    /// ImpactedClasses.SelectorFiles, as literals the derived impact index reads: through this helper (one hop) a change
    /// to the selector's sources selects every class that runs the selector here (ImpactedClassesCensusTests guards
    /// the list).
    /// </summary>
    public static readonly string[] SelectorSources =
    [
        "scripts/lib/Antiphon.Nightly/ImpactedClasses.cs",
        "scripts/lib/Antiphon.Nightly/ImpactedClassesInputs.cs",
        "scripts/lib/Antiphon.Nightly/ReleaseImpactEvidence.cs",
    ];

    /// <summary>One run: the exit code, stdout, and stdout followed by stderr.</summary>
    public static (int Exit, string Stdout, string Text) Select(string sourceRoot, params string[] args) =>
        Select(sourceRoot, null, args);

    private static (int Exit, string Stdout, string Text) Select(string sourceRoot, IReadOnlyDictionary<string, string>? inputs, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        int exit;
        try
        {
            var options = ImpactedClassesOptions.Parse(args, sourceRoot, sourceRoot);
            options.PinnedInputs = inputs;
            exit = ImpactedClasses.Run(options, NightlyHost.Create(null, new RecordingLauncher(), output, error, null, null, null, null));
        }
        catch (NightlyUsageException e)
        {
            error.WriteLine("usage: antiphon-scripts impacted-classes: " + e.Message);
            exit = 2;
        }

        var stdout = output.ToString();
        return (exit, stdout, stdout + error);
    }

    /// <summary>The same run on the thread pool, for the async test bodies.</summary>
    public static Task<(int Exit, string Stdout, string Text)> SelectAsync(string sourceRoot, params string[] args) =>
        Task.Run(() => Select(sourceRoot, args));

    /// <summary>
    /// The same run over the texts of this checkout's tests/ inputs, read once per process: each disk run opens every test
    /// file again (about 3,000). The texts reach the selector as PinnedInputs, the way a qualification replay hands it a
    /// past checkout. Only for <paramref name="sourceRoot"/> itself with its own table.
    /// </summary>
    public static Task<(int Exit, string Stdout, string Text)> SelectFromSharedInputsAsync(string sourceRoot, params string[] args)
    {
        if (args.Contains("--repo") || args.Contains("--table"))
            throw new ArgumentException("shared inputs are this checkout's own", nameof(args));
        return Task.Run(() => Select(sourceRoot, SharedInputs.GetOrAdd(sourceRoot, static root => new(() => ReadInputs(root))).Value, args));
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<IReadOnlyDictionary<string, string>>> SharedInputs = new(StringComparer.Ordinal);

    // The files the selector reads below tests/: RcImpactCredit.PinnedInputs' list, from the working tree.
    private static IReadOnlyDictionary<string, string> ReadInputs(string root)
    {
        var tests = Path.Combine(root, "tests");
        var walk = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
        return Directory.EnumerateFiles(tests, "*.cs", walk).Concat(Directory.EnumerateFiles(tests, "*.csproj", walk))
            .Concat(new[] { "expected-platform-skips.json", "impacted-classes.json", "derived-impact-index.json", "test-selection-policy.json" }
                .Select(name => Path.Combine(tests, name)))
            .Select(path => (Relative: Path.GetRelativePath(root, path).Replace('\\', '/'), Path: path))
            .Where(file => !file.Relative.Contains("/bin/", StringComparison.OrdinalIgnoreCase) && !file.Relative.Contains("/obj/", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(file => file.Relative, file => File.ReadAllText(file.Path), StringComparer.Ordinal);
    }
}
