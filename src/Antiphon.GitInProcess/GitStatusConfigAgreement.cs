using System.Collections.Concurrent;
using System.Diagnostics;
using LibGit2Sharp;

namespace Antiphon.GitInProcess;

/// <summary>
/// Whether libgit2 and a git child read the same values for the config that decides a working-tree status:
/// line endings (libgit2's where the child sets none, see <see cref="LibGit2LineEndings"/>), ignore and attribute files, case and mode handling, fsmonitor, sparse and split indexes.
/// libgit2 always reads this process's system, XDG and global files and none of git's environment overrides
/// (GIT_CONFIG_NOSYSTEM, GIT_CONFIG_GLOBAL, GIT_CONFIG_COUNT, <c>-c</c>), while a runner may isolate its
/// children with them. So libgit2 may answer a status only where, key by key, its merged value equals the
/// value the child would use: the child's own system/global/command values, asked of git once per distinct
/// config environment (and again whenever one of those files changes), with the repository's local and
/// worktree levels between global and command, as git orders them.
/// </summary>
internal static class GitStatusConfigAgreement
{
    /// <summary>
    /// Keys whose value can change a status or ls-files --others verdict. Not core.longpaths: it only decides
    /// whether git can open a long path, and libgit2 fails on one whatever its value, so git answers anyway.
    /// </summary>
    internal static readonly string[] Keys =
    [
        "core.autocrlf", "core.eol", "core.excludesfile", "core.attributesfile", "core.ignorecase", "core.filemode",
        "core.symlinks", "core.trustctime", "core.checkstat", "core.precomposeunicode", "core.fsmonitor",
        "core.splitindex", "core.sparsecheckout", "core.sparsecheckoutcone", "core.worktree",
        "core.bare", "core.protectntfs", "index.sparse", "index.version", "extensions.worktreeconfig",
    ];
    // Also listed from the child, never compared (libgit2 reads none of them), for ChildValue: status.renames and
    // diff.renames, whose copies value the porcelain listing refuses, and attr.tree, which every status refuses.
    // A relative core.excludesFile needs no refusal: libgit2 resolves it from the work tree, as git does
    // (relative-excludes-file in LibGit2VsGitWorkingTreeVerdictTests).

    /// <summary>
    /// Line-ending keys where libgit2's value stands when the git child sets none (owner, 2026-11-29). The working
    /// trees were checked out by children that inherit this process's config, Git for Windows' system
    /// core.autocrlf=true included; the runner's isolated inspection child drops the system file for safety (no
    /// helpers, hooks or redirects), not to change line endings, so its unset value is not the one to match. A child
    /// that sets one of them itself (command, local, global or system level) must still agree.
    /// </summary>
    internal static readonly HashSet<string> LibGit2LineEndings = new(StringComparer.OrdinalIgnoreCase)
    {
        "core.autocrlf", "core.eol",
    };

    private static readonly HashSet<string> BoolKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "core.ignorecase", "core.filemode", "core.symlinks", "core.trustctime", "core.precomposeunicode",
        "core.splitindex", "core.sparsecheckout", "core.sparsecheckoutcone", "core.bare",
        "core.protectntfs", "index.sparse", "extensions.worktreeconfig",
    };

    private static readonly string[] EnvironmentNames =
    [
        "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH", "XDG_CONFIG_HOME", "APPDATA", "PROGRAMDATA", "PATH",
        "GIT_CONFIG", "GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM", "GIT_CONFIG_NOSYSTEM", "GIT_CONFIG_PARAMETERS",
        "GIT_CONFIG_COUNT", "GIT_ATTR_NOSYSTEM",
    ];

    private sealed record ChildConfig(
        IReadOnlyDictionary<string, string> Inherited, IReadOnlyDictionary<string, string> Command,
        (string Path, long Length, DateTime Written)[] Stamps, string? DefaultIgnore, string? DefaultAttributes,
        string? SystemAttributes, bool SystemAttributesKnown, DateTime AskedUtc);

    private static readonly ConcurrentDictionary<string, ChildConfig> Views = new(StringComparer.Ordinal);
    private const int ViewLimit = 256;

    /// <summary>
    /// True when every status key agrees. <paramref name="childEnvironment"/> is the child's whole environment
    /// (null: this process's); <paramref name="overrides"/> are <c>-c key=value</c> pairs on the command itself.
    /// </summary>
    public static bool Agrees(Configuration config, IReadOnlyDictionary<string, string?>? childEnvironment,
        IReadOnlyList<KeyValuePair<string, string>> overrides)
        => Disagreement(config, childEnvironment, overrides) is null;

    /// <summary>Null when every status key agrees, otherwise what differs (for tests and diagnostics).</summary>
    internal static string? Disagreement(Repository repo, IReadOnlyDictionary<string, string?>? childEnvironment,
        IReadOnlyList<KeyValuePair<string, string>> overrides)
    {
        if (InProcessGitReads.ConfigOf(repo) is not { } view) return "per-worktree config is in play";
        try { return Disagreement(view.Config, childEnvironment, overrides); }
        finally { if (view.Owned) view.Config.Dispose(); }
    }

    /// <summary>
    /// As above, against <paramref name="config"/>: the repository's config as git reads it
    /// (<c>InProcessGitReads.ConfigOf</c>, never a linked worktree's <c>Repository.Config</c>).
    /// </summary>
    internal static string? Disagreement(Configuration config, IReadOnlyDictionary<string, string?>? childEnvironment,
        IReadOnlyList<KeyValuePair<string, string>> overrides)
    {
        string? Env(string name) => childEnvironment is null ? Environment.GetEnvironmentVariable(name)
            : childEnvironment.TryGetValue(name, out var v) ? v : null;
        foreach (var name in new[] { "GIT_CONFIG_PARAMETERS", "GIT_CONFIG", "GIT_ATTR_NOSYSTEM" })
            if (!string.IsNullOrEmpty(Env(name))) return name + " is set";
        var child = View(Env);
        if (child is null) return "git could not list the child's config";
        var command = new Dictionary<string, string>(child.Command, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in overrides) command[key] = value;
        var entries = new Entries(config);
        foreach (var key in Keys)
        {
            var wanted = Resolved(entries, command, child, key);
            if (wanted is null && LibGit2LineEndings.Contains(key)) continue;
            var seen = entries.Get(key);
            if (!Same(key, wanted, seen)) return $"{key}: git child '{wanted}', libgit2 '{seen}'";
        }
        // Unset excludesFile/attributesFile: both read a default file beside their XDG config.
        if (command.ContainsKey("core.excludesfile") is false && !entries.Has("core.excludesfile")
            && !SameDefault(child.DefaultIgnore, "ignore"))
            return "default ignore file differs: " + child.DefaultIgnore;
        if (command.ContainsKey("core.attributesfile") is false && !entries.Has("core.attributesfile")
            && !SameDefault(child.DefaultAttributes, "attributes"))
            return "default attributes file differs: " + child.DefaultAttributes;
        return null;
    }

    /// <summary>The value the git child resolves for <paramref name="key"/>: command, then worktree and local, then inherited.</summary>
    private static string? Resolved(Entries config, IReadOnlyDictionary<string, string> command, ChildConfig child, string key) =>
        command.TryGetValue(key, out var c) ? c
        : config.Get(key, ConfigurationLevel.Worktree) ?? config.Get(key, ConfigurationLevel.Local)
          ?? (child.Inherited.TryGetValue(key, out var i) ? i : null);

    /// <summary>
    /// The git child's value for <paramref name="key"/> (one the agreement lists from the child): Known false when the
    /// child's config cannot be listed, so a caller can refuse rather than read a failure as unset. The probe runs
    /// outside the repository, so an includeIf that matches only there is libgit2's merged value to show.
    /// </summary>
    internal static (bool Known, string? Value) ChildValue(Configuration config, IReadOnlyDictionary<string, string?>? childEnvironment,
        IReadOnlyList<KeyValuePair<string, string>> overrides, string key)
    {
        string? Env(string name) => childEnvironment is null ? Environment.GetEnvironmentVariable(name)
            : childEnvironment.TryGetValue(name, out var v) ? v : null;
        if (View(Env) is not { } child) return (false, null);
        var command = new Dictionary<string, string>(child.Command, StringComparer.OrdinalIgnoreCase);
        foreach (var (k, value) in overrides) command[k] = value;
        return (true, Resolved(new Entries(config), command, child, key));
    }

    /// <summary>
    /// The configuration's entries, listed once: LibGit2Sharp takes a snapshot of every file for each
    /// <c>Configuration.Get</c>, and an agreement asks for some sixty. As Get answers: the last value of a level, and
    /// across levels the highest one's.
    /// </summary>
    internal sealed class Entries
    {
        private readonly Dictionary<string, List<(ConfigurationLevel Level, string? Value)>> _values = new(StringComparer.OrdinalIgnoreCase);

        public Entries(Configuration config)
        {
            foreach (var entry in config)
            {
                if (!_values.TryGetValue(entry.Key, out var values)) _values[entry.Key] = values = [];
                var at = values.FindIndex(value => value.Level == entry.Level);
                if (at < 0) values.Add((entry.Level, entry.Value));
                else values[at] = (entry.Level, entry.Value);
            }
        }

        public bool Has(string key) => _values.ContainsKey(key);
        public string? Get(string key) => _values.TryGetValue(key, out var values) ? values.MaxBy(value => value.Level).Value : null;
        public string? Get(string key, ConfigurationLevel level) =>
            _values.TryGetValue(key, out var values) ? values.Find(value => value.Level == level).Value : null;
    }

    private static bool Same(string key, string? wanted, string? seen)
    {
        // The inspection child's hardening spells two defaults out: core.fsmonitor=false is git's unset value, and an
        // excludes or attributes file on the null device reads no patterns, as libgit2's unset one does where its
        // default file beside the XDG config does not exist.
        if (seen is null && wanted is not null)
        {
            if (key == "core.fsmonitor" && Bool(wanted) is false) return true;
            if (key is "core.attributesfile" or "core.excludesfile" && IsNullDevice(wanted))
                return SameDefault(null, key == "core.attributesfile" ? "attributes" : "ignore");
        }
        if (wanted is null || seen is null) return wanted is null && seen is null;
        if (wanted.StartsWith('~') || seen.StartsWith('~')) return false; // expanded against different homes
        if (BoolKeys.Contains(key)) return Bool(wanted) is { } w && Bool(seen) is { } s && w == s;
        return string.Equals(wanted.Trim(), seen.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNullDevice(string value) =>
        OperatingSystem.IsWindows() ? string.Equals(value.Trim(), "NUL", StringComparison.OrdinalIgnoreCase) : value.Trim() == "/dev/null";

    private static bool? Bool(string value) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "yes" or "on" or "1" => true,
        "false" or "no" or "off" or "0" or "" => false,
        _ => null,
    };

    /// <summary>The child's default file agrees with libgit2's when it is the same file, or neither exists.</summary>
    private static bool SameDefault(string? childFile, string name)
    {
        var mine = GlobalSettings.GetConfigSearchPaths(ConfigurationLevel.Xdg)
            .Where(p => !string.IsNullOrEmpty(p)).Select(p => Path.GetFullPath(Path.Combine(p, name))).ToArray();
        if (childFile is not null && mine.Any(p => GitText.PathsEqual(p, childFile))) return true;
        return (childFile is null || !File.Exists(childFile)) && !mine.Any(File.Exists);
    }

    /// <summary>
    /// The childs attribute files outside the repository: its system file (<c>git var GIT_ATTR_SYSTEM</c>, none under
    /// GIT_ATTR_NOSYSTEM) and its default global file beside its XDG config. Null when git could not be asked
    /// (<see cref="WorkTreeConversion"/> then leaves the status to git).
    /// </summary>
    internal static (string? System, string? DefaultGlobal)? AttributeFiles(IReadOnlyDictionary<string, string?>? childEnvironment)
    {
        string? Env(string name) => childEnvironment is null ? Environment.GetEnvironmentVariable(name)
            : childEnvironment.TryGetValue(name, out var v) ? v : null;
        if (View(Env) is not { SystemAttributesKnown: true } view) return null;
        return (string.IsNullOrEmpty(Env("GIT_ATTR_NOSYSTEM")) ? view.SystemAttributes : null, view.DefaultAttributes);
    }

    private static ChildConfig? View(Func<string, string?> env)
    {
        var signature = string.Join('\0', EnvironmentNames.Select(n => n + "=" + env(n)))
            + '\0' + string.Join('\0', Enumerable.Range(0, int.TryParse(env("GIT_CONFIG_COUNT"), out var n) ? Math.Min(n, 64) : 0)
                .Select(i => env("GIT_CONFIG_KEY_" + i) + "=" + env("GIT_CONFIG_VALUE_" + i)));
        if (Views.TryGetValue(signature, out var cached) && Fresh(cached)) return cached;
        var view = Ask(env);
        if (view is not null && (Views.Count < ViewLimit || Views.ContainsKey(signature))) Views[signature] = view;
        return view;
    }

    private static bool Fresh(ChildConfig view) => view.Stamps.All(s => Stamp(s.Path) == s)
        && (view.SystemAttributesKnown || DateTime.UtcNow - view.AskedUtc < UnknownRetry);

    private static (string Path, long Length, DateTime Written) Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? (path, info.Length, info.LastWriteTimeUtc) : (path, -1, default);
    }

    /// <summary>git's own non-repository config for the status keys, under the child's environment.</summary>
    private static ChildConfig? Ask(Func<string, string?> env)
    {
        var probeDirectory = Path.Combine(Path.GetTempPath(), "antiphon-git-config-probe");
        Directory.CreateDirectory(probeDirectory);
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = probeDirectory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
        };
        start.Environment.Clear();
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string k && env(k) is { } v) start.Environment[k] = v;
        foreach (var name in EnvironmentNames) if (env(name) is { } v) start.Environment[name] = v;
        if (int.TryParse(env("GIT_CONFIG_COUNT"), out var count))
            for (var i = 0; i < count; i++)
            {
                start.Environment["GIT_CONFIG_KEY_" + i] = env("GIT_CONFIG_KEY_" + i);
                start.Environment["GIT_CONFIG_VALUE_" + i] = env("GIT_CONFIG_VALUE_" + i);
            }
        start.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(probeDirectory);
        foreach (var arg in new[] { "config", "--show-origin", "--show-scope", "-z", "--get-regexp", "^((core|index|extensions)\\.|status\\.renames$|diff\\.renames$|attr\\.tree$)" })
            start.ArgumentList.Add(arg);
        if (Run(start) is not ({ } output, 0 or 1)) return null;
        var (systemAttributes, systemKnown) = SystemAttributesFile(start);

        var inherited = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var command = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var origins = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var fields = output.Split('\0');
        for (var i = 0; i + 2 < fields.Length; i += 3)
        {
            var (scope, origin, entry) = (fields[i], fields[i + 1], fields[i + 2]);
            var newline = entry.IndexOf('\n');
            var key = newline < 0 ? entry : entry[..newline];
            var value = newline < 0 ? "true" : entry[(newline + 1)..]; // a bare key is boolean true
            if (scope is "local" or "worktree") continue; // libgit2 reads those itself
            (scope == "command" ? command : inherited)[key] = value;
            if (origin.StartsWith("file:", StringComparison.Ordinal)) origins.Add(Path.GetFullPath(origin[5..]));
        }
        var home = env("HOME") ?? env("USERPROFILE");
        var xdg = env("XDG_CONFIG_HOME") is { Length: > 0 } x ? Path.Combine(x, "git")
            : home is null ? null : Path.Combine(home, ".config", "git");
        // Files that could start to matter: the child's global files and the system file, even while absent.
        if (env("GIT_CONFIG_GLOBAL") is { Length: > 0 } global) origins.Add(Path.GetFullPath(global));
        else
        {
            if (home is not null) origins.Add(Path.GetFullPath(Path.Combine(home, ".gitconfig")));
            if (xdg is not null) origins.Add(Path.GetFullPath(Path.Combine(xdg, "config")));
        }
        if (env("GIT_CONFIG_SYSTEM") is { Length: > 0 } system) origins.Add(Path.GetFullPath(system));
        var stamps = origins.Where(p => !p.EndsWith("NUL", StringComparison.OrdinalIgnoreCase) && p != "/dev/null")
            .Select(Stamp).ToArray();
        return new ChildConfig(inherited, command, stamps,
            xdg is null ? null : Path.GetFullPath(Path.Combine(xdg, "ignore")),
            xdg is null ? null : Path.GetFullPath(Path.Combine(xdg, "attributes")), systemAttributes, systemKnown,
            DateTime.UtcNow);
    }

    /// <summary>
    /// The child's system attributes file: <c>git var GIT_ATTR_SYSTEM</c> (git 2.42+). Unknown otherwise: an older git's
    /// file depends on how it was built (prefix, sysconfdir), so its statuses stay with git; a view with an unknown
    /// file is asked again after <see cref="UnknownRetry"/>.
    /// </summary>
    private static (string? File, bool Known) SystemAttributesFile(ProcessStartInfo start)
    {
        start.ArgumentList.Clear();
        foreach (var arg in new[] { "var", "GIT_ATTR_SYSTEM" }) start.ArgumentList.Add(arg);
        var probe = Run(start);
        if (probe is ({ } named, 0) && named.Trim() is { Length: > 0 } trimmed) return (Path.GetFullPath(trimmed), true);
        return (null, false);
    }

    private static readonly TimeSpan UnknownRetry = TimeSpan.FromMinutes(1);

    /// <summary>gits stdout and exit code, or null when it could not be asked (<see cref="GitProbeConsole.Run"/>).</summary>
    private static (string Output, int Exit)? Run(ProcessStartInfo start) => GitProbeConsole.Run(start);
}
