#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Antiphon.Nightly;

namespace Antiphon.Scripts
{
    internal static class ServerTestsCommand
    {
        internal const string Name = "test-server";
        internal const string Usage = Name + " [--server-filter <tree> --pty-filter <tree>] [--headed]";

        internal static int Run(string[] arguments, string checkout, BuildSlotRunner runner, TextWriter output,
            TextWriter error, CancellationToken cancellation)
        {
            if (arguments is ["--help"])
            {
                output.WriteLine(Usage + " | " + Name + " --help");
                return 0;
            }

            string? serverFilter = null;
            string? ptyFilter = null;
            var headed = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var index = 0; index < arguments.Length; index++)
            {
                var flag = arguments[index];
                if (!seen.Add(flag)) return Invalid($"duplicate option {flag}", error);
                if (flag == "--headed")
                {
                    headed = true;
                    continue;
                }

                if (flag is not ("--server-filter" or "--pty-filter"))
                    return Invalid($"unknown option {flag}", error);

                if (++index == arguments.Length || string.IsNullOrWhiteSpace(arguments[index])
                    || arguments[index].StartsWith("--", StringComparison.Ordinal))
                    return Invalid($"{flag} requires a nonblank filter", error);

                if (flag == "--server-filter") serverFilter = arguments[index];
                else ptyFilter = arguments[index];
            }

            if ((serverFilter is null) != (ptyFilter is null))
                return Invalid("provide both --server-filter and --pty-filter or omit both", error);

            var hostEnvironment = new Dictionary<string, string?>
            {
                ["ANTIPHON_HEADED_TESTS"] = headed ? "1" : null,
                ["ANTIPHON_CODEX_HEADED_TESTS"] = null,
            };
            var projects = new[] { ("tests/Antiphon.Tests", serverFilter), ("tests/Antiphon.Agents.Pty.Tests", ptyFilter) };
            var firstFailure = 0;
            try
            {
                foreach (var (project, filter) in projects)
                {
                    var exit = RunPhase(project, "build", ["dotnet", "build", project]);
                    if (exit == 0)
                    {
                        List<string> command = ["dotnet", "run", "--project", project, "--no-build"];
                        if (filter is not null) command.AddRange(["--", "--treenode-filter", filter]);
                        exit = RunPhase(project, "run", command, hostEnvironment);
                    }

                    if (cancellation.IsCancellationRequested) return BuildSlot.Interrupted;
                    if (firstFailure == 0) firstFailure = exit;
                }
            }
            catch (BuildSlotCleanupException)
            {
                return 1;
            }

            return firstFailure;

            int RunPhase(string project, string phase, IReadOnlyList<string> command,
                IReadOnlyDictionary<string, string?>? environment = null)
            {
                if (cancellation.IsCancellationRequested) return BuildSlot.Interrupted;

                int exit;
                try
                {
                    exit = runner(new BuildSlotOptions
                    {
                        Label = $"{Name} {project} {phase}",
                        WorkingDirectory = checkout,
                        Command = command,
                        Environment = environment,
                        ConfirmPhaseCleanup = true,
                    }, null);
                }
                catch (BuildSlotCleanupException e)
                {
                    var operation = cancellation.IsCancellationRequested ? "cancellation cleanup" : "cleanup";
                    error.WriteLine($"{Name}: {project} {phase} {operation} failed: {e.Message}");
                    throw;
                }

                if (exit != 0)
                {
                    var detail = phase == "run" && WatchedTestRun.AbnormalExitNote(exit) is { } note ? " - " + note : "";
                    error.WriteLine($"{Name}: {project} {phase} exited {exit}{detail}");
                }
                return exit;
            }
        }

        private static int Invalid(string message, TextWriter error)
        {
            error.WriteLine($"{Name}: {message}");
            error.WriteLine(Usage);
            return 2;
        }
    }
}
