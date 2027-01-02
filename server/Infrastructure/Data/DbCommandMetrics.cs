using Antiphon.Observability;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1403 S0: counts every executing EF command (reader, scalar and non-query, sync and async)
/// by call site, keyed by the command's leading <c>-- &lt;tag&gt;</c> line when that tag carries an
/// allowlisted prefix. Only allowlisted tags enter the diagnostic snapshot. The separate cost
/// series names untagged commands by shape and never exports SQL or parameter values.
/// </summary>
public sealed partial class DbCommandMetrics : DbCommandInterceptor, IDisposable
{
    internal const int MaxTagLength = 64;
    private const int MaxTags = 128;
    private const string Overflow = "rt.overflow";
    private static readonly string[] Prefixes = ["session-state.", "rt.", "prompt-span."];
    private readonly ConcurrentDictionary<string, StrongBox<long>> _tags = new(StringComparer.Ordinal);
    private readonly Meter _meter = new("Antiphon.Db.Commands");
    private readonly Counter<long> _commands;
    private long _total;
    private long _untagged;

    private readonly LiveTiming? _timing;
    private readonly OperationCosts? _costs;
    public DbCommandMetrics(LiveTiming? timing = null, OperationCosts? costs = null)
    {
        _timing = timing;
        _costs = costs;
        _commands = _meter.CreateCounter<long>("db.commands");
    }

    /// <summary>The allowlisted leading tag of <paramref name="sql"/>, or null.</summary>
    internal static string? LeadingTag(string sql)
    {
        if (!sql.StartsWith("-- ", StringComparison.Ordinal)) return null;
        var end = sql.IndexOfAny(['\r', '\n'], 3);
        var tag = (end < 0 ? sql[3..] : sql[3..end]).Trim();
        if (tag.Length is 0 or > MaxTagLength || !tag.All(IsTagChar))
            return null;
        return Prefixes.Any(p => tag.StartsWith(p, StringComparison.Ordinal)) ? tag : null;
    }

    /// <summary>
    /// A tag-safe call-site suffix: lower-case letters and digits only, so a caller-derived name
    /// (a member or file name) can extend an allowlisted tag without widening the key alphabet.
    /// </summary>
    internal static string TagSegment(string name) =>
        new(name.ToLowerInvariant().Where(c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9')).ToArray());

    private static bool IsTagChar(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '-';

    private void Record(DbCommand command)
    {
        Interlocked.Increment(ref _total);
        if (LeadingTag(command.CommandText) is not { } tag)
        {
            Interlocked.Increment(ref _untagged);
            _commands.Add(1, new KeyValuePair<string, object?>("call_site", "untagged"));
            return;
        }

        if (!_tags.ContainsKey(tag) && _tags.Count >= MaxTags) tag = Overflow;
        Interlocked.Increment(ref _tags.GetOrAdd(tag, _ => new StrongBox<long>()).Value);
        _commands.Add(1, new KeyValuePair<string, object?>("call_site", tag));
    }

    public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<DbDataReader> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<object> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData,
        InterceptionResult<int> result)
    {
        Record(command);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
        CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Record(command);
        return ValueTask.FromResult(result);
    }

    // CommandText still has EF's parameter placeholders. Never read the bound values.
    private readonly ConcurrentDictionary<string, string> _queryNames = new(StringComparer.Ordinal);
    private readonly HashSet<string> _admittedNames = new(StringComparer.Ordinal);

    private string QueryName(string sql)
    {
        var tag = KnownTag(sql);
        var key = tag ?? sql;
        if (_queryNames.TryGetValue(key, out var cached)) return cached;
        var name = tag ?? Shape(sql);
        lock (_admittedNames)
        {
            if (_admittedNames.Count >= OperationCosts.MaxNames && !_admittedNames.Contains(name))
                return "other";
            _admittedNames.Add(name);
            // Different comments or inline constants can describe the same shape.
            if (_queryNames.Count < OperationCosts.MaxNames) _queryNames.TryAdd(key, name);
            return name;
        }
    }

    // Match only simple identifiers after removing comments and literal values, so e.g.
    // SELECT 'FROM ...' cannot supply a table name. Keep the projection in the fingerprint.
    [GeneratedRegex("""--[^\r\n]*|/\*.*?\*/|\$\w*\$.*?\$\w*\$|'(?:''|[^'])*'|\b[0-9]+(?:\.[0-9]+)?\b""",
        RegexOptions.Singleline | RegexOptions.NonBacktracking)]
    private static partial Regex Literals();

    [GeneratedRegex(@"^(select|insert|update|delete|merge|with)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StatementKind();

    [GeneratedRegex("""\b(?:from|into|update|join)\s+(?:"?[a-z_][a-z_0-9]*"?\.)?"?([a-z_][a-z_0-9]{0,62})\b""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FirstTable();

    private static string Shape(string sql)
    {
        var shape = Literals().Replace(sql, "?").TrimStart('?', ' ', '\t', '\r', '\n');
        var kind = StatementKind().Match(shape);
        var table = FirstTable().Match(shape);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(shape));
        var operation = kind.Success ? kind.Value.ToLowerInvariant() : "sql";
        var relation = table.Success ? table.Groups[1].Value : "unknown";
        return $"{operation} {relation} #{Convert.ToHexStringLower(hash.AsSpan(0, 5))}";
    }

    // Only exact code-owned tags can replace a shape.
    // The fallback's suffix is a caller, not another query.
    private static string? KnownTag(string sql)
    {
        if (!sql.StartsWith("-- ", StringComparison.Ordinal)) return null;
        var line = sql.AsSpan(3);
        var end = line.IndexOfAny('\r', '\n');
        if (end >= 0) line = line[..end];
        if (line.StartsWith("session-state.fallback.", StringComparison.Ordinal)) return "session-state.fallback";
        return line switch
        {
            "session-state.seed" or "session-state.pins" or "session-state.fallback" or "session-state.identity"
                or "session-state.binding" or "rt.check.completion-note" or "rt.reconcile.exit-evidence"
                or "rt.runner-binding" or "rt.boot-reply.exists" or "rt.recovery.observe" or "rt.recovery.frontier"
                or "rt.ingest.prelude" or "rt.activity.write" or "rt.diag.pgss" or "prompt-span.read"
                or "prompt-span.tail" or "prompt-span.stamp" or "prompt-span.proof" or "CardFileBoardLookup"
                or "CommitRecoveryObligations.LoadAbandonedForSavedFailure" or "CommitRecoveryObligations.LoadUnresolved"
                or "Context fullness diagnostic" or "TaskDeadline.BlockedIntervals" or "stale-working.discovery"
                or "stale-working.reconcile" or "land-reconcile-compiled" or "ReviewRoundGuard" => line.ToString(),
            _ => null
        };
    }

    private void Completed(CommandEndEventData data, bool success, int rows = -1)
    {
        _timing?.RecordExternal(ExternalOperation.Database, data.Duration, success);
        _costs?.Command(QueryName(data.Command.CommandText), data.Duration, rows);
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    { Completed(eventData, true); return result; }
    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    { Completed(eventData, true); return ValueTask.FromResult(result); }
    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    { Completed(eventData, true); return result; }
    public override ValueTask<object?> ScalarExecutedAsync(DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    { Completed(eventData, true); return ValueTask.FromResult(result); }
    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    { Completed(eventData, true, result); return result; }
    public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    { Completed(eventData, true, result); return ValueTask.FromResult(result); }
    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) =>
        Completed(eventData, false);
    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    { CommandFailed(command, eventData); return Task.CompletedTask; }
    public override void CommandCanceled(DbCommand command, CommandEndEventData eventData) =>
        Completed(eventData, false);
    public override Task CommandCanceledAsync(DbCommand command, CommandEndEventData eventData, CancellationToken cancellationToken = default)
    { CommandCanceled(command, eventData); return Task.CompletedTask; }

    public Snapshot Read() => new(Interlocked.Read(ref _total), Interlocked.Read(ref _untagged),
        _tags.ToDictionary(p => p.Key, p => Interlocked.Read(ref p.Value.Value), StringComparer.Ordinal));

    public void Dispose() => _meter.Dispose();

    /// <param name="Total">Every executing command: reader, scalar and non-query.</param>
    /// <param name="Untagged">Commands with no allowlisted leading tag.</param>
    /// <param name="Tags">Per allowlisted call-site tag.</param>
    public sealed record Snapshot(long Total, long Untagged, IReadOnlyDictionary<string, long> Tags);
}
