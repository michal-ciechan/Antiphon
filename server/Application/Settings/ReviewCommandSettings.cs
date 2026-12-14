namespace Antiphon.Server.Application.Settings;

/// <summary>
/// CARD-2424: workflow command nodes (<c>kind: command</c>), bound from section <c>Review</c>. A command node starts a
/// process only when <see cref="CommandNodesEnabled"/> is true and the script backend is registered
/// (<c>Review:ScriptExtensionsEnabled</c>). Both default off, and a well-formed node still validates while they are off,
/// so turning a flag off stops the next launch without changing the graph.
/// </summary>
public sealed class ReviewCommandSettings
{
    public const int MinTimeoutSeconds = 1;
    public const int MaxTimeoutSeconds = 30;

    /// <summary><c>Review:CommandNodesEnabled</c>: off by default; a command node then fails (and continues) with <c>command-nodes-disabled</c>.</summary>
    public bool CommandNodesEnabled { get; set; }

    /// <summary>
    /// <c>Review:CommandIsolation</c>: <c>sandbox</c> (the default) or <c>job-limits</c>, with the script launcher's meanings.
    /// A node cannot choose its own mode, and <c>none</c> is refused (<c>isolation-unavailable</c>) before any checkout.
    /// </summary>
    public string CommandIsolation { get; set; } = "sandbox";

    /// <summary>
    /// <c>Review:CommandTimeoutSeconds</c>: the deadline for a node that sets no <c>timeout</c>, whole seconds from 1 to 30
    /// (default 10). A value outside that range is <c>invalid-configuration</c>; it is never clamped.
    /// </summary>
    public int CommandTimeoutSeconds { get; set; } = 10;
}
