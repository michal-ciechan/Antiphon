namespace Antiphon.FakeLlmApi;

internal sealed record CodexTestHomeInputs(
    string TempRoot,
    string LocalAppData,
    string? ProfileHome,
    string? EnvironmentHome = null,
    string? EnvironmentUserProfile = null,
    string? ParentCodexHome = null,
    string? UserCodexHome = null);
