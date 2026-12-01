using System.Text;
using Antiphon.Server.Application.Dtos;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-1729 phase 7: the bounded git-command diagnostics of <see cref="LandFailureDiagnostic"/> that need
/// only the landing DTOs. The Git layer (LandingGit) builds its inspection diagnostics here, so it does not
/// depend on the Entity Framework half of LandFailureDiagnostic, which keeps forwarding these members.
/// </summary>
internal static class LandCommandDiagnostic
{
    public const int CodeMaxLength = 100;
    public const int ExceptionTypeMaxLength = 200;
    public const int CommandMaxLength = 160;

    private static readonly HashSet<string> AllowedCommands = new(StringComparer.Ordinal)
    {
        "git status --porcelain=v1",
        "git ls-files --others --ignored",
        "git rev-parse <identity>",
        "git worktree list",
        "git check-ref-format <ref>",
        "git rev-parse --git-path index.lock",
        "filesystem canonicalization",
        "git reset --hard <sha>",
        "git clean -fdx",
        "git worktree add --detach",
        "git worktree lock",
        "git show-ref <ref>",
    };

    public static string? ExceptionTypeName(Exception? exception)
    {
        if (exception is null) return null;
        return BoundIdentifier(exception.GetType().Name, ExceptionTypeMaxLength);
    }

    public static string? BoundIdentifier(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var builder = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var c in value)
        {
            if (c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
                builder.Append(c);
            if (builder.Length == maxLength) break;
        }
        return builder.Length == 0 ? null : builder.ToString();
    }

    public static string? BoundAsciiCode(string? value, int maxLength = CodeMaxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length > maxLength) return null;
        foreach (var c in value)
        {
            if (c is < ' ' or > '~' or '\n' or '\r' or '\x1b') return null;
        }
        return value;
    }

    public static string? BoundCommand(string? template)
    {
        if (template is null || template.Length > CommandMaxLength) return null;
        return AllowedCommands.Contains(template) ? template : null;
    }

    public static string CommandTemplate(IReadOnlyList<string> arguments)
    {
        if (arguments.Count == 0) return "";
        return arguments[0] switch
        {
            "status" => "git status --porcelain=v1",
            "ls-files" => "git ls-files --others --ignored",
            "worktree" => arguments.Count > 1 && arguments[1] is "add" ? "git worktree add --detach"
                : arguments.Count > 1 && arguments[1] is "lock" ? "git worktree lock" : "git worktree list",
            "reset" => "git reset --hard <sha>",
            "clean" => "git clean -fdx",
            "show-ref" => "git show-ref <ref>",
            "rev-parse" => arguments.Contains("--git-path")
                ? "git rev-parse --git-path index.lock"
                : "git rev-parse <identity>",
            "check-ref-format" => "git check-ref-format <ref>",
            _ => "",
        };
    }

    public static LandInspectionDiagnostic? FromCommand(IReadOnlyList<string> arguments, int exitCode)
    {
        var template = BoundCommand(CommandTemplate(arguments));
        var code = BoundAsciiCode($"git_exit_{exitCode}");
        return template is null && code is null
            ? null
            : new LandInspectionDiagnostic(template, exitCode, code, null);
    }

    public static LandInspectionDiagnostic? FromCommandException(LandingGitCommandException exception)
        => new(
            BoundCommand(exception.Command),
            exception.ExitCode,
            BoundAsciiCode(exception.DiagnosticCode),
            ExceptionTypeName(exception));

    public static LandInspectionDiagnostic? FromIo(Exception exception)
    {
        var type = ExceptionTypeName(exception);
        if (exception.Message is "path_missing_or_inaccessible" or "path_alias_unresolved")
            return new(BoundCommand("filesystem canonicalization"), null, BoundAsciiCode(exception.Message), type);
        if (exception.Message == "git_start_failed")
            return new(null, null, BoundAsciiCode("git_start_failed"), type);
        return new(null, null, null, type);
    }
}
