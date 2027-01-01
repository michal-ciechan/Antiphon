using System.Text.Json;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Identity of one standing specialist seat (CARD-0330 D3 / CARD-0352 D2). The provisioner and
/// the runner take this; the Check / Distill / Diagnose facades each supply one.
/// </summary>
public sealed record SpecialistSpec(
    AgentTaskRole Role,
    string Slug,
    string WorkingDirectory,
    string Details,
    string BundleKey,
    string ContractVersion,
    string DenyHookStderr,
    AgentIncidentKind UnavailableIncidentKind,
    string DisplayName,
    bool OwnsStandingSeat = false,
    bool ToolPolicyRequired = false)
{
    /// <remarks>
    /// <see cref="OwnsStandingSeat"/>: this specialist has the typed logical-owner relation, so it
    /// is discovered and reconciled by that relation and not only by slug (CARD-0415 plan, "keep
    /// logical ownership typed"). <see cref="ToolPolicyRequired"/>: a workspace whose deny-all tool
    /// hook could not be prepared refuses admission outright rather than degrading to a warning.
    /// Both are properties of the seat, not of its role — a second standing specialist sets them.
    /// </remarks>
    /// <summary>The standing contract text, forwarded from the bundle catalog.</summary>
    public string Contract => InstructionBundles.TextOf(BundleKey);

    /// <summary>
    /// A deny-all <c>PreToolUse</c> hook — the hard half of "use no tools". Same JSON shape as
    /// the check interpreter's original constant; only the stderr line is per-seat.
    /// </summary>
    public string DenyAllToolsSettingsJson => BuildDenyAllToolsSettingsJson(DenyHookStderr, WorkingDirectory);

    /// <summary>Where the hook file goes, relative to the specialist's working directory.</summary>
    public const string DenyHookRelativePath = ".claude/settings.json";

    // A standing seat runs in its own native scratch directory. Use that placement even
    // when the server preparing the file is on another OS. The runner enforces the pin.
    internal static string PlatformFor(string directory) =>
        RunnerPathForm.IsWindowsAbsolute(directory) || directory.StartsWith(@"\\", StringComparison.Ordinal)
            ? RunnerPlatformWire.Windows :
        RunnerPathForm.IsPosixAbsolute(directory) ? RunnerPlatformWire.Linux :
        throw new ConflictException("Specialist tool policy requires a native absolute working directory.",
            "specialist_tool_policy_unavailable");

    public static string BuildDenyAllToolsSettingsJson(string stderr, string workingDirectory)
    {
        // printf and exit are shell builtins. No interpreter lookup or subprocess is needed
        // on Linux. Quote for the shell first, then encode the entire command for JSON.
        var command = PlatformFor(workingDirectory) == RunnerPlatformWire.Linux
            ? JsonSerializer.Serialize($"printf '%s\\n' '{stderr.Replace("'", "'\\''")}' >&2; exit 2")
            : $$"""
              "powershell -NoProfile -Command \"[Console]::Error.WriteLine('{{stderr.Replace("'", "''")}}'); exit 2\""
              """;
        return $$"""
        {
          "hooks": {
            "PreToolUse": [
              {
                "matcher": "*",
                "hooks": [
                  {
                    "type": "command",
                    "command": {{command}}
                  }
                ]
              }
            ]
          }
        }
        """;
    }
}
