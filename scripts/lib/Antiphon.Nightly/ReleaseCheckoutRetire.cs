using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Nightly;

/// <summary>Retire only the disposable contents of a settled qualification clone (CARD-2641).</summary>
public sealed class ReleaseCheckoutRetire
{
    public const string Usage = "release-checkout-retire --release-root <absolute-path> [--min-age-hours 48] [--apply <previewToken>]";

    private readonly NightlyHost _host;
    private readonly IFileSystem _files;
    private readonly string _root;
    private readonly int _hours;

    private ReleaseCheckoutRetire(NightlyHost host, IFileSystem files, string root, int hours)
    {
        _host = host;
        _files = files;
        _root = root;
        _hours = hours;
    }

    public static int Run(string[] args, NightlyHost host, IFileSystem files)
    {
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Length; i += 2)
            {
                if (args[i] is not ("--release-root" or "--min-age-hours" or "--apply") ||
                    i + 1 == args.Length || string.IsNullOrWhiteSpace(args[i + 1]) ||
                    !options.TryAdd(args[i], args[i + 1])) throw new ArgumentException();
            }
            if (!options.TryGetValue("--release-root", out var root) || !Literal(root) ||
                !int.TryParse(options.GetValueOrDefault("--min-age-hours", "48"), NumberStyles.None,
                    CultureInfo.InvariantCulture, out var hours)) throw new ArgumentException();
            return new ReleaseCheckoutRetire(host, files, root, Math.Max(24, hours)).Execute(options.GetValueOrDefault("--apply"));
        }
        catch (Exception e) when (e is ArgumentException or FormatException or NotSupportedException or
            IOException or InvalidDataException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception)
        {
            host.Error.WriteLine("Invalid arguments or unreadable release inventory. Usage: " + Usage);
            return 2;
        }
    }

    private sealed record Owner(string Task, string Checkout, string RunId, string Sha, string State, string Log, string Timing, string Coordination,
        string Classification, DateTime? Completed, bool InUse);
    private sealed record Inventory(string[] Paths, Owner[] Owners);
    private sealed record Decision(string Path, string[] RunIds, string Reason, long? Bytes, string Stamp, string[] Outputs)
    {
        public bool Eligible => Reason == null;
    }

    private static string Digest(object value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    private int Execute(string apply)
    {
        var inventory = ReadInventory();
        var rows = inventory.Paths.Select(path => Inspect(path, inventory)).ToArray();
        var token = Digest(new { version = 2, root = _root, hours = _hours, inventory.Owners, rows });
        if (apply != null && apply != token)
        {
            _host.Error.WriteLine("Preview mismatch. Review a fresh preview before applying.");
            return 2;
        }
        // Unix sharing modes are advisory and reparse attributes cannot rule out mounted subtrees.
        if (apply != null && rows.Any(r => r.Eligible) && !OperatingSystem.IsWindows())
        {
            _host.Error.WriteLine("Retirement requires native Windows mount and handle checks.");
            return 2;
        }

        long bytesFreed = 0;
        int cleaned = 0, failed = 0, refused = 0;
        foreach (var preview in rows)
        {
            var row = preview;
            var status = row.Eligible ? "eligible" : "refused";
            long? after = row.Bytes;
            if (apply != null && row.Eligible)
            {
                // Earlier cleans may have taken minutes. Re-read *all* owners, including other runs' evidence roots.
                var current = ReadInventory();
                row = Inspect(row.Path, current);
                if (!row.Eligible || row.Stamp != preview.Stamp || row.Bytes != preview.Bytes ||
                    !row.Outputs.SequenceEqual(preview.Outputs) || !SameInventory(inventory, current))
                {
                    row = row with { Reason = row.Reason ?? "preview-changed" };
                    status = "refused";
                    after = row.Bytes;
                    failed++;
                }
                else
                {
                    var success = Clean(row);
                    var measured = Measure(row.Path);
                    after = measured.Bytes;
                    if (!success || measured.Reason != null)
                    {
                        status = "failed";
                        row = row with { Reason = !success ? "clean-failed" : measured.Reason };
                        failed++;
                    }
                    else
                    {
                        status = "cleaned";
                        cleaned++;
                    }
                    if (after.HasValue) bytesFreed += Math.Max(0, row.Bytes.Value - after.Value);
                }
            }
            if (status == "refused") refused++;
            _host.Out.WriteLine(JsonSerializer.Serialize(new
            {
                path = row.Path, runIds = row.RunIds, status, reason = row.Reason, outputs = row.Outputs,
                bytesBefore = row.Bytes, bytesAfter = after
            }));
        }
        _host.Out.WriteLine(JsonSerializer.Serialize(new
        {
            previewToken = apply == null ? token : null, minAgeHours = _hours, examined = rows.Length,
            eligible = rows.Count(r => r.Eligible), cleaned, refused, failed, bytesFreed
        }));
        return failed == 0 ? 0 : 1;
    }

    private bool Clean(Decision row)
    {
        // Never invoke clean with an empty pathspec. -X can select a whole ignored parent even
        // for a literal file. -x walks through it to the named files. Bound the Windows command line.
        foreach (var batch in row.Outputs.Chunk(64))
        {
            var result = _host.RunGit(row.Path, ["clean", "-fx", "-e", "/.antiphon-nightly-owned",
                "-e", "/.antiphon-release-owned", "-e", "/bin-launcher/", "--",
                .. batch.Select(file => ":(top,literal)" + file)]);
            if (result.ExitCode != 0 || batch.Any(file => _files.File.Exists(Path.Combine(row.Path, file)))) return false;
        }
        return true;
    }

    private static bool SameInventory(Inventory left, Inventory right) =>
        left.Owners.SequenceEqual(right.Owners) && left.Paths.SequenceEqual(right.Paths);

    private static bool Literal(string path) => Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path &&
        Path.TrimEndingDirectorySeparator(path) == path && !path.StartsWith(@"\\", StringComparison.Ordinal) &&
        !path.Split(Path.DirectorySeparatorChar).Any(part => part.EndsWith('.') || part.EndsWith(' ') || part.Contains('~'));

    private static bool Within(string path, string root) => string.Equals(path, root, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    // Check ancestors from the volume down, before opening anything below them.
    private void RequirePlainPath(string path)
    {
        if (!Literal(path)) throw new InvalidDataException();
        var parents = new Stack<string>();
        for (var part = path; part != null; part = Path.GetDirectoryName(part)) parents.Push(part);
        foreach (var part in parents)
        {
            try
            {
                if ((_files.File.GetAttributes(part) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { break; }
        }
    }

    private Inventory ReadInventory()
    {
        RequirePlainPath(_root);
        if (_root == Path.GetPathRoot(_root) || _root.Split(Path.DirectorySeparatorChar).Any(part => Protected(part) || part.ToLowerInvariant() is "evidence" or "state"))
            throw new InvalidDataException();
        var paths = new SortedSet<string>(StringComparer.Ordinal);
        var owners = new List<Owner>();
        foreach (var dir in _files.Directory.GetDirectories(_root).Order(StringComparer.Ordinal))
        {
            var leaf = Path.GetFileName(dir);
            if (leaf.StartsWith("checkout-", StringComparison.Ordinal)) paths.Add(dir);
            if (!Regex.IsMatch(leaf, @"\Atask-[0-9a-f]{8}\z")) continue;
            var launchPath = Path.Combine(dir, "launch-record.json");
            RequirePlainPath(launchPath);
            var launch = RcQualificationRecords.Read(_files, launchPath);
            if (launch.Status == "missing") continue;
            if (!launch.Ok) throw new InvalidDataException();
            var owner = ReadOwner(dir, launch.Record.Value);
            paths.Add(owner.Checkout);
            owners.Add(owner);
        }
        return new Inventory(paths.ToArray(), owners.ToArray());
    }

    private Owner ReadOwner(string task, JsonElement record)
    {
        string Field(string key) => RcQualificationRecords.Str(RcQualificationRecords.Member(record, key)) ?? throw new InvalidDataException();
        var checkout = Field("checkoutRoot");
        var sha = Field("expectedSha");
        var args = RcQualificationRecords.Member(record, "nightlyArguments");
        if (!Path.IsPathFullyQualified(checkout) || args?.ValueKind != JsonValueKind.Array) throw new InvalidDataException();
        var items = args.Value.EnumerateArray().Select(item => RcQualificationRecords.Text(item)).ToArray();
        string Argument(string key, string fallback = null)
        {
            var count = items.Count(item => string.Equals(item, key, StringComparison.OrdinalIgnoreCase) ||
                item.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase));
            if (count == 0 && fallback != null) return fallback;
            var value = QualificationLaunch.ArgumentValue(items, key[1..]);
            if (count != 1 || string.IsNullOrWhiteSpace(value)) throw new InvalidDataException();
            return value;
        }
        if (Argument("-CheckoutRoot", checkout) != checkout || Argument("-ExpectedSha", sha) != sha)
            throw new InvalidDataException();
        var id = Argument("-RunId");
        var state = Argument("-StateRoot");
        var log = Argument("-LogRoot");
        // By default the timing evidence is under LogRoot. A launch can redirect it independently.
        var timing = Argument("-TimingRoot", log);
        var coordination = Argument("-CoordinationRoot", ReleaseGatePublication.DefaultCoordinationRoot);
        RequirePlainPath(state);
        RequirePlainPath(log);
        if (timing != log) RequirePlainPath(timing);
        // The producer's Windows default cannot overlap a Unix preview. Validate all overrides.
        if (coordination != ReleaseGatePublication.DefaultCoordinationRoot || Path.IsPathFullyQualified(coordination))
            RequirePlainPath(coordination);
        var observation = QualificationSupervision.Observation(task, state, 5, _host, _files);
        var classification = observation["runId"]?.ToString() == id ? observation["classification"].ToString() : "unknown";
        DateTime? completed = null;
        if (classification == "completed")
        {
            if (DateTime.TryParse(observation["completedAt"]?.ToString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)) completed = time;
            else classification = "unknown";
        }
        // The supervisor credits completedAt before looking at the lock. Retirement also needs the writers gone.
        var inUse = observation["runLock"]?.ToString() != "missing" || observation["state"]?.ToString() is not ("missing" or "ok") ||
            observation["supervisor"]?.ToString() is not ("absent" or "reused");
        return new Owner(task, checkout, id, sha, state, log, timing, coordination, classification, completed, inUse);
    }

    private bool AmbiguousLocation(string path) => !Literal(path) || Path.GetDirectoryName(Path.GetFullPath(path)) != _root ||
        _files.Directory.Exists(path) && (_files.File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private Decision Inspect(string path, Inventory inventory)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var owners = inventory.Owners.Where(o => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(o.Checkout)), full, StringComparison.OrdinalIgnoreCase)).ToArray();
        var ids = owners.Select(o => o.RunId).ToArray();
        Decision Refuse(string reason) => new(path, ids, reason, null, null, []);
        if (AmbiguousLocation(path) || !Regex.IsMatch(Path.GetFileName(path), @"\Acheckout-[0-9a-f]{8}\z") ||
            owners.Any(o => o.Checkout != path) || !_files.Directory.Exists(path)) return Refuse("path-shape");
        if (owners.Length == 0) return Refuse("no-launch-record");
        var unsettled = owners.FirstOrDefault(o => o.Classification != "completed");
        if (unsettled != null) return Refuse("run-" + unsettled.Classification);
        if (owners.Any(o => o.InUse)) return Refuse("run-in-use");
        var completed = owners.Max(o => o.Completed).Value;
        if ((_host.UtcNow - completed).TotalHours < _hours) return Refuse("too-young");
        if (completed == inventory.Owners.Max(o => o.Completed)) return Refuse("newest-settled");
        if (inventory.Owners.Any(o => Within(o.Log, path) || Within(o.State, path) || Within(o.Timing, path) ||
            Within(o.Coordination, path) || Within(path, o.Coordination)))
            return Refuse("evidence-inside-checkout");
        if (NightlyPaths.IsSharedTree(path) || Within(Environment.CurrentDirectory, path) || Within(AppContext.BaseDirectory, path) ||
            !_files.Directory.Exists(Path.Combine(path, ".git")) ||
            !(_files.File.Exists(Path.Combine(path, ".antiphon-nightly-owned")) || _files.File.Exists(Path.Combine(path, ".antiphon-release-owned"))) ||
            new[] { "GIT_DIR", "GIT_COMMON_DIR", "GIT_INDEX_FILE", "GIT_WORK_TREE", "GIT_ICASE_PATHSPECS",
                "GIT_LITERAL_PATHSPECS", "GIT_GLOB_PATHSPECS", "GIT_NOGLOB_PATHSPECS" }.Any(key => _host.Variables(key) != null))
            return Refuse("not-producer-owned");

        // A launch using an alias could be a second owner of this path.
        if (inventory.Owners.Any(o => o.Checkout != path && AmbiguousLocation(o.Checkout)))
            return Refuse("ambiguous-owner");
        var scan = Measure(path);
        if (scan.Reason != null) return Refuse(scan.Reason);
        var top = _host.RunGit(path, "rev-parse", "--show-toplevel");
        if (top.ExitCode != 0 || top.Output.TrimEnd('\r', '\n').Replace('/', Path.DirectorySeparatorChar) != path)
            return Refuse("not-producer-owned");
        var head = _host.RunGit(path, "rev-parse", "HEAD");
        if (head.ExitCode != 0 || owners.Any(o => !Regex.IsMatch(o.Sha, @"\A[0-9a-fA-F]{40}\z") ||
            !string.Equals(o.Sha, head.Output.Trim(), StringComparison.OrdinalIgnoreCase))) return Refuse("head-moved");
        var status = _host.RunGit(path, "status", "--porcelain", "--ignored", "--untracked-files=all", "-z");
        if (status.ExitCode != 0) return Refuse("tracked-changes");
        // NightlyNativeGit adds a line ending after the NUL-terminated porcelain stream.
        var text = status.Output.TrimEnd('\r', '\n');
        var ignored = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in text.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.StartsWith("?? ", StringComparison.Ordinal)) return Refuse("protected-content");
            if (!entry.StartsWith("!! ", StringComparison.Ordinal)) return Refuse("tracked-changes");
            var file = entry[3..];
            if (!text.EndsWith('\0') || file.Contains('\\') || file.Contains(':') || file.StartsWith('/') ||
                !Literal(Path.Combine(path, file.Replace('/', Path.DirectorySeparatorChar))) ||
                (Regex.IsMatch(file, @"(?:\A|/)(?:evidence|state|\.antiphon/(?:checkpoints|reports))/|\.(?:trx|env|patch|key|pem|pfx)\z",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) && !PackageStateSource(file))) return Refuse("protected-content");
            if (file is ".antiphon-nightly-owned" or ".antiphon-release-owned" ||
                file.StartsWith("bin-launcher/", StringComparison.Ordinal)) continue;
            if (!ignored.Add(file)) return Refuse("protected-content");
        }
        var outputs = ProducerOutputs(path, ignored);
        if (outputs == null) return Refuse("protected-content");
        using var stamp = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        stamp.AppendData(Encoding.UTF8.GetBytes(scan.Stamp));
        foreach (var file in outputs)
        {
            using var input = _files.FileStream.New(Path.Combine(path, file), FileMode.Open, FileAccess.Read, FileShare.None);
            stamp.AppendData(SHA256.HashData(input));
        }
        return new Decision(path, ids, null, scan.Bytes, Convert.ToHexString(stamp.GetHashAndReset()), outputs);
    }

    // These dependencies ship source modules named "state". They still need a locked package below.
    private static bool PackageStateSource(string file) => Regex.IsMatch(file,
        @"\Aclient/node_modules/(?:@tiptap/pm/(?:dist/)?state/index\.(?:ts|js|cjs|d\.ts|d\.cts)|mermaid/dist/diagrams/state/[\w.-]+\.d\.ts)\z");

    // NightlyTests runs npm ci and the Vite build before MSBuild. Keep their artifacts out of
    // both the MSBuild ledger search and the clean list, including any nested bin directories.
    private bool RetainClientOutputs(string path, HashSet<string> ignored)
    {
        var client = ignored.Where(f => f.StartsWith("client/", StringComparison.Ordinal)).ToArray();
        if (client.Length == 0) return true;
        const string modules = "client/node_modules/";
        const string boundary = "/node_modules/";
        const string dist = "client/dist/";
        var packages = new HashSet<string>(StringComparer.Ordinal);
        var shims = new HashSet<string>(StringComparer.Ordinal);
        var resolveFixtures = false;
        var installed = ignored.Contains(modules + ".package-lock.json");
        if (installed)
        {
            JsonElement? Packages(string file) => RcQualificationRecords.Member(
                RcQualificationRecords.Read(_files, Path.Combine(path, file)).Record, "packages");
            var project = Packages("client/package-lock.json");
            var actual = Packages(modules + ".package-lock.json");
            if (project?.ValueKind != JsonValueKind.Object || actual?.ValueKind != JsonValueKind.Object) return false;
            var locked = project.Value.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
            foreach (var entry in actual.Value.EnumerateObject())
            {
                var package = "client/" + entry.Name;
                var version = RcQualificationRecords.Str(RcQualificationRecords.Member(entry.Value, "version"));
                if (!locked.TryGetValue(entry.Name, out var expected) || string.IsNullOrEmpty(version) ||
                    version != RcQualificationRecords.Str(RcQualificationRecords.Member(expected, "version"))) return false;
                if (!ignored.Contains(package + "/package.json")) continue;
                packages.Add(package);
                if (package == modules + "resolve" && version == "1.22.12") resolveFixtures = true;
                if (expected.TryGetProperty("bin", out var bin) && bin.ValueKind == JsonValueKind.Object)
                {
                    var parent = package.LastIndexOf(boundary, StringComparison.Ordinal);
                    if (parent < 0) return false;
                    var directory = package[..(parent + boundary.Length)] + ".bin/";
                    foreach (var command in bin.EnumerateObject()) shims.Add(directory + command.Name);
                }
            }
        }
        foreach (var file in client)
        {
            if (Regex.IsMatch(file, @"(?:^|/)(?:\.env(?:\..*)?|\.npmrc)|\.(?:dll|pdb|cs|csproj|csproj\.FileListAbsolute\.txt)\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
            if (file.StartsWith(dist, StringComparison.Ordinal) && ignored.Contains(dist + "index.html"))
            {
                var asset = file[dist.Length..];
                if (asset == "index.html" || Regex.IsMatch(asset, @"\Aassets/[\w.-]+-[\w-]{8}\.(?:js|css)\z") ||
                    _files.File.Exists(Path.Combine(path, "client", "public", asset))) continue;
            }
            if (!installed || !file.StartsWith(modules, StringComparison.Ordinal)) return false;
            var name = file[modules.Length..];
            if (name is ".package-lock.json" or ".tmp/tsconfig.app.tsbuildinfo" or ".tmp/tsconfig.node.tsbuildinfo" or ".tmp/eslintcache" ||
                Regex.IsMatch(name, @"\A\.vite/vitest/[0-9a-f]{40}/(?:results\.json|deps[\w-]*/[@\w.-]+\.(?:js|map|json))\z")) continue;
            // resolve ships these two empty test files inside simulated installations.
            if (resolveFixtures && name is ("resolve/test/resolver/symlinked/_/node_modules/foo.js" or
                "resolve/test/shadowed_core/node_modules/util/index.js") &&
                _files.FileInfo.New(Path.Combine(path, file)).Length == 0) continue;

            // Every nested installation needs its own locked owner, including its local .bin commands.
            var root = modules;
            int nested;
            while ((nested = name.IndexOf(boundary, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                if (!packages.Contains(root + name[..nested])) return false;
                root = file[..(root.Length + nested + boundary.Length)];
                name = file[root.Length..];
            }
            var shim = Regex.Match(name, @"\A(\.bin/[\w-]+)(?:\.cmd|\.ps1)?\z");
            if (shim.Success && shims.Contains(root + shim.Groups[1].Value)) continue;
            var match = Regex.Match(name, @"\A(?:@[^/]+/)?[^/]+(?=/)");
            if (!match.Success || !packages.Contains(root + match.Value)) return false;
        }
        ignored.ExceptWith(client);
        return true;
    }

    // A directory name and .gitignore alone confer no deletion authority. Intersect Git's
    // ignored files with the project's MSBuild inventory. Never use a ledger line as a path to open.
    private string[] ProducerOutputs(string path, HashSet<string> ignored)
    {
        if (!RetainClientOutputs(path, ignored)) return null;
        var recorded = new HashSet<string>(StringComparer.Ordinal);
        var retained = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ignored.Where(f => f.EndsWith(".csproj.FileListAbsolute.txt", StringComparison.Ordinal)))
        {
            var list = Regex.Match(file, @"\A(?<dir>(?:[\w.-]+/)*)obj/(?:Debug|Release)/net(?<version>\d+\.\d+)[\w.-]*/(?<project>[\w.-]+\.csproj)\.FileListAbsolute\.txt\z");
            if (!list.Success) return null;
            var dir = list.Groups["dir"].Value;
            var project = list.Groups["project"].Value;
            if (!_files.File.Exists(Path.Combine(path, dir, project))) return null;
            retained.Add(file);
            foreach (var name in new[] { "project.assets.json", "project.nuget.cache", project + ".nuget.dgspec.json",
                project + ".nuget.g.props", project + ".nuget.g.targets" })
                retained.Add(dir + "obj/" + name);
            // The SDK writes these intermediates without putting them in FileListAbsolute.
            var framework = file[..(file.LastIndexOf('/') + 1)];
            var stem = Path.GetFileNameWithoutExtension(project);
            foreach (var name in new[] { stem + ".assets.cache", stem + ".GlobalUsings.g.cs", project + ".BuildWithSkipAnalyzers",
                ".NETCoreApp,Version=v" + list.Groups["version"].Value + ".AssemblyAttributes.cs", "apphost.exe" })
                retained.Add(framework + name);
            var prefix = Path.GetFullPath(Path.Combine(path, dir));
            var bin = Path.Combine(prefix, "bin") + Path.DirectorySeparatorChar;
            var obj = Path.Combine(prefix, "obj") + Path.DirectorySeparatorChar;
            foreach (var line in _files.File.ReadLines(Path.Combine(path, file)))
            {
                if (line.StartsWith(bin, StringComparison.Ordinal)) recorded.Add(line);
                if (line.StartsWith(obj, StringComparison.Ordinal)) retained.Add(Path.GetRelativePath(path, line).Replace('\\', '/'));
            }
        }
        var outputs = new List<string>();
        foreach (var file in ignored)
        {
            if (retained.Contains(file)) continue;
            if (!recorded.Contains(Path.GetFullPath(file, path))) return null;
            if (Path.GetExtension(file) is ".dll" or ".pdb")
            {
                // At most 64 literal arguments per call, including quoting and the pathspec prefix.
                if (file.Length > 440 || !_files.File.Exists(Path.Combine(path, file))) return null;
                outputs.Add(file);
            }
        }
        return outputs.Order(StringComparer.Ordinal).ToArray();
    }

    private static bool Protected(string name) => Regex.IsMatch(name,
        @"\A(?:\.git|state-[0-9a-f]{8}|task-[0-9a-f]{8}|candidates|logs|database|databases|pgdata|pg_version|(?:native-)?run\.lock|last-run\.json|own-last-run\.json|launch-record\.json)\z|\.(?:db[3]?|sqlite[3]?|mdf|ldf|ndf)(?:-wal|-shm|-journal)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Windows FileStream rejects directories. Ask for FILE_LIST_DIRECTORY with no sharing, OPEN_EXISTING,
    // FILE_FLAG_BACKUP_SEMANTICS and FILE_FLAG_OPEN_REPARSE_POINT. Close the probe before enumeration.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    private (long? Bytes, string Stamp, string Reason) Measure(string path)
    {
        try
        {
            RequirePlainPath(path);
            long bytes = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var pending = new Stack<IDirectoryInfo>();
            pending.Push(_files.DirectoryInfo.New(path));
            while (pending.TryPop(out var directory))
            {
                if (OperatingSystem.IsWindows())
                {
                    using var handle = CreateFileW(@"\\?\" + directory.FullName, 1, 0, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                    if (handle.IsInvalid) return (null, null, "held-or-unreadable");
                }
                foreach (var entry in directory.GetFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal))
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0) return (null, null, "path-shape");
                    var relative = Path.GetRelativePath(path, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                    var gitMetadata = relative == ".git" || relative.StartsWith(".git/", StringComparison.Ordinal);
                    if (relative is ".git/worktrees" or ".git/commondir" || !gitMetadata && Protected(entry.Name))
                        return (null, null, "protected-content");
                    if (entry is IDirectoryInfo child) pending.Push(child);
                    else
                    {
                        using var probe = _files.FileStream.New(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.None);
                        bytes += probe.Length;
                    }
                    if (!gitMetadata)
                        hash.AppendData(Encoding.UTF8.GetBytes($"{relative}\0{entry.LastWriteTimeUtc.Ticks}\0{bytes}\0"));
                }
            }
            return (bytes, Convert.ToHexString(hash.GetHashAndReset()), null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return (null, null, "held-or-unreadable"); }
    }
}
