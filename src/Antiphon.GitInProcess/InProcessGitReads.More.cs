using System.Text;
using Antiphon.Server.Application.Dtos;
using LibGit2Sharp;

namespace Antiphon.GitInProcess;

/// <summary>
/// More read-only commands answered in process (same contract as the rest of <see cref="InProcessGitReads"/>: git's
/// exact output for the success shape, null for anything else so git runs):
/// <list type="bullet">
/// <item><c>ls-remote --refs --exit-code &lt;local path&gt; &lt;ref&gt;...</c>: the refs a local-path remote advertises
/// (what <c>git-upload-pack</c> would list), tail-matched as ls-remote matches them. URL remotes stay with git
/// (credential helpers, transports, proxies), as do glob patterns and remotes that hide refs.</item>
/// <item><c>for-each-ref --format=…</c> (refname and objectname in either order, refname alone, or refname, objectname
/// and symref) with literal prefix patterns or none, sorted by name as git sorts them.</item>
/// <item><c>diff-tree --no-commit-id --raw -r -z --no-abbrev --no-ext-diff --no-textconv --find-renames A B --</c>
/// when no rename can be found (no path is both added and deleted), from a walk of the two trees.</item>
/// <item><c>diff-tree --root --no-commit-id --name-only --no-renames -r -z &lt;commit oid&gt;</c> for a root or
/// one-parent commit, from the same walk.</item>
/// <item><c>ls-tree -r -z [--full-tree] &lt;commit or tree oid&gt;</c>, from a walk of the tree.</item>
/// </list>
/// </summary>
internal static partial class InProcessGitReads
{
    private static readonly char[] GlobCharacters = ['*', '?', '[', '\\'];

    private static LandingGitResult? LsRemote(IReadOnlyList<string> a)
    {
        if (a.Count < 4 || a[1] != "--refs") return null;
        // Without --exit-code, no match is exit 0 and no output.
        var exitCode = a[2] == "--exit-code";
        var at = exitCode ? 3 : 2;
        // An optional "--" only ends the options: ls-remote --refs --exit-code -- <endpoint> <ref>... is the same read.
        if (a[at] == "--") at++;
        if (a.Count < at + 2) return null;
        var endpoint = a[at];
        var patterns = a.Skip(at + 1).ToList();
        if (patterns.Any(p => p.Length == 0 || p.StartsWith('-') || p.IndexOfAny(GlobCharacters) >= 0)) return null;
        if (endpoint.Contains("://", StringComparison.Ordinal) || !Path.IsPathFullyQualified(endpoint)
            || !Directory.Exists(endpoint))
            return null;
        try
        {
            using var remote = new Repository(endpoint);
            if (Unusual(remote) || HidesRefs(remote)) return null;
            var lines = new List<(string Name, string Sha)>();
            foreach (var reference in remote.Refs)
            {
                var name = reference.CanonicalName;
                if (!name.StartsWith("refs/", StringComparison.Ordinal)) continue;
                // ls-remote matches "/<ref>" against "*/<pattern>": the pattern is the whole name or a tail after a '/'.
                if (!patterns.Any(p => name == p || name.EndsWith("/" + p, StringComparison.Ordinal))) continue;
                if (reference.ResolveToDirectReference()?.TargetIdentifier is not { } sha || !GitText.IsOid(sha)) return null;
                lines.Add((name, sha));
            }
            if (lines.Count == 0) return exitCode ? Exit(2) : Ok("");
            var output = new StringBuilder();
            foreach (var (name, sha) in lines.OrderBy(l => l.Name, StringComparer.Ordinal))
                output.Append(sha).Append('\t').Append(name).Append('\n');
            return Ok(output.ToString());
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
        {
            return null;
        }
    }

    /// <summary>uploadpack.hideRefs / transfer.hideRefs change what the remote advertises: git's to apply.</summary>
    private static bool HidesRefs(Repository remote) =>
        remote.Config.Any(e => e.Key.Equals("uploadpack.hiderefs", StringComparison.OrdinalIgnoreCase)
            || e.Key.Equals("transfer.hiderefs", StringComparison.OrdinalIgnoreCase));

    private static LandingGitResult? MoreAnswer(Repository repo, IReadOnlyList<string> a) => a[0] switch
    {
        "for-each-ref" => ForEachRefContains(repo, a) ?? ForEachRef(repo, a),
        "diff-tree" => DiffTree(repo, a),
        "ls-tree" => a is ["ls-tree", "-z", _, "--", _] ? LsTreePath(repo, a[2], a[4]) : LsTree(repo, a),
        "cat-file" when a is ["cat-file", "-s", var spec] => BlobAt(repo, spec) is { } sized ? Ok(sized.Size + "\n") : null,
        "cat-file" => CatFileExists(repo, a),
        "show" => BlobAt(repo, a[1]) is { } shown ? Ok(StdoutText(shown)) : null,
        _ => null,
    };

    /// <summary>
    /// The blob <c>&lt;full commit or tree id&gt;:./&lt;path&gt;</c> names, read at a checkout root (the caller's check):
    /// the path is a plain relative one (no empty, ".", ".." or backslash component) and every tree on the way was
    /// stored canonically. Null (git answers) for anything else: another spelling, a missing path, a tree or a link.
    /// </summary>
    private static Blob? BlobAt(Repository repo, string spec)
    {
        var colon = spec.IndexOf(':');
        if (colon != 40 || !GitText.IsOid(spec[..colon]) || !spec[(colon + 1)..].StartsWith("./", StringComparison.Ordinal)) return null;
        var path = spec[(colon + 3)..];
        if (!PlainPath(path) || TreeOf(repo, spec[..colon]) is not { } tree) return null;
        return Entry(tree, path) is { TargetType: TreeEntryTargetType.Blob, Mode: Mode.NonExecutableFile or Mode.ExecutableFile } entry
            ? (Blob)entry.Target : null;
    }

    /// <summary>
    /// The raw bytes <c>git show &lt;full commit or tree id&gt;:./&lt;path&gt;</c> run in <paramref name="repository"/> would
    /// write for a regular blob (<see cref="BlobAt"/>), read at a checkout root. True with the bytes, or with null when
    /// the blob is larger than <paramref name="maxBytes"/>; false (run git) for anything else.
    /// </summary>
    internal static bool TryShowBlobBytes(string repository, string spec, long maxBytes, out byte[]? bytes)
    {
        bytes = null;
        if (!Enabled) return false;
        try
        {
            using var repo = new Repository(repository);
            if (Unusual(repo) || InsideWorkTree(repo, repository) is null || BlobAt(repo, spec) is not { } blob) return false;
            if (blob.Size > maxBytes) return true;
            using var stream = blob.GetContentStream();
            using var copy = new MemoryStream((int)blob.Size);
            stream.CopyTo(copy);
            bytes = copy.ToArray();
            return true;
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
        {
            bytes = null;
            return false;
        }
    }

    /// <summary>The entry at <paramref name="path"/>, every tree read on the way canonical; null when absent or not.</summary>
    private static TreeEntry? Entry(Tree tree, string path)
    {
        var parts = path.Split('/');
        for (var i = 0; ; i++)
        {
            if (!Canonical(tree)) return null;
            var entry = tree[parts[i]];
            if (entry is null || i == parts.Length - 1) return entry;
            if (entry.TargetType != TreeEntryTargetType.Tree) return null;
            tree = (Tree)entry.Target;
        }
    }

    private static bool PlainPath(string path) =>
        path.Length > 0 && !path.Contains('\\') && !path.Any(c => c < 0x20 || c == 0x7f || c is '*' or '?' or '[')
        && !path.StartsWith(':') && path.Split('/').All(p => p.Length > 0 && p is not ("." or ".."));

    /// <summary>A blob's bytes as the process path reads git's stdout: UTF-8, with a byte-order mark honoured as
    /// <c>Process</c>'s reader honours it.</summary>
    private static string StdoutText(Blob blob)
    {
        using var reader = new StreamReader(blob.GetContentStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// <c>ls-tree -z &lt;full id&gt; -- &lt;path&gt;</c> at a checkout root for a plain path (no glob or pathspec magic, so
    /// --literal-pathspecs reads it the same): the one entry at that path as git prints it, or nothing (exit 0) when no
    /// entry is there. Every tree on the way must be stored canonically (<see cref="Canonical"/>).
    /// </summary>
    private static LandingGitResult? LsTreePath(Repository repo, string rev, string path)
    {
        if (!GitText.IsOid(rev) || rev.Length != 40 || !PlainPath(path) || TreeOf(repo, rev) is not { } tree) return null;
        var parts = path.Split('/');
        var current = tree;
        for (var i = 0; i < parts.Length; i++)
        {
            if (!Canonical(current)) return null;
            var entry = current[parts[i]];
            if (entry is null) return Ok("");
            if (i == parts.Length - 1)
            {
                var type = entry.TargetType switch
                {
                    TreeEntryTargetType.Tree => "tree",
                    TreeEntryTargetType.GitLink => "commit",
                    _ => "blob",
                };
                return Ok(ModeText(entry) + " " + type + " " + entry.Target.Sha + "\t" + path + "\0");
            }
            if (entry.TargetType != TreeEntryTargetType.Tree) return Ok("");
            current = (Tree)entry.Target;
        }
        return null;
    }

    /// <summary>
    /// <c>cat-file -e &lt;full id&gt;</c> and <c>cat-file -e &lt;full id&gt;^{commit}</c>: exit 0, no output, for an
    /// object that is present (and, with the peel, is or peels to a commit). An absent object, or one that does not
    /// peel to a commit, is git's exit code (1 without the peel, 128 with it) unless the repository may be a partial
    /// clone, where git would lazily fetch it. An abbreviated id or a ref name is git's.
    /// </summary>
    private static LandingGitResult? CatFileExists(Repository repo, IReadOnlyList<string> a)
    {
        if (a is not ["cat-file", "-e", var spec]) return null;
        var peel = spec.EndsWith("^{commit}", StringComparison.Ordinal);
        var id = peel ? spec[..^"^{commit}".Length] : spec;
        if (!GitText.IsOid(id)) return null;
        // Read as an object id only (PlainId: a ref of that hex name is git's, which warns), and without the peel only
        // the object database's index is asked, as git reads only the header: no whole blob is inflated.
        if (PlainId(repo, id) is not { } oid) return null;
        if (!peel)
            return repo.ObjectDatabase.Contains(oid) ? Ok("") : MayBePartialClone(repo) ? null : Exit(1);
        GitObject? peeled = repo.Lookup(oid);
        while (peeled is TagAnnotation tag) peeled = tag.Target;
        if (peeled is LibGit2Sharp.Commit) return Ok("");
        return peeled is null && MayBePartialClone(repo) ? null : Exit(128);
    }

    /// <summary>A repository whose config names a promisor remote or a partial-clone filter fetches missing objects
    /// on demand; an object's absence there is git's to decide. Read from the common config file's text; a config that
    /// includes another file or turns on per-worktree config (where such a key could also live) is treated as one.</summary>
    private static bool MayBePartialClone(Repository repo)
    {
        if (CommonDirectory(repo.Info.Path) is not { } common) return true;
        var config = Path.Combine(common, "config");
        if (!File.Exists(config)) return false;
        string text;
        // Shared for delete/replace: git commits config.lock by renaming it over config, which a reader without
        // FileShare.Delete would make fail on Windows.
        using (var stream = new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream))
            text = reader.ReadToEnd();
        return text.Contains("promisor", StringComparison.OrdinalIgnoreCase)
            || text.Contains("partialclone", StringComparison.OrdinalIgnoreCase)
            || text.Contains("include", StringComparison.OrdinalIgnoreCase)
            || text.Contains("worktreeconfig", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// <c>rev-list --count &lt;a&gt;..&lt;b&gt;</c>: the number of commits reachable from b and not from a, when each end is a
    /// commit rev-parse would answer here without a word (HEAD, a full ref, a full id or an unambiguous short name; see
    /// <see cref="Commit"/>). Anything else (an empty end, a symmetric difference, other options, a missing or
    /// non-commit end) is git's.
    /// </summary>
    private static LandingGitResult? RevListCount(Repository repo, string repository, IReadOnlyList<string> a)
    {
        if (a is not ["rev-list", "--count", var range]) return null;
        var dots = range.IndexOf("..", StringComparison.Ordinal);
        if (dots <= 0 || dots + 2 >= range.Length || range.IndexOf("..", dots + 2, StringComparison.Ordinal) >= 0
            || range[dots + 2] == '.') return null;
        // Without "--" git also reads the argument as a path: a file or directory of that name is its fatal ambiguity.
        if (File.Exists(Path.Combine(repository, range)) || Directory.Exists(Path.Combine(repository, range))) return null;
        if (RangeEnd(repo, range[..dots]) is not { } from || RangeEnd(repo, range[(dots + 2)..]) is not { } to) return null;
        var filter = new CommitFilter
        {
            IncludeReachableFrom = to,
            ExcludeReachableFrom = from,
            SortBy = CommitSortStrategies.None,
        };
        return Ok(repo.Commits.QueryBy(filter).Count() + "\n");
    }

    // A full id is read as that id alone (PlainId); any other end as rev-parse --verify <end>^{commit} reads it here.
    private static string? RangeEnd(Repository repo, string end) => GitText.IsOid(end)
        ? (ById(repo, end) as LibGit2Sharp.Commit)?.Sha
        : Commit(repo, end, peel: true) is { ExitCode: 0, Output: var sha } ? sha.Trim() : null;

    private static LandingGitResult? ForEachRef(Repository repo, IReadOnlyList<string> a, bool everyRef = false)
    {
        if (a.Count < 2) return null;
        var format = a[1] switch
        {
            "--format=%(refname) %(objectname)" => RefFormat.NameSha,
            "--format=%(objectname) %(refname)" => RefFormat.ShaName,
            "--format=%(refname)" => RefFormat.Name,
            "--format=%(refname) %(objectname) %(symref)" => RefFormat.NameShaSymref,
            _ => (RefFormat?)null,
        };
        if (format is not { } shape) return null;
        // --merged=<full commit id>: only refs whose commit that commit contains (an ancestor of it, or it).
        LibGit2Sharp.Commit? merged = null;
        var skip = 2;
        if (a.Count > 2 && a[2].StartsWith("--merged=", StringComparison.Ordinal))
        {
            if (!GitText.IsOid(a[2][9..]) || ById(repo, a[2][9..]) is not LibGit2Sharp.Commit into) return null;
            merged = into;
            skip = 3;
        }
        // No pattern lists every ref under refs/.
        var patterns = a.Skip(skip).ToList();
        if (patterns.Any(p => p.Length == 0 || p.StartsWith('-') || p.IndexOfAny(GlobCharacters) >= 0)) return null;
        var lines = new List<(string Name, string Sha, string Symref)>();
        // Two names that differ only in case (a loose Foo beside a packed foo): where the file system ignores case,
        // libgit2 reads one through the other's loose file while git's iterator keeps both values apart. A loose name
        // outside the pattern (Feat/a for feat/) still shadows a packed one inside it, so both listings look past case.
        var ignoreCase = RefsIgnoreCase(repo.Info.Path);
        var seen = ignoreCase ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var names = everyRef ? null : RefNamesUnder(repo, patterns, ignoreCase);
        foreach (var reference in names?.Select(n => repo.Refs[n]) ?? repo.Refs)
        {
            // Listed a moment ago and gone now: git's.
            if (reference is null) return null;
            var name = reference.CanonicalName;
            if (seen is not null && !seen.Add(name)) return null;
            if (!name.StartsWith("refs/", StringComparison.Ordinal)) continue;
            // A literal pattern matches the whole name or a prefix ending at a '/'.
            if (patterns.Count > 0 && !patterns.Any(p => name == p || name.StartsWith(p, StringComparison.Ordinal)
                    && (p.EndsWith('/') || name[p.Length] == '/'))) continue;
            // git sorts bytes; ordinal UTF-16 order is the same only for ASCII names.
            if (name.Any(c => c > 0x7f)) return null;
            // Per-worktree refs, and refs git skips as broken (a missing object, a dangling symref), are git's.
            if (name.StartsWith("refs/worktree/", StringComparison.Ordinal) || name.StartsWith("refs/bisect/", StringComparison.Ordinal)
                || name.StartsWith("refs/rewritten/", StringComparison.Ordinal)) return null;
            if (reference.ResolveToDirectReference()?.TargetIdentifier is not { } sha || !GitText.IsOid(sha)
                || !repo.ObjectDatabase.Contains(new ObjectId(sha))) return null;
            // %(symref): a symbolic ref's own target, here only one that is itself a direct ref (no chain).
            var symref = "";
            if (reference is SymbolicReference symbolic)
            {
                // A target outside the names checked here (or a chain, which can leave them) can have a twin of its own.
                if (names is not null && ignoreCase && !(names.Contains(symbolic.TargetIdentifier)
                        && repo.Refs[symbolic.TargetIdentifier] is DirectReference))
                    return ForEachRef(repo, a, everyRef: true);
                if (shape == RefFormat.NameShaSymref && (!IsPlainRef(symbolic.TargetIdentifier)
                        || repo.Refs[symbolic.TargetIdentifier] is not DirectReference))
                    return null;
                symref = symbolic.TargetIdentifier;
            }
            if (merged is not null)
            {
                // git peels a tag to its commit for --merged; a ref to anything else is left to git.
                if (repo.Lookup(new ObjectId(sha))?.Peel<LibGit2Sharp.Commit>() is not { } tip) return null;
                if (tip.Sha != merged.Sha && repo.ObjectDatabase.FindMergeBase(tip, merged)?.Sha != tip.Sha) continue;
            }
            lines.Add((name, sha, symref));
        }
        var output = new StringBuilder();
        foreach (var (name, sha, symref) in lines.OrderBy(l => l.Name, StringComparer.Ordinal))
        {
            switch (shape)
            {
                case RefFormat.NameSha: output.Append(name).Append(' ').Append(sha); break;
                case RefFormat.ShaName: output.Append(sha).Append(' ').Append(name); break;
                case RefFormat.Name: output.Append(name); break;
                default: output.Append(name).Append(' ').Append(sha).Append(' ').Append(symref); break;
            }
            output.Append('\n');
        }
        return Ok(output.ToString());
    }

    /// <summary>
    /// <c>for-each-ref --count=1 --contains &lt;rev&gt; --format=%(refname) &lt;prefix&gt;</c>: the first ref in byte order
    /// under the literal prefix whose commit is rev or a descendant of it, or nothing. rev as <see cref="RangeEnd"/>
    /// reads it; the refs as the plain listing reads them (anything that listing leaves to git, this does too).
    /// </summary>
    private static LandingGitResult? ForEachRefContains(Repository repo, IReadOnlyList<string> a)
    {
        if (a is not ["for-each-ref", "--count=1", "--contains", var rev, "--format=%(refname)", var prefix]
            || prefix.Length == 0 || prefix.StartsWith('-') || prefix.IndexOfAny(GlobCharacters) >= 0) return null;
        if (RangeEnd(repo, rev) is not { } sha || ById(repo, sha) is not LibGit2Sharp.Commit target) return null;
        if (ForEachRef(repo, ["for-each-ref", "--format=%(refname) %(objectname)", prefix]) is not { ExitCode: 0, Output: var listed })
            return null;
        foreach (var line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var space = line.LastIndexOf(' ');
            // git peels a tag for --contains; a ref to anything that is not a commit is left to git.
            if (repo.Lookup(new ObjectId(line[(space + 1)..]))?.Peel<LibGit2Sharp.Commit>() is not { } tip) return null;
            if (tip.Sha == target.Sha || repo.ObjectDatabase.FindMergeBase(tip, target)?.Sha == target.Sha)
                return Ok(line[..space] + "\n");
        }
        return Ok("");
    }

    /// <summary>
    /// <c>rev-list --max-count=1 &lt;id&gt;... --not --remotes=&lt;remote&gt;</c>, each id a full commit id (optionally
    /// <c>^{commit}</c>): a commit reachable from the ids and from no ref under <c>refs/remotes/&lt;remote&gt;/</c>, or
    /// nothing. git prints the newest such commit by its own walk; this prints the newest by commit time, which can
    /// differ on ties or clock skew. Callers ask only whether one exists. A ref there that is not a readable commit is
    /// git's.
    /// </summary>
    private static LandingGitResult? RevListNotRemotes(Repository repo, string repository, IReadOnlyList<string> a)
    {
        if (a.Count < 5 || a[0] != "rev-list" || a[1] is not ("--max-count=1" or "--count") || a[^2] != "--not") return null;
        var count = a[1] == "--count";
        if (!a[^1].StartsWith("--remotes=", StringComparison.Ordinal)) return null;
        var remote = a[^1]["--remotes=".Length..];
        if (remote.Length == 0 || remote.IndexOfAny(GlobCharacters) >= 0 || remote.StartsWith('/') || remote.EndsWith('/')) return null;
        var include = new List<LibGit2Sharp.Commit>();
        foreach (var arg in a.Skip(2).Take(a.Count - 4))
        {
            var id = arg.EndsWith("^{commit}", StringComparison.Ordinal) ? arg[..^"^{commit}".Length] : arg;
            LibGit2Sharp.Commit? commit;
            if (GitText.IsOid(id)) commit = ById(repo, id) as LibGit2Sharp.Commit;
            // --count <rev> --not --remotes=<remote> (the retention inspection's unpushed count): a rev read as
            // rev-parse --verify <rev>^{commit} reads it. Without "--" git also reads it as a path: a file or directory
            // of that name is its fatal ambiguity.
            else if (count && !id.StartsWith('-') && !File.Exists(Path.Combine(repository, id)) && !Directory.Exists(Path.Combine(repository, id))
                && RangeEnd(repo, id) is { } sha) commit = ById(repo, sha) as LibGit2Sharp.Commit;
            else return null;
            if (commit is null) return null;
            include.Add(commit);
        }
        // --remotes=<name> is refs/remotes/<name>/* with no glob characters: every ref below that prefix.
        if (ForEachRef(repo, ["for-each-ref", "--format=%(objectname) %(refname)", "refs/remotes/" + remote + "/"])
            is not { ExitCode: 0, Output: var listed }) return null;
        var exclude = new List<LibGit2Sharp.Commit>();
        foreach (var line in listed.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (repo.Lookup(new ObjectId(line[..40]))?.Peel<LibGit2Sharp.Commit>() is not { } tip) return null;
            exclude.Add(tip);
        }
        var filter = new CommitFilter
        {
            IncludeReachableFrom = include,
            ExcludeReachableFrom = exclude,
            SortBy = CommitSortStrategies.Time,
        };
        if (count)
        {
            filter.SortBy = CommitSortStrategies.None;
            return Ok(repo.Commits.QueryBy(filter).Count() + "\n");
        }
        return repo.Commits.QueryBy(filter).FirstOrDefault() is { } first ? Ok(first.Sha + "\n") : Ok("");
    }

    /// <summary>
    /// <c>reflog show --format=%H &lt;ref&gt;</c> for HEAD or a full ref: each entry's new commit id, newest first.
    /// With HEAD's log empty or missing, git walks the log of the branch HEAD names (this does too), and prints nothing
    /// for a detached HEAD. Any other empty log, a zero id or an id that is not a commit here is git's.
    /// </summary>
    private static LandingGitResult? ReflogIds(Repository repo, IReadOnlyList<string> a)
    {
        if (a is not ["reflog", "show", "--format=%H", var name] || name != "HEAD" && !IsPlainRef(name)) return null;
        if (LogIds(repo, name) is not { } ids) return null;
        if (ids.Length > 0 || name != "HEAD") return ids.Length > 0 ? Ok(ids) : null;
        if (HeadReadOtherwise(repo) || RefFileIsLink(repo, "HEAD")) return null;
        return repo.Refs["HEAD"] switch
        {
            DirectReference => Ok(""),
            SymbolicReference { TargetIdentifier: var branch } when IsPlainRef(branch) && !RefFileIsLink(repo, branch)
                && LogIds(repo, branch) is { Length: > 0 } branchIds => Ok(branchIds),
            _ => null,
        };
    }

    private static string? LogIds(Repository repo, string name)
    {
        var output = new StringBuilder();
        foreach (var entry in repo.Refs.Log(name))
        {
            if (entry.To is not { } to || to.Sha.All(c => c == '0') || repo.Lookup<LibGit2Sharp.Commit>(to) is null) return null;
            output.Append(to.Sha).Append('\n');
        }
        return output.ToString();
    }

    private enum RefFormat { NameSha, ShaName, Name, NameShaSymref }

    // Whether the folder that holds the refs ignores case: the common dir's refs found as REFS. Probed there, not
    // on the whole path, as a case-insensitive mount can sit under a case-sensitive root (WSL /mnt/c, a bind mount,
    // a casefold folder). An unreadable common dir counts as ignoring case, which only sends more listings to git.
    private static bool RefsIgnoreCase(string gitDir)
    {
        if (CommonDirectory(gitDir) is not { } common) return true;
        return Directory.Exists(Path.Combine(common, "refs")) && Directory.Exists(Path.Combine(common, "REFS"));
    }

    private static LandingGitResult? DiffTree(Repository repo, IReadOnlyList<string> a)
    {
        if (a is ["diff-tree", "--root", "--no-commit-id", "--name-only", "--no-renames", "-r", "-z", var single]
            && GitText.IsOid(single))
            return CommitPaths(repo, single);
        if (a is not ["diff-tree", "--no-commit-id", "--raw", "-r", "-z", "--no-abbrev", "--no-ext-diff", "--no-textconv",
                "--find-renames", var from, var to, "--"]
            || !GitText.IsOid(from) || !GitText.IsOid(to))
            return null;
        if (TreeOf(repo, from) is not { } left || TreeOf(repo, to) is not { } right) return null;
        var changes = new List<(string Path, string Line)>();
        if (!Diff(left, right, "", changes)) return null;
        // --find-renames pairs an added path with a deleted one: with both present, git decides.
        var statuses = changes.Select(c => c.Line[^1]).ToHashSet();
        if (statuses.Contains('A') && statuses.Contains('D')) return null;
        var output = new StringBuilder();
        foreach (var (path, line) in changes.OrderBy(c => c.Path, StringComparer.Ordinal))
            output.Append(line).Append('\0').Append(path).Append('\0');
        return Ok(output.ToString());
    }

    /// <summary>
    /// <c>diff-tree --root --no-commit-id --name-only --no-renames -r -z &lt;full oid&gt;</c>: the paths a commit changes
    /// against its one parent, or every path of a root commit, NUL-terminated in git's order. A merge (plumbing
    /// diff-tree shows none without -m, -c or --cc; left to git all the same), anything but a commit (git's error),
    /// an id that is not a full SHA-1 one, and every shape <see cref="Diff"/> refuses are git's.
    /// </summary>
    private static LandingGitResult? CommitPaths(Repository repo, string sha)
    {
        if (sha.Length != 40 || ById(repo, sha) is not Commit commit) return null;
        var parents = commit.Parents.Take(2).ToList();
        if (parents.Count > 1) return null;
        var changes = new List<(string Path, string Line)>();
        if (!Diff(parents.Count == 1 ? parents[0].Tree : null, commit.Tree, "", changes)) return null;
        var output = new StringBuilder();
        foreach (var path in changes.Select(c => c.Path).OrderBy(p => p, StringComparer.Ordinal))
            output.Append(path).Append('\0');
        return Ok(output.ToString());
    }

    /// <summary>A recursive two-tree walk in git's raw form. False for anything git reports differently from a plain
    /// add/delete/modify of files (a file replaced by a directory or back, a type change, a submodule) and for any
    /// tree that is not <see cref="Plain"/> (not canonical, out of tree order, a name twice, a non-ASCII name).</summary>
    private static bool Diff(Tree? left, Tree? right, string prefix, List<(string, string)> changes)
    {
        // Both sides as git stores them (canonical bytes, tree order, no repeated name) with ASCII names, so a name
        // lookup finds git's entry and ordinal order is git's byte order.
        if (left is not null && !Plain(left) || right is not null && !Plain(right)) return false;
        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (left is not null) foreach (var e in left) names.Add(e.Name);
        if (right is not null) foreach (var e in right) names.Add(e.Name);
        foreach (var name in names)
        {
            var l = left?[name];
            var r = right?[name];
            if (l?.Mode == Mode.GitLink || r?.Mode == Mode.GitLink) return false;
            var path = prefix + name;
            var lTree = l?.TargetType == TreeEntryTargetType.Tree;
            var rTree = r?.TargetType == TreeEntryTargetType.Tree;
            if (l is not null && r is not null)
            {
                if (lTree != rTree) return false;
                if (l.Target.Sha == r.Target.Sha && l.Mode == r.Mode) continue;
                if (lTree) { if (!Diff((Tree)l.Target, (Tree)r.Target, path + "/", changes)) return false; continue; }
                if ((l.Mode == Mode.SymbolicLink) != (r.Mode == Mode.SymbolicLink)) return false; // git: T
                changes.Add((path, Raw(l, r, 'M')));
            }
            else if (l is not null)
            {
                if (lTree) { if (!Diff((Tree)l.Target, null, path + "/", changes)) return false; continue; }
                changes.Add((path, Raw(l, null, 'D')));
            }
            else
            {
                if (rTree) { if (!Diff(null, (Tree)r!.Target, path + "/", changes)) return false; continue; }
                changes.Add((path, Raw(null, r, 'A')));
            }
        }
        return true;
    }

    /// <summary>
    /// A tree whose stored bytes are what libgit2's entries serialise to (<see cref="Canonical"/>), whose entries are
    /// strictly in git's tree order (a tree's name compared as if it ended in '/') with no name twice, and whose
    /// names are ASCII.
    /// </summary>
    private static bool Plain(Tree tree)
    {
        if (!Canonical(tree)) return false;
        string? previous = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in tree)
        {
            if (entry.Name.Any(c => c > 0x7F) || !seen.Add(entry.Name)) return false;
            var key = entry.TargetType == TreeEntryTargetType.Tree ? entry.Name + "/" : entry.Name;
            if (previous is not null && string.CompareOrdinal(previous, key) >= 0) return false;
            previous = key;
        }
        return true;
    }

    private static string Raw(TreeEntry? from, TreeEntry? to, char status) =>
        $":{ModeText(from)} {ModeText(to)} {from?.Target.Sha ?? Zero} {to?.Target.Sha ?? Zero} {status}";

    private static readonly string Zero = new('0', 40);

    private static string ModeText(TreeEntry? entry) => entry is null ? "000000" : Convert.ToString((int)entry.Mode, 8).PadLeft(6, '0');

    /// <summary>
    /// <c>ls-tree -r -z [--full-tree] &lt;full oid&gt;</c>. Without --full-tree git lists only the part of the tree under
    /// the directory it runs in; this opens only a checkout root or a git directory (never a subdirectory), where
    /// both forms list the whole tree.
    /// </summary>
    private static LandingGitResult? LsTree(Repository repo, IReadOnlyList<string> a)
    {
        var rev = a switch
        {
            ["ls-tree", "-r", "-z", var plain] => plain,
            ["ls-tree", "-r", "-z", "--full-tree", var full] => full,
            _ => null,
        };
        if (rev is null || !GitText.IsOid(rev) || rev.Length != 40 || TreeOf(repo, rev) is not { } tree) return null;
        var output = new StringBuilder();
        return Walk(tree, "", output) ? Ok(output.ToString()) : null;
    }

    /// <summary>
    /// ls-tree -r: blobs, links and submodules in tree order (a tree's stored order is git's). False for a name
    /// that is not valid UTF-8 or holds a control character, and for a tree whose stored bytes are not exactly
    /// what its entries, as libgit2 reports them, serialise to (<see cref="Canonical"/>).
    /// </summary>
    private static bool Walk(Tree tree, string prefix, StringBuilder output)
    {
        if (!Canonical(tree)) return false;
        foreach (var entry in tree)
        {
            if (entry.Name.Any(c => c == '�' || c < 0x20 || c == 0x7f)) return false;
            if (entry.TargetType == TreeEntryTargetType.Tree)
            {
                if (!Walk((Tree)entry.Target, prefix + entry.Name + "/", output)) return false;
                continue;
            }
            var type = entry.Mode == Mode.GitLink ? "commit" : "blob";
            output.Append(ModeText(entry)).Append(' ').Append(type).Append(' ').Append(entry.Target.Sha)
                .Append('\t').Append(prefix).Append(entry.Name).Append('\0');
        }
        return true;
    }

    /// <summary>
    /// Whether the tree object's id is the SHA-1 of its entries written back in git's canonical form ("mode name\0"
    /// then the raw id; modes 40000, 100644, 100755, 120000, 160000) in the order libgit2 lists them. libgit2
    /// normalises a stored mode (100664, a zero-padded 040000) by rules that differ from git's in corners (a
    /// group-only exec bit), and decodes names leniently; a tree that round-trips was stored canonically, so
    /// git prints exactly what libgit2 reports. Anything else is git's to print.
    /// </summary>
    private static bool Canonical(Tree tree)
    {
        if (tree.Sha.Length != 40) return false;
        using var content = new MemoryStream();
        foreach (var entry in tree)
        {
            var mode = entry.Mode switch
            {
                Mode.Directory => "40000",
                Mode.NonExecutableFile => "100644",
                Mode.ExecutableFile => "100755",
                Mode.SymbolicLink => "120000",
                Mode.GitLink => "160000",
                _ => null,
            };
            if (mode is null) return false;
            content.Write(Encoding.ASCII.GetBytes(mode + " "));
            content.Write(Encoding.UTF8.GetBytes(entry.Name));
            content.WriteByte(0);
            content.Write(Convert.FromHexString(entry.Target.Sha));
        }
        var header = Encoding.ASCII.GetBytes($"tree {content.Length}\0");
        using var sha1 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
        sha1.AppendData(header);
        sha1.AppendData(content.GetBuffer(), 0, (int)content.Length);
        return Convert.ToHexString(sha1.GetHashAndReset()).Equals(tree.Sha, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The object a full SHA-1 id names, read as an id, never as revision syntax: null for any other length, and
    /// when a ref reads as that hex name (git still reads the hex as the id, but warns "refname ... is ambiguous"
    /// on stderr first).
    /// </summary>
    private static GitObject? ById(Repository repo, string sha) => PlainId(repo, sha) is { } id ? repo.Lookup(id) : null;

    /// <summary>A full 40-hex id git reads as that id alone: no ref of that hex name in any rule (git would warn of the
    /// ambiguity, or read the ref).</summary>
    private static ObjectId? PlainId(Repository repo, string sha)
    {
        if (sha.Length != 40) return null;
        // git's first rule is the file $GIT_DIR/<name> (libgit2's Refs[hex] reads the hex as an object id instead).
        if (HasLooseRef(repo, sha)) return null;
        foreach (var name in new[] { "refs/" + sha, "refs/tags/" + sha, "refs/heads/" + sha, "refs/remotes/" + sha, "refs/remotes/" + sha + "/HEAD" })
            if (repo.Refs[name] is not null || HasLooseRef(repo, name)) return null;
        return new ObjectId(sha);
    }

    private static Tree? TreeOf(Repository repo, string sha) => ById(repo, sha) switch
    {
        Commit commit => commit.Tree,
        Tree tree => tree,
        _ => null,
    };
}
