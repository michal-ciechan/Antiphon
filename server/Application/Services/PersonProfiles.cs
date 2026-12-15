namespace Antiphon.Server.Application.Services;

/// <summary>GitHub #289 (CARD-2517): red scaffold; the rules land with the profile routes.</summary>
public static class PersonProfiles
{
    public const int DisplayNameMaxLength = 200;

    public static bool IsServiceAccount(string login) => throw new NotImplementedException();

    public static bool CanEdit(string viewerLogin, bool viewerIsOperator, string targetLogin) => throw new NotImplementedException();

    public static string? NormaliseAlias(string? alias) => throw new NotImplementedException();

    public static string? NormaliseDisplayName(string? displayName) => throw new NotImplementedException();
}
