// The opt-in rc prerequisite uses the same suite roster as preparation. MSBuild resolves the project closure.
#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.SourceProof;

namespace Antiphon.Nightly
{
    internal sealed record RcPrerequisiteRoot(string Suite, string Project, string Assembly);

    internal sealed record RcPrerequisiteBuild(string Target, RcPrerequisiteRoot[] Roots, string FallbackReason)
    {
        internal const string Variable = "ANTIPHON_RC_BUILD_MODE";
        internal const string Clean = "clean";
        internal const string Selected = "selected";
        internal const string SolutionName = SolutionImpact.SolutionPath;

        private static readonly Regex FullSha = new Regex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);

        internal bool UsesFilter => FallbackReason.Length == 0;

        internal static string BindMode(string value)
        {
            if (string.IsNullOrEmpty(value) || string.Equals(value, Clean, StringComparison.OrdinalIgnoreCase)) return Clean;
            if (string.Equals(value, Selected, StringComparison.OrdinalIgnoreCase)) return Selected;
            throw new NightlyRefusal("invalid-rc-build-mode: expected clean or selected");
        }

        internal static void AssertSource(NightlyHost host, string repository, string sha)
        {
            NightlyLaunchResult Git(params string[] arguments) =>
                host.Launch(new NightlyLaunch("git", NightlyNativeGit.CommandLine(repository, arguments), repository,
                    TimeoutMilliseconds: 20000, CaptureOutput: true));
            var head = Git("rev-parse", "HEAD");
            if (!FullSha.IsMatch(sha ?? "") || head.TimedOut || head.ExitCode != 0 || !string.Equals(head.StandardOutputText?.Trim(), sha, StringComparison.Ordinal))
                throw new NightlyRefusal("rc-build-source-moved");
            var status = Git("--no-optional-locks", "status", "--porcelain=v1", "--untracked-files=normal");
            if (status.TimedOut || status.ExitCode != 0 || !string.IsNullOrWhiteSpace(status.LogText))
                throw new NightlyRefusal("rc-build-source-not-clean");

            // The watched launcher captures lines. Git quotes path names with embedded line breaks in this form.
            var index = Git("-c", "core.quotePath=true", "ls-files", "-v");
            if (index.TimedOut || index.ExitCode != 0 || !string.IsNullOrEmpty(index.StandardErrorText) || index.StandardOutputText == null)
                throw new NightlyRefusal("rc-build-source-index:unreadable");
            if (GitIndexFlags.Error(Encoding.UTF8.GetBytes(index.StandardOutputText), (byte)'\n') is { } error)
                throw new NightlyRefusal("rc-build-source-index:" + error);
        }

        internal static RcPrerequisiteBuild Plan(string repoRoot, string logRoot, PolicyFile policy, string[] selectedSuites,
            string[] requiredSuites, bool rcImpact)
        {
            var roots = new List<RcPrerequisiteRoot>();
            var uncertainSuite = "";
            foreach (var id in selectedSuites)
            {
                var suite = policy.Object.Suites[id];
                if (PsValue.Eq(suite.Mode, "manual", true) && !requiredSuites.Contains(id, StringComparer.OrdinalIgnoreCase)) continue;
                // Only client and scripts have dedicated dispatch paths. Missing metadata must
                // still reach host validation before selected Impact can choose either build target.
                if (NightlyTestsPlan.SuiteIsNative(suite, id)
                    || (rcImpact && !string.Equals(id, "client", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(id, "scripts", StringComparison.OrdinalIgnoreCase)))
                {
                    roots.Add(new RcPrerequisiteRoot(id, suite.Project, suite.Assembly));
                }
                else if (id != "client" && (id != "scripts" || NightlyPolicy.ScriptCensus(policy.Object)
                    .Any(row => string.Equals(row.Disposition, "unattended", StringComparison.OrdinalIgnoreCase))))
                    uncertainSuite = id;

                // These prerequisites run before the solution build. A new requirement needs a known preparation path.
                if (suite.Requires.Any(requirement => requirement != "client-build" && requirement != "client-lint"))
                    uncertainSuite = id;
            }

            RcPrerequisiteBuild Fallback(string reason) => new RcPrerequisiteBuild(SolutionName, roots.ToArray(), reason);
            if (!rcImpact) return Fallback("selected-build-requires-rc-impact");
            if (roots.Count == 0) return Fallback("no-native-preparation-roots");

            // The whole solution also honors the Debug build mappings. Establish that it can build
            // every required root before admitting either command.
            var solution = Path.Combine(repoRoot, SolutionName);
            if (NightlyPaths.HasReparseAncestor(solution))
                throw new NightlyRefusal("unresolved-solution-path");
            SolutionProject[] enabledProjects;
            try { enabledProjects = SolutionImpact.DebugBuildProjects(File.ReadAllText(solution)); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                throw new NightlyRefusal("unreadable-solution-configuration");
            }
            if (enabledProjects == null) throw new NightlyRefusal("unresolved-solution-configuration");
            var projects = enabledProjects.ToLookup(project => project.Path.Replace('\\', '/'), StringComparer.OrdinalIgnoreCase);
            var filterProjects = new List<string>();
            foreach (var root in roots)
            {
                var projectPath = root.Project?.Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(root.Assembly) || root.Assembly.IndexOfAny(new[] { '/', '\\' }) >= 0
                    || !string.Equals(projectPath, "tests/" + root.Assembly + "/" + root.Assembly + ".csproj", StringComparison.Ordinal))
                    throw new NightlyRefusal("unresolved-suite-host:" + root.Suite);
                var path = Path.Combine(repoRoot, projectPath.Replace('/', Path.DirectorySeparatorChar));
                var entries = projects[projectPath].ToArray();
                if (entries.Length != 1 || !File.Exists(path) || NightlyPaths.HasReparseAncestor(path))
                    throw new NightlyRefusal("unresolved-solution-root:" + root.Suite + ":" + projectPath);
                filterProjects.Add(entries[0].Path);
            }

            if (uncertainSuite.Length > 0) return Fallback("unresolved-preparation-suite:" + uncertainSuite);
            // Relative to the checkout even when the run log directory is elsewhere.
            if (!string.Equals(Path.GetRelativePath(repoRoot, policy.Path), "tests" + Path.DirectorySeparatorChar + "test-execution-policy.json",
                StringComparison.Ordinal) || NightlyPaths.HasReparseAncestor(policy.Path))
                return Fallback("unresolved-checkout-policy");

            var relativeSolution = Path.GetRelativePath(logRoot, solution);
            if (Path.IsPathRooted(relativeSolution) || NightlyPaths.HasReparseAncestor(logRoot))
                return Fallback("unresolved-solution-path");
            var filter = Path.Combine(logRoot, "rc-preparation.slnf");
            try
            {
                using (var stream = new FileStream(filter, FileMode.CreateNew, FileAccess.Write))
                {
                    JsonSerializer.Serialize(stream, new
                    {
                        solution = new { path = relativeSolution, projects = filterProjects.Distinct(StringComparer.OrdinalIgnoreCase).ToArray() },
                    });
                }
                return new RcPrerequisiteBuild(filter, roots.ToArray(), "");
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return Fallback("solution-filter-unavailable");
            }
        }

        internal IReadOnlyDictionary<string, NightlyTestHost> BindHosts(string repoRoot)
        {
            var hosts = new Dictionary<string, NightlyTestHost>(StringComparer.OrdinalIgnoreCase);
            foreach (var root in Roots)
            {
                var host = NightlyTestsPlan.TestHost(repoRoot, root.Assembly, requireDll: true);
                var outputs = new[]
                {
                    host.AssemblyPath,
                    Path.ChangeExtension(host.AssemblyPath, ".deps.json"),
                    Path.ChangeExtension(host.AssemblyPath, ".runtimeconfig.json"),
                };
                foreach (var output in outputs)
                {
                    var file = new FileInfo(output);
                    if (!file.Exists || file.Length == 0 || NightlyPaths.HasReparseAncestor(output))
                        throw new NightlyRefusal("rc-build-output-missing:" + root.Suite + ":" + file.Name);
                }
                hosts.Add(root.Suite, host);
            }
            return hosts;
        }

        internal void WriteReceipt(string logRoot, string runId, int attempt, string sha, string policyHash, string[] suites,
            DateTime setupStarted, DateTime buildStarted, DateTime buildFinished, NightlyLaunch launch, NightlyLaunchResult result, string verification)
        {
            NightlyTests.WriteAtomicJson(Path.Combine(logRoot, "rc-build-prerequisite.json"), new OrderedDictionary
            {
                { "format", "antiphon-rc-build-prerequisite-v1" }, { "runId", runId }, { "attempt", attempt }, { "sha", sha },
                { "policyHash", policyHash }, { "requestedMode", Selected }, { "effectiveMode", UsesFilter ? Selected : Clean },
                { "fallbackReason", FallbackReason }, { "selectedSuites", suites },
                { "preparationRoots", Roots.Select(root => new OrderedDictionary { { "suite", root.Suite }, { "project", root.Project }, { "assembly", root.Assembly } }).ToArray() },
                { "executable", launch.FileName }, { "argv", launch.Arguments.ToArray() }, { "workingDirectory", launch.WorkingDirectory },
                { "setupStartedAt", setupStarted.ToString("o", CultureInfo.InvariantCulture) },
                { "buildStartedAt", buildStarted.ToString("o", CultureInfo.InvariantCulture) },
                { "buildFinishedAt", buildFinished.ToString("o", CultureInfo.InvariantCulture) },
                { "exitCode", result?.ExitCode }, { "timedOut", result?.TimedOut },
                { "verifiedPreparation", UsesFilter && result?.ExitCode == 0 && !result.TimedOut && verification == "" },
                { "verificationFailure", verification },
            });
        }
    }
}
