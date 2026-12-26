using System.Text;
using LibGit2Sharp;

namespace Antiphon.GitInProcess;

internal static partial class InProcessGitReads
{
    // git reads five names on the way to an object id (SYMREF_MAXDEPTH), so it follows four symbolic refs; a ref
    // further away is broken to it.
    private const int MaxSymbolicRefs = 4;

    /// <summary>
    /// <c>repo.Refs[name]</c>, for every read of a ref by name. LibGit2Sharp builds a symbolic ref together with its
    /// target, and that with its own, without a limit: a loop (refs/heads/a to b and back) overflows the stack, which
    /// no catch survives and which ends the process. So the chain is followed here first, in the files libgit2 reads.
    /// One that git gives up on, or that cannot be read here, throws what the callers already take as "git answers".
    /// <para>A ref written between this check and libgit2's own read is not covered.</para>
    /// </summary>
    internal static Reference? Ref(Repository repo, string name) =>
        ChainEnds(repo, name, 0) ? repo.Refs[name] : throw new LibGit2SharpException("a symbolic ref git must judge: " + name);

    /// <summary><c>repo.Head</c>, checked as <see cref="Ref"/> checks a name.</summary>
    internal static Branch HeadOf(Repository repo) => Ref(repo, "HEAD") is null ? throw new LibGit2SharpException("no HEAD") : repo.Head;

    private static bool ChainEnds(Repository repo, string name, int followed)
    {
        // Only a name git accepts becomes a path (a target such as //host/share or ../../x is never opened).
        if (followed > MaxSymbolicRefs || !IsPlainRef(name) && (name.Contains('/') || !IsPlainRef("refs/" + name))) return false;
        var gitDir = repo.Info.Path;
        // HEAD and its like are the worktree's own. Of the per-worktree refs git and libgit2 share only some: both places.
        var shared = name.StartsWith("refs/", StringComparison.Ordinal);
        if (!shared || PerWorktreeRef(name))
            if (!Ends(gitDir)) return false;
        return !shared || CommonOf(repo) is { } common && Ends(common);

        bool Ends(string directory) => ReadLoose(Path.Combine(directory, name)) switch
        {
            null => false,
            { Target: { } target } => ChainEnds(repo, target, followed + 1),
            _ => true,
        };
    }

    /// <summary><see cref="CommonDirectory"/> read once for an open repository: one answer asks for it per ref name.</summary>
    private static string? CommonOf(Repository repo) => Commons.GetValue(repo, r => new(CommonDirectory(r.Info.Path))).Value;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Repository, System.Runtime.CompilerServices.StrongBox<string?>> Commons = new();

    /// <summary>A loose ref file: the id it holds exactly as git writes it, or the name it points to, or neither (no
    /// such file, or other content, which is for libgit2 or git to judge).</summary>
    private readonly record struct LooseRef(string? Sha, string? Target);

    /// <summary>Null when the file cannot be read, or is longer than a symbolic ref can be.</summary>
    private static LooseRef? ReadLoose(string path)
    {
        // Most names asked for have no loose file, and an exception for each is slow. No is also the answer for a folder
        // and for a file this process may not look at: there libgit2 looks for itself, and its error is git's to answer.
        if (!File.Exists(path)) return default(LooseRef);
        Span<byte> buffer = stackalloc byte[4096];
        int length;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return default(LooseRef);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        var content = buffer[..length];
        if (content.StartsWith("ref:"u8))
            return length == buffer.Length ? null : new LooseRef(null, Encoding.UTF8.GetString(content[4..]).Trim());
        return length is 40 or 41 && IsLowerHexId(content[..40]) && (length == 40 || content[40] == (byte)'\n')
            ? new LooseRef(Encoding.ASCII.GetString(content[..40]), null) : default(LooseRef);
    }

    private static bool IsLowerHexId(ReadOnlySpan<byte> id) => id.Length == 40 && !id.ContainsAnyExcept("0123456789abcdef"u8);

    /// <summary>What a ref <see cref="RefNamesUnder"/> listed holds: the id in the end, and the name it points to if it is
    /// symbolic. Null (git answers) when it is gone since, or broken.</summary>
    private static (string Sha, string? Target)? ValueOf(Repository repo, string common, string name, string? packed)
    {
        if (packed is not null) return (packed, null);
        if (ReadLoose(Path.Combine(common, name)) is { Sha: { } sha }) return (sha, null);
        var reference = Ref(repo, name);
        return reference?.ResolveToDirectReference()?.TargetIdentifier is { } resolved && GitText.IsOid(resolved)
            ? (resolved, (reference as SymbolicReference)?.TargetIdentifier) : null;
    }

    /// <summary>Whether another ref differs from <paramref name="name"/> only in case where the file system ignores it, or
    /// that cannot be told.</summary>
    private static bool MayHaveTwin(Repository repo, string name) => RefsIgnoreCase(repo.Info.Path)
        && (RefNamesUnder(repo, [name], ignoreCase: true) is not { } names
            || names.Keys.Any(n => n != name && string.Equals(n, name, StringComparison.OrdinalIgnoreCase)));
}
