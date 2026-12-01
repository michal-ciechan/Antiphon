using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Antiphon.Server.Application.Services;

internal static class LandFailureDiagnostic
{
    // CARD-1729 phase 7: the DTO-only command diagnostics live in Core (LandCommandDiagnostic) so the
    // Git layer can use them; these members forward to it.
    public const int CodeMaxLength = LandCommandDiagnostic.CodeMaxLength;
    public const int ExceptionTypeMaxLength = LandCommandDiagnostic.ExceptionTypeMaxLength;
    public const int CommandMaxLength = LandCommandDiagnostic.CommandMaxLength;

    public const string ConcurrencyConflict = "landing_concurrency_conflict";
    public const string SourceStateChanged = "source_resolution_state_changed";
    public const string PersistenceFailed = "landing_persistence_failed";
    public const string Timeout = "landing_timeout";
    public const string IoError = "landing_io_error";
    public const string AccessDenied = "landing_access_denied";
    public const string Unexpected = "landing_unexpected_exception";
    public const string InterruptedAfterPublication = "landing_interrupted_after_publication";

    private static readonly HashSet<string> AllowedWriters = new(StringComparer.Ordinal)
    {
        "admission", "admission-resume", "admission-supersession", "start", "hold", "yield", "terminal",
        "target-race-retry", "sweep-cancel", "admission-cancel", "mirror-disagreement",
        "needs-resolution", "monitor-sweep", "source-checkpoint",
        "operation-attach", "source-child-start", "protocol-progress", "merge-supersession",
    };

    public static string? CaptureConcurrency(Exception exception)
    {
        if (exception is not DbUpdateConcurrencyException conflict) return null;
        var parts = new List<string>();
        foreach (var entry in conflict.Entries.Take(4))
        {
            var entity = entry.Entity switch
            {
                AgentTaskLandRequest => "AgentTaskLandRequest",
                AgentTask => "AgentTask",
                _ => null,
            };
            if (entity is null) continue;
            try
            {
                var id = entry.Property("Id").CurrentValue is Guid key ? key.ToString("N") : "unknown";
                var original = entry.OriginalValues["ConcurrencyToken"] is Guid before ? before.ToString("N") : "unknown";
                var attempted = entry.CurrentValues["ConcurrencyToken"] is Guid after ? after.ToString("N") : "unknown";
                parts.Add($"entity={entity}; row={id}; originalToken={original}; attemptedToken={attempted}");
            }
            catch (Exception) { parts.Add($"entity={entity}; row=unknown"); }
        }
        return parts.Count == 0 ? "entity=unknown" : string.Join(" | ", parts);
    }

    public static string ObservedDatabaseWriter(AgentTaskLandRequest? row, bool unavailable = false)
    {
        if (unavailable) return "observedToken=unavailable; observedDatabaseWriter=unknown";
        if (row is null) return "observedToken=deleted; observedDatabaseWriter=unknown";
        var writer = row.LastWriterToken == row.ConcurrencyToken && row.LastWriterOperation is { } label
            && AllowedWriters.Contains(label) ? label : "unknown";
        return $"observedToken={row.ConcurrencyToken:N}; observedDatabaseWriter={writer}";
    }

    public static string Classify(Exception exception, bool afterPublication = false)
    {
        if (afterPublication) return InterruptedAfterPublication;
        if (exception is LandSourceResolutionConflictException) return SourceStateChanged;
        if (exception is DbUpdateConcurrencyException) return ConcurrencyConflict;
        if (exception is DbUpdateException) return PersistenceFailed;
        if (exception is TimeoutException) return Timeout;
        if (exception is UnauthorizedAccessException) return AccessDenied;
        if (exception is IOException) return IoError;
        return Unexpected;
    }

    public static string? ExceptionTypeName(Exception? exception) => LandCommandDiagnostic.ExceptionTypeName(exception);

    public static string RedactedFrames(Exception exception)
    {
        try
        {
            var frames = new StackTrace(exception, true).GetFrames();
            if (frames is null || frames.Length == 0) return "unavailable";
            var safe = new List<string>();
            foreach (var frame in frames.Take(16))
            {
                var name = BoundIdentifier(frame.GetMethod()?.Name, 100);
                if (name is null) continue;
                var line = frame.GetFileLineNumber();
                safe.Add(line > 0 ? $"{name}:{line}" : name);
            }
            return safe.Count == 0 ? "unavailable" : string.Join(" <- ", safe);
        }
        catch (Exception) { return "unavailable"; }
    }

    public static string? BoundIdentifier(string? value, int maxLength) => LandCommandDiagnostic.BoundIdentifier(value, maxLength);

    public static string? BoundAsciiCode(string? value, int maxLength = CodeMaxLength) =>
        LandCommandDiagnostic.BoundAsciiCode(value, maxLength);

    public static string? BoundCommand(string? template) => LandCommandDiagnostic.BoundCommand(template);

    public static string CommandTemplate(IReadOnlyList<string> arguments) => LandCommandDiagnostic.CommandTemplate(arguments);

    public static LandInspectionDiagnostic? FromCommand(IReadOnlyList<string> arguments, int exitCode) =>
        LandCommandDiagnostic.FromCommand(arguments, exitCode);

    public static LandInspectionDiagnostic? FromCommandException(LandingGitCommandException exception) =>
        LandCommandDiagnostic.FromCommandException(exception);

    public static LandInspectionDiagnostic? FromIo(Exception exception) => LandCommandDiagnostic.FromIo(exception);

    public static LandInspectionDiagnostic? Sanitize(LandInspectionDiagnostic? diagnostic)
    {
        if (diagnostic is null) return null;
        return new(
            BoundCommand(diagnostic.Command),
            diagnostic.ExitCode,
            BoundAsciiCode(diagnostic.Code),
            BoundIdentifier(diagnostic.ExceptionType, ExceptionTypeMaxLength));
    }

    public static string FormatUnconfirmed(string code, Guid diagnosticId, string? exceptionType,
        AgentTaskLandRequest request, string? concurrencySummary = null)
    {
        var type = exceptionType ?? "Exception";
        return $"land unconfirmed: {code}; diagnostic={diagnosticId:N}; exception={type}; "
            + $"expected={request.ExpectedSourceSha ?? "null"}; local={request.LocalBeforeSha ?? "null"}; "
            + $"remote={request.RemoteSourceSha ?? "null"}; candidate={request.CandidateSourceSha ?? "null"}"
            + (concurrencySummary is null ? "" : $"; phase={BoundIdentifier(request.SourceAdvanceChildOperation, 80) ?? "unknown"}; {concurrencySummary}");
    }

    public static string AppendInspection(string core, AgentTaskLandRequest request)
    {
        if (request.SourceDiagnosticCommand is null && request.SourceDiagnosticExitCode is null
            && request.SourceDiagnosticCode is null)
            return core;
        var parts = new List<string> { core };
        if (request.SourceDiagnosticCommand is not null)
            parts.Add($"command={request.SourceDiagnosticCommand}");
        if (request.SourceDiagnosticExitCode is not null)
            parts.Add($"exit={request.SourceDiagnosticExitCode}");
        if (request.SourceDiagnosticCode is not null)
            parts.Add($"diagnostic={request.SourceDiagnosticCode}");
        return string.Join("; ", parts);
    }

    public static void ApplyInspection(AgentTaskLandRequest request, LandInspectionDiagnostic? diagnostic)
    {
        var safe = Sanitize(diagnostic);
        request.SourceDiagnosticCommand = safe?.Command;
        request.SourceDiagnosticExitCode = safe?.ExitCode;
        request.SourceDiagnosticCode = safe?.Code;
        request.SourceDiagnosticExceptionType = safe?.ExceptionType;
    }
}
