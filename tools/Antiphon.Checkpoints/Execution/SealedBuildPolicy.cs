using System.Collections;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Hosting;

namespace Antiphon.Checkpoints;

internal static class SealedBuildPolicy
{
    // MSBuild imports environment variables as properties, including dependency selectors such as
    // AntiphonNativePlatforms. Bind the whole inherited input once per run. Never persist its values.
    // An extra miss is preferable to an incomplete list of project and SDK properties.
    internal static string? EnvironmentKey(bool requested, SourceEvidence source, IEnumerable<string> rowIds,
        Func<IDictionary> readEnvironment, bool hasOverrides = false)
    {
        if (!requested || !source.UsesHead || hasOverrides || rowIds.Any(IsFinalRow))
            return null;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<string>();
        foreach (DictionaryEntry variable in readEnvironment())
        {
            // On Unix two differently cased keys can map to the same MSBuild property.
            if (variable.Key is not string key || variable.Value is not string value || !names.Add(key)
                || key.Equals("ANTIPHON_QUALIFICATION_RUN_ID", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ANTIPHON_RC_RUN_EVIDENCE", StringComparison.OrdinalIgnoreCase)
                || key.Equals("ANTIPHON_RC_BUILD_MODE", StringComparison.OrdinalIgnoreCase))
                return null;

            // The linked PwshPrivateCache module initializer replaces this path on every tool launch.
            // Bind its parent, leaving out only the tool's process-private leaf.
            if (key == PwshPrivateCache.VariableName
                && Path.GetFileName(value).StartsWith(PwshPrivateCache.DirectoryPrefix, StringComparison.Ordinal))
                value = Path.GetDirectoryName(value) ?? value;
            entries.Add(key + "=" + value);
        }

        entries.Sort(StringComparer.Ordinal);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', entries))));
    }

    internal static bool IsFinalRow(string id) =>
        id.StartsWith("CP-merge-", StringComparison.OrdinalIgnoreCase)
        || id.StartsWith("CP-invariants-", StringComparison.OrdinalIgnoreCase);
}
