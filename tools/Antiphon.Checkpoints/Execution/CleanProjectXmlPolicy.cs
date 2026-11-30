using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Antiphon.Checkpoints;

internal static class CleanProjectXmlPolicy
{
    // Refuse property functions by default. These limited forms only transform
    // strings or numbers. Remaining $(Name) expressions are property lookups.
    private static readonly Regex PureFunction = new(
        @"\$\(\[System\.IO\.Path\]::GetDirectoryName\('?\$\([\w.-]+\)'?\)\)|" +
        @"\$\(\[MSBuild\]::(?:Subtract|NormalizeDirectory)\(\s*\$\([\w.-]+\)(?:,\s*(?:\$\([\w.-]+\)|%\([\w.]+\)|[0-9]+))*\s*\)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Function = new(@"\$\(\s*(?![a-zA-Z_][a-zA-Z0-9_.-]*\s*\))", RegexOptions.CultureInvariant);
    private static readonly Regex Exists = new(@"\bExists\s*\(\s*'(?<path>[^']+)'\s*\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex AnyExists = new(@"\bExists\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> ReservedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "TargetFrameworks", "NuGetPackageRoot", "NuGetPackageFolders", "ArtifactsProjectName",
        "ArtifactsPath", "UseArtifactsOutput", "ProjectAssetsFile", "BaseOutputPath", "OutDir",
        "OutputPath", "IntermediateOutputPath", "MSBuildSDKsPath", "MSBuildToolsPath",
        "MSBuildExtensionsPath", "MSBuildExtensionsPath32", "MSBuildExtensionsPath64",
        "MSBuildUserExtensionsPath", "MSBuildStartupDirectory", "MSBuildProjectDirectory",
        "MSBuildThisFileDirectory", "MSBuildProjectFullPath", "MSBuildThisFileFullPath",
    };
    private const string LedgerCondition = "'$(AntiphonCleanFileMaxBytes)' != '0' and Exists('$(IntermediateOutputPath)$(CleanFile)')";
    private const string LedgerExpression = "$([System.IO.File]::ReadAllText('$(IntermediateOutputPath)$(CleanFile)').Length)";

    internal static void Check(XDocument xml, string path, bool selected, bool generated,
        Action<string>? checkExists = null)
    {
        if (xml.Root?.Name.LocalName != "Project")
            throw new IOException(path + ": expected an MSBuild Project");
        foreach (var element in xml.Root.DescendantsAndSelf())
        {
            var name = element.Name.LocalName;
            if (name.Equals("UsingTask", StringComparison.OrdinalIgnoreCase)
                || selected && (element.Attribute("TreatAsLocalProperty") is not null
                    || element.Attribute("InitialTargets") is not null
                    || name.Equals("Exec", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("MSBuild", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("CallTarget", StringComparison.OrdinalIgnoreCase)))
                throw new ForbiddenCleanProject(path + ": " + name);

            var target = element.AncestorsAndSelf().FirstOrDefault(parent => parent.Name.LocalName == "Target");
            if (target is not null && !selected) continue;
            // A global 0 disables the checked-in build ledger cap in this fresh
            // checkout. Admit its exact inactive expression and condition.
            var ledger = target?.Attribute("Name")?.Value == "AntiphonResetBloatedFileWritesLedger"
                && target.Attribute("Condition")?.Value == LedgerCondition
                && Path.GetFileName(path) == "Directory.Build.targets";
            if (selected && element.Parent?.Name.LocalName == "PropertyGroup" && !generated
                && (ReservedProperties.Contains(name) || name.StartsWith("Restore", StringComparison.OrdinalIgnoreCase)))
                throw new ForbiddenCleanProject(path + ": " + name);

            if (!element.HasElements && !(ledger && name == "_AntiphonCleanFileChars" && element.Value == LedgerExpression))
                CheckExpression(element.Value);
            foreach (var attribute in element.Attributes())
            {
                CheckExpression(attribute.Value);
                if (checkExists is null || attribute.Name.LocalName != "Condition" || ledger && attribute.Value == LedgerCondition)
                    continue;
                var matches = Exists.Matches(attribute.Value);
                if (matches.Count != AnyExists.Matches(attribute.Value).Count)
                    throw new ForbiddenCleanProject(path + ": unsupported Exists condition");
                foreach (Match match in matches)
                    checkExists(match.Groups["path"].Value);
            }
        }

        void CheckExpression(string value)
        {
            if (Function.IsMatch(PureFunction.Replace(value, "")))
                throw new ForbiddenCleanProject(path + ": forbidden MSBuild property function");
        }
    }
}

internal sealed class ForbiddenCleanProject(string detail) : IOException(detail);
