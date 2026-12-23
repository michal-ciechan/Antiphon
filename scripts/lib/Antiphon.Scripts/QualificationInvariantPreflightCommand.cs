using System;
using System.IO;
using System.IO.Abstractions;
using Antiphon.Nightly;

namespace Antiphon.Scripts;

internal static class QualificationInvariantPreflightCommand
{
    internal const string Name = "qualification-invariant-preflight";
    internal const string Usage = Name + " --expected-source-sha <full-HEAD> [--merge]";

    internal static int Run(string[] args)
    {
        var checkout = Environment.CurrentDirectory;
        (int, string) Select()
        {
            using var json = new StringWriter();
            var options = new ImpactedClassesOptions { Repo = checkout, RepositoryInvariants = true, Json = true };
            var exit = ImpactedClasses.Run(options, NightlyHost.Production(json, Console.Error));
            return (exit, json.ToString());
        }

        return QualificationInvariantPreflight.Run(args[1..], checkout, new FileSystem(),
            NightlyHost.Production(Console.Out, Console.Error), Select, CheckpointsCommand.Run);
    }
}
