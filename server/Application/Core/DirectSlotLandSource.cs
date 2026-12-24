namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2140 S3a. The non-path source a direct desktop slot task lands from, and the value its
/// <c>WorktreePath</c> is retired to at release: <c>windows-slot-released:&lt;task id N&gt;</c>. The task lands from its
/// branch and the observed origin tip, never from the runner-owned slot a later task may reuse.
/// </summary>
public static class DirectSlotLandSource
{
    public const string Prefix = "windows-slot-released:";

    public static string For(Guid taskId) => Prefix + taskId.ToString("N");

    public static bool Is(string? path) => path?.StartsWith(Prefix, StringComparison.Ordinal) == true;
}
