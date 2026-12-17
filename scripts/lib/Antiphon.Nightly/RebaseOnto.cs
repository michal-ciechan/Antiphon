// antiphon-scripts rebase-onto <upstream> | --continue [--repo <dir>] [--no-build] (2026-12-17): a git rebase that settles
// tests/derived-impact-index.json by itself, as the land protocol does (AgentTaskLandingProtocol with
// DerivedImpactIndexRegen.IsOnlyIndex). Nearly every branch rewrites that one generated file, so nearly every rebase of a
// branch onto master stops on it, and the fix is always the same: take the upstream side, regenerate, stage, continue.
//
// - A stop where the index is the only unmerged path (or the only file left with conflict markers): the index is checked
//   out from HEAD (the rebased side so far), regenerated over the tree as it stands at that commit, staged, and the rebase
//   goes on (git rebase --continue with core.editor=true; the CLI also sets GIT_EDITOR, which outranks it).
// - A stop on any other path is handed back: the rebase stays where git left it, and the error names the paths. Resolve
//   and stage them, then run rebase-onto --continue, which regenerates the index of that commit too when it still conflicts.
// - When the rebase has finished, the index is regenerated once more. A result that differs from the committed index (two
//   sides that merged cleanly as text but not as an index) is left changed in the working tree for the caller to commit.
//
// The regeneration is ImpactIndexRegeneration (the driver built once per call unless --no-build, then run with --no-build).
// Exit 0 rebased and the index current; 1 a stop it hands back, a rebase git refused to start or continue, a failed
// regeneration, or an index changed by the final regeneration; 2 usage. Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;

namespace Antiphon.Nightly
{
    /// <summary>The rebase-onto command's options.</summary>
    public sealed class RebaseOntoOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "rebase-onto <upstream> | --continue [--repo <dir>] [--no-build]";

        private static readonly string[] Valued = { "--repo" };

        private static readonly string[] Switches = { "--continue", "--no-build" };

        /// <summary>The checkout whose index driver is built and run (the CLI's own checkout): a full path.</summary>
        public string Checkout { get; init; } = "";

        /// <summary>The repository being rebased: a full path, the checkout by default.</summary>
        public string Repo { get; init; } = "";

        /// <summary>What to rebase onto (any revision git rebase takes); empty with Continue.</summary>
        public string Upstream { get; init; } = "";

        /// <summary>Go on with a rebase that is already in progress (one this command handed back).</summary>
        public bool Continue { get; init; }

        /// <summary>Run the driver as it is already built: no dotnet build.</summary>
        public bool NoBuild { get; init; }

        /// <summary>The driver build's -maxcpucount (ANTIPHON_BUILD_SLOT_MAXCPUCOUNT as the CLI read it); blank for none.</summary>
        public string MaxCpuCount { get; init; } = "";

        /// <summary>
        /// The arguments after the command name: the upstream first, or --continue, then the flags. A blank --repo is the
        /// checkout; a relative one is resolved against currentDirectory. NightlyUsageException for a malformed line.
        /// </summary>
        public static RebaseOntoOptions Parse(IReadOnlyList<string> arguments, string checkout, string currentDirectory, string maxCpuCount)
        {
            if (string.IsNullOrWhiteSpace(checkout)) throw new ArgumentException("checkout is required", nameof(checkout));
            arguments ??= Array.Empty<string>();
            var upstream = arguments.Count > 0 && arguments[0].Length > 0 && arguments[0][0] != '-' ? arguments[0] : "";
            var flags = NightlyArgs.Parse(upstream.Length == 0 ? arguments : arguments.Skip(1).ToArray(), Valued, Switches);
            var resume = flags.Switch("--continue");
            if (resume && upstream.Length > 0) throw new NightlyUsageException("give the upstream or --continue, not both");
            if (!resume && upstream.Length == 0) throw new NightlyUsageException("give the upstream to rebase onto, or --continue");
            var root = Path.GetFullPath(checkout);
            var repo = flags.Value("--repo", "");
            return new RebaseOntoOptions
            {
                Checkout = root,
                Repo = string.IsNullOrWhiteSpace(repo) ? root : Path.GetFullPath(repo, string.IsNullOrWhiteSpace(currentDirectory) ? root : currentDirectory),
                Upstream = upstream,
                Continue = resume,
                NoBuild = flags.Switch("--no-build"),
                MaxCpuCount = maxCpuCount ?? "",
            };
        }
    }

    /// <summary>The rebase-onto command: a rebase whose derived-impact index conflicts are regenerated, not hand-merged.</summary>
    public static class RebaseOnto
    {
        /// <summary>The derived-impact index, relative to the repository.</summary>
        public const string IndexPath = ImpactedClasses.IndexPath;

        private const int MaxStops = 1000;

        /// <summary>Runs the command (see the file header for the steps and exit codes).</summary>
        public static int Run(RebaseOntoOptions options, NightlyHost host, IFileSystem files)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            return new Session(options, host, files).Run();
        }

        /// <summary>True when the text has a line that opens a conflict ("&lt;&lt;&lt;&lt;&lt;&lt;&lt; ").</summary>
        public static bool HasConflictMarkers(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return text.StartsWith("<<<<<<< ", StringComparison.Ordinal) || text.Contains("\n<<<<<<< ", StringComparison.Ordinal);
        }

        private sealed class Session
        {
            private readonly RebaseOntoOptions _options;
            private readonly NightlyHost _host;
            private readonly IFileSystem _files;
            private bool _built;
            private int _regenerated;

            public Session(RebaseOntoOptions options, NightlyHost host, IFileSystem files)
            {
                _options = options;
                _host = host;
                _files = files;
                _built = options.NoBuild;
            }

            public int Run()
            {
                var inProgress = InProgress();
                if (_options.Continue && !inProgress)
                {
                    _host.Error.WriteLine("rebase-onto: no rebase is in progress in " + _options.Repo);
                    return 1;
                }
                if (!_options.Continue)
                {
                    if (inProgress)
                    {
                        _host.Error.WriteLine("rebase-onto: a rebase is already in progress in " + _options.Repo
                            + ": finish it, or run rebase-onto --continue");
                        return 1;
                    }
                    var started = Git("rebase", _options.Upstream);
                    Echo(started);
                    if (started.ExitCode != 0 && !InProgress())
                    {
                        _host.Error.WriteLine("rebase-onto: git rebase " + _options.Upstream + " failed (exit " + started.ExitCode + ")");
                        return 1;
                    }
                }

                var resumed = _options.Continue;
                for (var stops = 0; InProgress(); stops++)
                {
                    if (stops >= MaxStops)
                    {
                        _host.Error.WriteLine("rebase-onto: gave up after " + MaxStops + " stops; the rebase is left in progress");
                        return 1;
                    }
                    var unmerged = Unmerged();
                    if (unmerged == null) return 1;
                    var others = unmerged.Where(path => !IsIndex(path)).ToArray();
                    if (others.Length > 0)
                    {
                        HandBack(others, unmerged.Length > others.Length);
                        return 1;
                    }
                    if (unmerged.Length > 0 || IndexHasMarkers())
                    {
                        if (!ResolveIndex()) return 1;
                    }
                    else if (!resumed)
                    {
                        _host.Error.WriteLine("rebase-onto: the rebase stopped at " + Stopped() + " without a conflict; finish it with git, "
                            + "then run rebase-onto again if you need the index checked");
                        return 1;
                    }
                    resumed = false;
                    var next = Git("-c", "core.editor=true", "rebase", "--continue");
                    Echo(next);
                    if (next.ExitCode != 0 && !InProgress())
                    {
                        _host.Error.WriteLine("rebase-onto: git rebase --continue failed (exit " + next.ExitCode + ")");
                        return 1;
                    }
                }

                _host.Out.WriteLine("rebase-onto: the rebase finished; regenerating " + IndexPath + " to check it");
                if (!Regenerate()) return 1;
                var status = Git("status", "--porcelain", "--", IndexPath);
                if (status.ExitCode != 0)
                {
                    _host.Error.WriteLine("rebase-onto: git status failed: " + status.Output.Trim());
                    return 1;
                }
                if (status.Output.Trim().Length > 0)
                {
                    _host.Error.WriteLine("rebase-onto: the rebase finished, but the regenerated " + IndexPath
                        + " differs from the committed one (the sides merged as text, not as an index); it is left changed: commit it");
                    return 1;
                }
                _host.Out.WriteLine("rebase-onto: done; " + IndexPath + " is current"
                    + (_regenerated == 0 ? "" : " (" + _regenerated + " conflict" + (_regenerated == 1 ? "" : "s") + " regenerated)"));
                return 0;
            }

            private bool ResolveIndex()
            {
                _host.Out.WriteLine("rebase-onto: " + IndexPath + " conflicts at " + Stopped() + ": taking the rebased side and regenerating it");
                var take = Git("checkout", "HEAD", "--", IndexPath);
                if (take.ExitCode != 0)
                {
                    _host.Error.WriteLine("rebase-onto: could not check out " + IndexPath + " from HEAD: " + take.Output.Trim());
                    return false;
                }
                if (!Regenerate()) return false;
                var add = Git("add", "--", IndexPath);
                if (add.ExitCode != 0)
                {
                    _host.Error.WriteLine("rebase-onto: could not stage " + IndexPath + ": " + add.Output.Trim());
                    return false;
                }
                _regenerated++;
                return true;
            }

            private bool Regenerate()
            {
                var exit = ImpactIndexRegeneration.Run(new ImpactIndexRegenerationOptions
                {
                    Checkout = _options.Checkout,
                    Repo = _options.Repo,
                    NoBuild = _built,
                    MaxCpuCount = _options.MaxCpuCount,
                }, _host, _files);
                if (exit != 0)
                {
                    _host.Error.WriteLine("rebase-onto: the index regeneration failed (exit " + exit + "); the repository is left as it is");
                    return false;
                }
                _built = true;
                return true;
            }

            private void HandBack(IReadOnlyList<string> others, bool indexToo)
            {
                _host.Error.WriteLine("rebase-onto: the rebase stopped at " + Stopped() + " on conflicts it does not resolve: " + string.Join(", ", others));
                _host.Error.WriteLine("rebase-onto: resolve and git add them"
                    + (indexToo ? " (leave " + IndexPath + ": --continue regenerates it)" : "")
                    + ", then run: antiphon rebase-onto --continue");
            }

            private string[] Unmerged()
            {
                var result = Git("diff", "--name-only", "--diff-filter=U");
                if (result.ExitCode != 0)
                {
                    _host.Error.WriteLine("rebase-onto: could not list the unmerged paths: " + result.Output.Trim());
                    return null;
                }
                return Lines(result.Output);
            }

            private bool IndexHasMarkers()
            {
                var path = Path.Combine(_options.Repo, IndexPath.Replace('/', Path.DirectorySeparatorChar));
                return _files.File.Exists(path) && HasConflictMarkers(_files.File.ReadAllText(path));
            }

            private string Stopped()
            {
                var result = Git("log", "-1", "--format=%h %s", "REBASE_HEAD");
                var text = result.ExitCode == 0 ? result.Output.Trim() : "";
                return text.Length == 0 ? "a commit" : text;
            }

            private bool InProgress()
            {
                foreach (var name in new[] { "rebase-merge", "rebase-apply" })
                {
                    var result = Git("rev-parse", "--git-path", name);
                    if (result.ExitCode != 0) continue;
                    var path = result.Output.Trim();
                    if (path.Length > 0 && _files.Directory.Exists(Path.GetFullPath(path, _options.Repo))) return true;
                }
                return false;
            }

            private void Echo(NightlyGitResult result)
            {
                var text = result.Output.TrimEnd();
                if (text.Length > 0) _host.Out.WriteLine(text);
            }

            private NightlyGitResult Git(params string[] arguments) => _host.RunGit(_options.Repo, arguments);

            private static bool IsIndex(string path) => string.Equals(path.Replace('\\', '/'), IndexPath, StringComparison.Ordinal);

            private static string[] Lines(string text) =>
                text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        }
    }
}
