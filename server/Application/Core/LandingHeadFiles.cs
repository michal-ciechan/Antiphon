using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Git;

internal static class LandingHeadFiles
{
    /// <summary>The HEAD-file scan, usable without a configured worktree root.</summary>
    public static IReadOnlyList<LandingHeadFile> Scan(string commonDirectory)
    {
        var rows = new List<LandingHeadFile>();
        var main = MainCheckout(commonDirectory);
        var (mainRef, mainSha) = ReadHead(Path.Combine(commonDirectory, "HEAD"));
        rows.Add(new(commonDirectory, main, mainRef, mainSha, true));
        var linked = Path.Combine(commonDirectory, "worktrees");
        // Only proven absence means no registrations. Access/enumeration failures propagate to the
        // canonical residue boundary; they must not turn an unknown checkout into "nowhere".
        if (!Exists(linked)) return rows;
        foreach (var admin in Directory.EnumerateDirectories(linked))
        {
            var head = Path.Combine(admin, "HEAD");
            var (symbolic, sha) = ReadHead(head);
            string? worktree = null;
            try
            {
                var gitdir = File.ReadAllText(Path.Combine(admin, "gitdir")).Trim();
                if (gitdir.Length > 0) worktree = Path.GetDirectoryName(Path.GetFullPath(gitdir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            rows.Add(new(admin, worktree, symbolic, sha, false));
        }
        return rows;
    }

    /// <summary>The main checkout for a non-bare repository whose common directory is its <c>.git</c>.</summary>
    public static string? MainCheckout(string commonDirectory) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(commonDirectory)) == ".git"
            ? Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(commonDirectory)) : null;

    private static (string? Symbolic, string? Sha) ReadHead(string file)
    {
        string text;
        try { text = File.ReadAllText(file).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return (null, null); }
        if (text.StartsWith("ref:", StringComparison.Ordinal))
        {
            var reference = text[4..].Trim();
            // HEAD is either a commit or a well-formed branch ref. Malformed symbolic text does not
            // prove that this registration is off the target. Keep its row as unknown instead.
            var valid = reference.StartsWith("refs/heads/", StringComparison.Ordinal)
                && !reference.Contains("..", StringComparison.Ordinal)
                && !reference.Contains("@{", StringComparison.Ordinal)
                && !reference.Any(c => c <= ' ' || c == '\u007f' || "~^:?*[\\".Contains(c))
                && reference.Split('/').All(part => part.Length > 0 && !part.StartsWith('.')
                    && !part.EndsWith('.') && !part.EndsWith(".lock", StringComparison.Ordinal));
            return valid ? (reference, null) : (null, null);
        }
        return (null, Antiphon.Server.Domain.GitObjectId.IsFull(text) ? text : null);
    }

    private static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }
}
