namespace Antiphon.Server.Application.Settings;

internal static class WindowsPathSettingsValidation
{
    public static bool HasForwardSlash(string? path) => path?.Contains('/') == true;
}
