namespace Antiphon.Agents.Pty;

/// <summary>
/// CARD-2402: Claude's "WARNING: Claude Code running in Bypass Permissions mode" startup dialog.
/// Unnumbered <c>No, exit</c> (the default) and <c>Yes, I accept</c>. Enter on No exits the CLI and
/// Esc cancels it, so an accept must move the highlight onto Yes before it may send Enter.
/// </summary>
public static partial class ClaudeBlockingPromptDetector
{
    /// <summary>The Claude profile's bypass argv token (<c>server/appsettings.json</c> ArgsTemplate).</summary>
    public const string PermissionBypassFlag = "--dangerously-skip-permissions";

    /// <summary>
    /// CARD-2402 D-7: the launch's own argv carries the exact bypass flag. The token is split on
    /// <c>=</c> and its name compared whole, so a longer token that merely contains it does not match.
    /// </summary>
    public static bool IsPermissionBypassLaunch(IEnumerable<string>? args) =>
        args?.Any(a => a is not null
            && string.Equals(a.Split('=', 2)[0], PermissionBypassFlag, StringComparison.Ordinal)) == true;

    /// <summary>
    /// The keys the bypass accept tries, in order. M-1 (Claude 2.1.341, 2026-12-10): <c>j</c> left the
    /// highlight on No and Down moved it to Yes, so the trust ladder is the list unchanged.
    /// </summary>
    public static IReadOnlyList<string> BypassHighlightNextCandidates => ClaudeTrustDialogKeys.HighlightNextCandidates;

    /// <summary>Named <c>BypassDialogNotCleared</c> reason both Claude adapters persist.</summary>
    public static string FormatBypassDialogNotClearedReason(string? detail) =>
        "Claude's Bypass Permissions warning was not accepted ("
        + (string.IsNullOrWhiteSpace(detail) ? "no detail" : detail)
        + "). Nothing can be delivered to this session. Accept it once interactively, or set "
        + "skipDangerousModePermissionPrompt: true in the settings this launch reads, then restart.";

    /// <summary>Most Enters one accept may send: the first, plus one retry.</summary>
    public const int BypassMaxEnters = 2;

    /// <summary>
    /// D-3: all five compact tokens, and not a numbered menu. A changed title, a missing label or
    /// a <c>1. Yes</c>/<c>2. No</c> menu stays a generic Choice.
    /// </summary>
    private static bool IsBypassPermissionsWarning(string compact) =>
        compact.Contains("warningclaudecoderunninginbypasspermissionsmode")
        && compact.Contains("noexit")
        && compact.Contains("yesiaccept")
        && compact.Contains("entertoconfirm")
        && compact.Contains("esctocancel")
        && !compact.Contains("1yes")
        && !compact.Contains("2no");

    /// <summary>
    /// D-4: which bypass option carries the highlight. Same marker rule as
    /// <see cref="ReadHighlight"/> (first line led by <c>&gt;</c> or <c>❯</c>; the runner snapshot
    /// drew <c>&gt;</c>, the modern ConPTY drew <c>❯</c>), with the bypass labels. The trust reader
    /// is unchanged, so <c>Yes, I accept</c> stays Unknown there.
    /// </summary>
    public static ClaudeTrustDialogHighlight ReadBypassHighlight(string screen)
    {
        if (HighlightedLineCompact(screen) is not { } compact)
            return ClaudeTrustDialogHighlight.Unknown;
        if (compact.Contains("yesiaccept"))
            return ClaudeTrustDialogHighlight.Yes;
        if (compact.Contains("noexit"))
            return ClaudeTrustDialogHighlight.No;
        return ClaudeTrustDialogHighlight.Unknown;
    }

    /// <summary>
    /// D-5: get past the bypass warning on a launch that asked for bypass. While the highlight is
    /// No, send the next candidate and poll for Yes; with Yes highlighted, send one Enter and poll for
    /// the warning to clear. One retry of that sequence, so at most <see cref="BypassMaxEnters"/>
    /// Enters. Enter is never sent while the highlight is No or Unknown.
    /// </summary>
    public static async Task<(bool Cleared, string Detail, int Enters)> AcceptBypassPermissionsAsync(
        Func<CancellationToken, Task<string>> snapshotScreen,
        Func<string, CancellationToken, Task> write,
        TimeSpan settle,
        TimeSpan highlightSettle,
        CancellationToken ct)
    {
        var enters = 0;
        var rungs = new List<string>();
        static bool StillUp(string s) => Detect(s)?.Kind == ClaudeBlockingPromptKind.BypassPermissionsWarning;
        string Sent() => rungs.Count == 0 ? "highlight already on Yes" : "sent " + string.Join("/", rungs);

        while (enters < BypassMaxEnters)
        {
            // The readiness deadline ends the accept even when the snapshot source ignores the token.
            ct.ThrowIfCancellationRequested();
            var screen = await snapshotScreen(ct);
            if (!StillUp(screen))
                return (true, $"{Sent()}; Enter={enters}; dialog cleared", enters);

            if (ReadBypassHighlight(screen) == ClaudeTrustDialogHighlight.No)
            {
                foreach (var key in BypassHighlightNextCandidates)
                {
                    await write(key, ct);
                    rungs.Add(ClaudeTrustDialogKeys.Name(key));
                    if (await PollScreenAsync(snapshotScreen,
                            s => !StillUp(s) || ReadBypassHighlight(s) == ClaudeTrustDialogHighlight.Yes,
                            highlightSettle, ct))
                        break;
                }
                screen = await snapshotScreen(ct);
                if (!StillUp(screen))
                    return (true, $"{Sent()}; Enter={enters}; dialog cleared", enters);
            }

            if (ReadBypassHighlight(screen) != ClaudeTrustDialogHighlight.Yes)
            {
                return (false, $"{Sent()}; highlight never reached 'Yes, I accept' "
                    + $"({ReadBypassHighlight(screen)}); Enter withheld; Enter={enters}", enters);
            }

            await write(ClaudeTrustDialogKeys.Enter, ct);
            enters++;
            if (await PollScreenAsync(snapshotScreen, s => !StillUp(s), settle, ct))
                return (true, $"{Sent()}, highlight on Yes, Enter={enters}; dialog cleared", enters);
        }

        return (false, $"{Sent()}, highlight on Yes, Enter={enters}; bypass-permissions dialog still on screen "
            + $"after {settle.TotalSeconds:0.#}s per Enter", enters);
    }
}
