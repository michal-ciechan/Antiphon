using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// GitHub #289 (CARD-2517): the rules for a person's editable profile (short alias and display name) and who may change it.
/// A person edits their own; an operator edits a service account's. Nobody else edits anyone.
/// </summary>
public static class PersonProfiles
{
    public const int DisplayNameMaxLength = 200;

    private static readonly System.Text.RegularExpressions.Regex BotWord = new("(^|[-_.])bot($|[-_.])",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// A bot or automation login: a code-host app (<c>name[bot]</c>), a "bot" word (<c>ci-bot</c>, as the review queue's
    /// GitHub #287 rule reads it), an <c>svc-</c> account, Antiphon's delegates or the release train. The client shows these with
    /// a robot icon.
    /// </summary>
    public static bool IsServiceAccount(string login)
    {
        var value = login.Trim();
        return value.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)
            || BotWord.IsMatch(value)
            || value.StartsWith("svc-", StringComparison.OrdinalIgnoreCase)
            || value.Contains("delegate", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "release-train", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether <paramref name="viewerLogin"/> may edit <paramref name="targetLogin"/>'s alias and display name.</summary>
    public static bool CanEdit(string viewerLogin, bool viewerIsOperator, string targetLogin) =>
        string.Equals(viewerLogin.Trim(), targetLogin.Trim(), StringComparison.OrdinalIgnoreCase)
        || (viewerIsOperator && IsServiceAccount(targetLogin));

    /// <summary>
    /// The stored alias: trimmed and upper-cased, 1 to <see cref="User.ShortAliasMaxLength"/> letters or digits. Null or blank
    /// clears it (the avatar falls back to initials).
    /// </summary>
    public static string? NormaliseAlias(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
            return null;
        var value = alias.Trim().ToUpperInvariant();
        if (value.Length > User.ShortAliasMaxLength)
            throw new ValidationException("ShortAlias", $"A short alias is at most {User.ShortAliasMaxLength} characters.");
        if (!value.All(char.IsLetterOrDigit))
            throw new ValidationException("ShortAlias", "A short alias is letters and digits only.");
        return value;
    }

    /// <summary>The stored display name: trimmed, at most <see cref="DisplayNameMaxLength"/> characters. Blank clears it.</summary>
    public static string? NormaliseDisplayName(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
            return null;
        var value = displayName.Trim();
        if (value.Length > DisplayNameMaxLength)
            throw new ValidationException("DisplayName", $"A display name is at most {DisplayNameMaxLength} characters.");
        if (value.Any(char.IsControl))
            throw new ValidationException("DisplayName", "A display name cannot contain control characters.");
        return value;
    }

    /// <summary>The address to show: null for the placeholder a person with no known e-mail gets.</summary>
    public static string? VisibleEmail(User user) =>
        string.IsNullOrWhiteSpace(user.Email) || user.Email.EndsWith("@users.antiphon.local", StringComparison.OrdinalIgnoreCase)
            ? null
            : user.Email;
}
