// The nightly and rc client install (2026-12-23). The run reuses client/node_modules when a verified install of the same
// package.json, package-lock.json and node version left it there. Otherwise it runs npm install --no-save in place. It
// never runs npm ci, which deletes node_modules and with it the TypeScript build info and the ESLint cache under
// node_modules/.tmp. An install is verified when the installed tree (npm's node_modules/.package-lock.json) matches the
// lock: every lock entry is installed at its locked version, resolved URL and integrity, and nothing the lock does not list
// is installed. An optional entry may be absent, as another platform's binary is. Without package-lock.json nothing is
// reused. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Text.Json;

namespace Antiphon.Nightly
{
    /// <summary>Whether the nightly client install can reuse node_modules, and the check of an installed tree against the lock.</summary>
    public static class ClientInstallReuse
    {
        /// <summary>The stamp a verified install leaves in client/node_modules.</summary>
        public const string StampName = ".antiphon-install.json";

        /// <summary>The ESLint cache under client/ that the prerequisite lint and lint-client share.</summary>
        public const string LintCache = "node_modules/.tmp/eslintcache";

        /// <summary>npm's arguments for an install in place: the lock's tree, package.json and the lock left as they are, cached packages first.</summary>
        public static readonly string[] InstallArguments = { "install", "--no-save", "--prefer-offline", "--no-audit", "--no-fund" };

        /// <summary>
        /// What a verified install of this client is keyed on: the SHA-256 of package.json and of package-lock.json, and the
        /// node version, asked only when both files exist. Null when either file is missing.
        /// </summary>
        public static string Key(string clientDir, Func<string> nodeVersion)
        {
            var manifest = Path.Combine(clientDir, "package.json");
            var lockFile = Path.Combine(clientDir, "package-lock.json");
            if (!File.Exists(manifest) || !File.Exists(lockFile)) return null;
            return "package.json " + NightlyPaths.FileSha256(manifest) + "; package-lock.json " + NightlyPaths.FileSha256(lockFile)
                + "; node " + (nodeVersion?.Invoke() ?? "").Trim();
        }

        /// <summary>"" when node_modules can be reused for this key; otherwise why not, for the run log.</summary>
        public static string ReuseRefusal(string clientDir, string key)
        {
            if (key == null) return "client/package.json or client/package-lock.json is missing";
            var stamp = Path.Combine(clientDir, "node_modules", StampName);
            if (!File.Exists(stamp)) return "node_modules has no verified install";
            string recorded;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(stamp));
                recorded = document.RootElement.GetProperty("key").GetString();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is JsonException || e is KeyNotFoundException || e is InvalidOperationException)
            {
                return "the install stamp is unreadable";
            }
            if (!string.Equals(recorded, key, StringComparison.Ordinal)) return "package.json, package-lock.json or node changed since the last verified install";
            var differences = TreeDifferences(clientDir, 1);
            return differences.Count == 0 ? "" : "node_modules differs from package-lock.json: " + differences[0];
        }

        /// <summary>How the installed tree differs from package-lock.json, at most limit lines; empty when they agree.</summary>
        public static IReadOnlyList<string> TreeDifferences(string clientDir, int limit = 20)
        {
            var differences = new List<string>();
            var lockFile = Path.Combine(clientDir, "package-lock.json");
            var installedFile = Path.Combine(clientDir, "node_modules", ".package-lock.json");
            if (!File.Exists(lockFile)) return new[] { "package-lock.json is missing" };
            if (!File.Exists(installedFile)) return new[] { "node_modules/.package-lock.json is missing" };
            Dictionary<string, JsonElement> locked, installed;
            JsonDocument lockDocument = null, installedDocument = null;
            try
            {
                try { lockDocument = JsonDocument.Parse(File.ReadAllText(lockFile)); }
                catch (JsonException e) { return new[] { "package-lock.json is not valid JSON: " + e.Message }; }
                try { installedDocument = JsonDocument.Parse(File.ReadAllText(installedFile)); }
                catch (JsonException e) { return new[] { "node_modules/.package-lock.json is not valid JSON: " + e.Message }; }
                locked = Packages(lockDocument);
                installed = Packages(installedDocument);
                foreach (var entry in locked)
                {
                    if (differences.Count >= limit) break;
                    if (entry.Key.Length == 0) continue;
                    if (!installed.TryGetValue(entry.Key, out var actual))
                    {
                        if (!Flag(entry.Value, "optional") && !Flag(entry.Value, "devOptional")) differences.Add(entry.Key + ": locked, not installed");
                        continue;
                    }
                    foreach (var field in new[] { "version", "resolved", "integrity" })
                    {
                        var want = Text(entry.Value, field);
                        var have = Text(actual, field);
                        if (!string.Equals(want, have, StringComparison.Ordinal))
                        {
                            differences.Add(entry.Key + ": " + field + " locked " + Shown(want) + ", installed " + Shown(have));
                            break;
                        }
                    }
                    if (differences.Count < limit && Flag(entry.Value, "link") != Flag(actual, "link")) differences.Add(entry.Key + ": link differs");
                }
                foreach (var entry in installed)
                {
                    if (differences.Count >= limit) break;
                    if (entry.Key.Length > 0 && !locked.ContainsKey(entry.Key)) differences.Add(entry.Key + ": installed, not locked");
                }
            }
            finally
            {
                lockDocument?.Dispose();
                installedDocument?.Dispose();
            }
            return differences;
        }

        /// <summary>Records a verified install of this key in node_modules.</summary>
        public static void WriteStamp(string clientDir, string key) =>
            NightlyTests.WriteAtomicJson(Path.Combine(clientDir, "node_modules", StampName), new OrderedDictionary { { "key", key } });

        /// <summary>Removes the stamp before an install, so an interrupted install is never reused.</summary>
        public static void ClearStamp(string clientDir) => DeleteFile(Path.Combine(clientDir, "node_modules", StampName));

        /// <summary>
        /// Removes the shared ESLint cache after an install: a changed plugin can change results for unchanged files. The
        /// TypeScript build info stays, as it records the compiler version and the content of every declaration file it read.
        /// </summary>
        public static void ClearLintCache(string clientDir) => DeleteFile(Path.Combine(clientDir, LintCache.Replace('/', Path.DirectorySeparatorChar)));

        private static void DeleteFile(string path)
        {
            if (File.Exists(path)) File.Delete(path);
        }

        private static Dictionary<string, JsonElement> Packages(JsonDocument document)
        {
            var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            if (document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("packages", out var packages)
                && packages.ValueKind == JsonValueKind.Object)
                foreach (var package in packages.EnumerateObject()) map[package.Name] = package.Value;
            return map;
        }

        private static string Text(JsonElement entry, string name) =>
            entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : "";

        private static bool Flag(JsonElement entry, string name) =>
            entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

        private static string Shown(string value) => value.Length == 0 ? "(none)" : value;
    }
}
