#nullable enable
using System;
using System.IO;
using System.Xml;
using Antiphon.Nightly;

namespace Antiphon.Scripts;

internal static class ReleaseTestPlacementCommand
{
    internal const string Name = "release-test-placement";
    internal const string Usage = Name + " [--discovery <directory>] [--linux-run <directory>] [--json]";

    internal static int Run(string[] args)
    {
        if (args is [_, "--help"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        string? discovery = null, linux = null;
        var json = false;
        for (var i = 1; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--json" when !json:
                    json = true;
                    break;
                case "--discovery" when discovery == null:
                    discovery = DirectoryArgument(args, ref i);
                    break;
                case "--linux-run" when linux == null:
                    linux = DirectoryArgument(args, ref i);
                    break;
                default:
                    throw new NightlyUsageException("expected " + Usage);
            }
        }

        try
        {
            ReleasePlacementReport.Write(SourceCheckout.Root() ?? Environment.CurrentDirectory, discovery, linux, json, Console.Out);
            return 0;
        }
        catch (Exception error) when (error is NightlyRefusal or TestSelectionRefusal or ImpactedIndexRefusal
            or IOException or UnauthorizedAccessException or System.Text.Json.JsonException or XmlException)
        {
            Console.Error.WriteLine(Name + ": " + error.Message);
            return 1;
        }
    }

    private static string DirectoryArgument(string[] args, ref int index)
    {
        var option = args[index++];
        if (index == args.Length || args[index].StartsWith("--", StringComparison.Ordinal) || !Directory.Exists(args[index]))
            throw new NightlyUsageException(option + " needs an existing directory");
        return Path.GetFullPath(args[index]);
    }
}
