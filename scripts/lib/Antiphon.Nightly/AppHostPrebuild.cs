// CARD-2907: the desktop restart builds the AppHost while the old server is still serving, then leaves
// logs/apphost.prebuild so run-apphost does not build that same HEAD again during the outage. ASCII only.
#nullable disable
using System;
using System.IO;
using System.IO.Abstractions;

namespace Antiphon.Nightly
{
    /// <summary>The AppHost build restart-apphost runs before it stops the old server.</summary>
    public static class AppHostPrebuild
    {
        /// <summary>The stamp file under logs/: one line, the HEAD the build was stamped with.</summary>
        public const string StampName = "apphost.prebuild";

        /// <summary>The stamp's path.</summary>
        public static string StampPath(IFileSystem files, string root) =>
            files.Path.Combine(AppHost.LogDir(files, root), StampName);

        /// <summary>The dll `dotnet build` writes for the unconfigured Debug restart.</summary>
        public static string OutputDll(IFileSystem files, string root) =>
            files.Path.Combine(root, "Antiphon.AppHost", "bin", "Debug", "net9.0", "Antiphon.AppHost.dll");

        /// <summary>True when this HEAD was already built and the dll is still there.</summary>
        public static bool Matches(IFileSystem files, string root, string sha)
        {
            if (files == null || string.IsNullOrEmpty(sha) || !files.File.Exists(OutputDll(files, root))) return false;
            try
            {
                return string.Equals(files.File.ReadAllText(StampPath(files, root)).Trim(), sha, StringComparison.Ordinal);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <summary>
        /// Builds the AppHost for sha. Zero: the dll is present and the stamp names sha, or the build exited zero
        /// without a dll (no stamp; the relaunch builds). Non-zero: the stamp is removed and nothing was killed.
        /// </summary>
        public static int Build(string root, string sha, NightlyHost host, IFileSystem files, BuildSlotRunner build, TextWriter output)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            var dll = OutputDll(files, root);
            DateTime? before = null;
            if (files.File.Exists(dll))
            {
                try { before = files.File.GetLastWriteTimeUtc(dll); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { before = null; }
            }
            var code = 1;
            var timing = new LiveStartupPhase(host, "build");
            try
            {
                code = build(new BuildSlotOptions
                {
                    Label = "apphost-prebuild",
                    Command = new[] { "dotnet", "build", "-p:SourceRevisionId=" + sha, "-clp:PerformanceSummary" },
                    WorkingDirectory = files.Path.Combine(root, "Antiphon.AppHost"),
                }, output);
            }
            finally
            {
                timing.Stop(code == 0);
            }
            if (code != 0)
            {
                ClearStamp(files, root);
                output.WriteLine("dotnet build failed. Nothing was killed.");
                return 1;
            }
            if (!files.File.Exists(dll))
            {
                ClearStamp(files, root);
                output.WriteLine("prebuild: outputs absent at " + dll + "; the relaunch will build again");
                return 0;
            }
            DateTime after;
            try { after = files.File.GetLastWriteTimeUtc(dll); }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                after = DateTime.MinValue;
            }
            output.WriteLine(before.HasValue && before.Value == after
                ? "prebuild: outputs unchanged before the server stops"
                : "prebuild: outputs rewritten before the server stops");
            try
            {
                var stamp = StampPath(files, root);
                files.Directory.CreateDirectory(files.Path.GetDirectoryName(stamp));
                files.File.WriteAllText(stamp, sha + "\n");
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                output.WriteLine("prebuild: stamp not written; the relaunch will build again");
            }
            return 0;
        }

        private static void ClearStamp(IFileSystem files, string root)
        {
            var stamp = StampPath(files, root);
            try
            {
                if (files.File.Exists(stamp)) files.File.Delete(stamp);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
        }
    }
}
