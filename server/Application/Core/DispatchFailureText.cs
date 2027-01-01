namespace Antiphon.Server.Application.Services;

/// <summary>
/// Operator-visible text for an exception that becomes a dispatch failure.
/// CARD-0619: a <see cref="Exceptions.ValidationException"/> carries the refused
/// field on <c>Errors</c>, and <c>Message</c> is often the generic sentence.
/// Lives in Core so the persistence stores that format a failure can share it.
/// </summary>
internal static class DispatchFailureText
{
    /// <summary>AgentTasks.FailureReason and AgentTaskEvents.Detail are varchar(4000).</summary>
    public const int FailureColumn = 4000;

    /// <summary>
    /// Room for the longest prefix in front of a detail:
    /// "Dispatch database retry limit reached after 3 attempts: " (56 chars).
    /// </summary>
    public const int DetailBudget = FailureColumn - 56;

    private static readonly DiagnosticsRedactor Secrets = new(includePaths: true);

    /// <summary>
    /// One walk. True when the chain carries a <see cref="Exceptions.ValidationException"/>,
    /// including one with no field text, so a storage label does not replace the message.
    /// </summary>
    public static bool TryDetail(Exception ex, out string detail)
    {
        if (Find(ex) is not { } validation)
        {
            detail = string.Empty;
            return false;
        }

        if (!HasFieldText(validation))
        {
            detail = ex.Message;
            return true;
        }

        var composed = Compose(ex.Message, validation);
        var clean = Secrets.Redact(ColumnText.WithoutNul(composed) ?? composed);
        detail = ColumnText.Clip(clean, DetailBudget);
        return true;
    }

    /// <summary>
    /// The exception message, with each refused field named when the chain carries a
    /// <see cref="Exceptions.ValidationException"/>. An ordinary exception is returned unchanged.
    /// </summary>
    public static string Detail(Exception ex) =>
        TryDetail(ex, out var named) ? named : ex.Message;

    private static Exceptions.ValidationException? Find(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
            if (current is Exceptions.ValidationException validation)
                return validation;
        return null;
    }

    private static bool HasFieldText(Exceptions.ValidationException validation)
    {
        foreach (var errors in validation.Errors.Values)
        {
            if (errors is null)
                continue;
            foreach (var error in errors)
                if (!string.IsNullOrWhiteSpace(error))
                    return true;
        }

        return false;
    }

    private static string Compose(string message, Exceptions.ValidationException validation)
    {
        var fields = FormatFields(validation);
        if (IsGeneric(message))
            return string.IsNullOrEmpty(validation.Code) ? fields : validation.Code + ": " + fields;

        if (ErrorsPresent(message, validation))
        {
            var missing = validation.Errors.Keys
                .Where(name => name.Length > 0 && message.Contains(name, StringComparison.Ordinal) == false)
                .ToArray();
            return missing.Length == 0 ? message : message + " [" + string.Join(", ", missing) + "]";
        }

        var body = string.IsNullOrEmpty(validation.Code) ? fields : validation.Code + ": " + fields;
        return message + "; " + body;
    }

    private static bool IsGeneric(string message) =>
        string.IsNullOrWhiteSpace(message) || message == "One or more validation errors occurred.";

    private static bool ErrorsPresent(string message, Exceptions.ValidationException validation)
    {
        foreach (var errors in validation.Errors.Values)
        {
            if (errors is null)
                continue;
            foreach (var error in errors)
            {
                if (string.IsNullOrWhiteSpace(error))
                    continue;
                if (!message.Contains(error, StringComparison.Ordinal))
                    return false;
            }
        }

        return true;
    }

    private static string FormatFields(Exceptions.ValidationException validation)
    {
        var parts = new List<string>();
        foreach (var (field, errors) in validation.Errors)
        {
            if (errors is null)
                continue;
            foreach (var error in errors)
            {
                if (string.IsNullOrWhiteSpace(error))
                    continue;
                parts.Add(string.IsNullOrEmpty(field) ? error : field + ": " + error);
            }
        }

        return string.Join("; ", parts);
    }
}
