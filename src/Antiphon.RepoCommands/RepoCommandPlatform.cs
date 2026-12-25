namespace Antiphon.RepoCommands;

/// <summary>GitHub #257: the operating systems a repo command names, and where its program is found.</summary>
public static class RepoCommandPlatform
{
    public const string Windows = "windows";
    public const string Linux = "linux";
    public const string MacOs = "macos";
    public const string Any = "any";

    /// <summary>This machine's operating system, as commands.yaml names it.</summary>
    public static string Current =>
        OperatingSystem.IsWindows() ? Windows : OperatingSystem.IsMacOS() ? MacOs : Linux;

    /// <summary>
    /// The operating system a runner reports (its capabilities' platform, such as <c>win32</c>, <c>Windows</c>, <c>linux</c>,
    /// <c>darwin</c>), as commands.yaml names it; null when unknown.
    /// </summary>
    public static string? Normalize(string? platform)
    {
        var text = platform?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text))
            return null;
        if (text.StartsWith("win", StringComparison.Ordinal))
            return Windows;
        if (text is "darwin" or "osx" or MacOs || text.StartsWith("mac", StringComparison.Ordinal))
            return MacOs;
        if (text.StartsWith("linux", StringComparison.Ordinal) || text is "unix")
            return Linux;
        return null;
    }

    /// <summary>Whether a command for <paramref name="wanted"/> runs on a machine whose operating system is <paramref name="machine"/>.</summary>
    public static bool Matches(string wanted, string? machine) =>
        wanted == Any || (machine is not null && string.Equals(wanted, machine, StringComparison.Ordinal));

    /// <summary>
    /// The tags a command needs that the machine does not advertise (case-insensitive); empty when it may run there.
    /// </summary>
    public static IReadOnlyList<string> MissingNeeds(IReadOnlyList<string> needs, IEnumerable<string>? advertised)
    {
        var have = new HashSet<string>(advertised ?? [], StringComparer.OrdinalIgnoreCase);
        return needs.Where(n => !have.Contains(n)).ToList();
    }

    /// <summary>Whether a program written as a path leaves the checkout (an absolute path, or a <c>..</c> segment).</summary>
    public static bool EscapesCheckout(string program)
    {
        var text = program.Replace('\\', '/');
        if (!text.Contains('/'))
            return false;
        if (Path.IsPathRooted(program) || text.StartsWith('/') || (text.Length > 1 && text[1] == ':'))
            return true;
        return text.Split('/').Any(segment => segment == "..");
    }

    /// <summary>
    /// The program to start: a bare name is found on PATH by the process start; a path is resolved inside the checkout, because a
    /// process started without a shell finds a relative path from the caller's directory, not the working directory.
    /// </summary>
    public static string ResolveProgram(string checkout, string program)
    {
        var text = program.Replace('\\', '/');
        if (!text.Contains('/'))
            return program;
        if (EscapesCheckout(program))
            throw new InvalidOperationException($"The program '{program}' is outside the checkout.");
        var root = Path.GetFullPath(checkout);
        var full = Path.GetFullPath(Path.Combine(root, text.Replace('/', Path.DirectorySeparatorChar)));
        var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException($"The program '{program}' is outside the checkout.");
        return full;
    }
}
