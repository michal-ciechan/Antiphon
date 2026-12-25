namespace Antiphon.Server.Application.Services;

internal static class OrchestratorWorkspaceMarkerPaths
{
    /// <summary>
    /// CARD-0251 S4: when <paramref name="directory"/> is a dedicated sibling workspace,
    /// return the marker's checkout; otherwise return the directory itself. Used by
    /// the card and delegate commands and their caller attribution.
    /// </summary>
    public static string FollowMarkerOrSelf(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return directory;
        try
        {
            var full = Path.GetFullPath(directory);
            var markerPath = Path.Combine(full, OrchestratorWorkspaceLayout.MarkerFileName);
            if (!File.Exists(markerPath))
                return full;
            if (!OrchestratorWorkspaceLayout.TryParseMarker(File.ReadAllText(markerPath), out var marker))
                return full;
            var checkout = ResolveCheckout(full, marker.Checkout);
            return checkout is not null && Directory.Exists(checkout) ? checkout : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                   or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return directory;
        }
    }

    internal static string? ResolveCheckout(string directory, string checkout)
    {
        try
        {
            var combined = Path.IsPathRooted(checkout) ? checkout : Path.Combine(directory, checkout);
            return Path.GetFullPath(combined);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}
