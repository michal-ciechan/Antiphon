namespace Antiphon.Agents.Pty;

/// <summary>Which pseudoconsole implementation serves a pty.</summary>
public enum PtyBackend
{
    /// <summary>
    /// <c>kernel32!CreatePseudoConsole</c> → <c>%SystemRoot%\System32\conhost.exe</c>, via Porta.Pty.
    /// The historical path. Strips bracketed-paste markers, so every delivery arrives as typing and
    /// the byte ceilings (<c>BriefInlineMaxBytes</c>, spill-and-pointer) are load-bearing.
    /// </summary>
    InboxConhost = 0,

    /// <summary>
    /// The shipped redistributable <c>conpty.dll</c> → its sibling <c>OpenConsole.exe</c>
    /// (<c>ConPtyRedistributable</c>). Delivers the markers, so the TUI takes its paste path.
    /// </summary>
    ModernConPty = 1,

    /// <summary>Porta's Unix PTY transport; no Windows console host is involved.</summary>
    UnixPty = 2,
}
