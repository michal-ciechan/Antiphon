using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;

namespace Antiphon.Tests.TestHelpers;

internal sealed record CapturedTranscriptCommand(string Sql, NpgsqlParameter[] Parameters)
{
    public object Evidence() => new { Sql, parameters = Parameters.Select(p =>
        new { p.ParameterName, type = p.NpgsqlDbType.ToString(), clrType = p.Value?.GetType().FullName, p.Value }) };
}

internal sealed class TranscriptCommandCapture : DbCommandInterceptor
{
    private readonly ConcurrentQueue<CapturedTranscriptCommand> _commands = new();
    public IReadOnlyCollection<CapturedTranscriptCommand> Commands => _commands;
    public IEnumerable<CapturedTranscriptCommand> Reads => _commands.Where(c =>
        c.Sql.Contains("\"TranscriptEntries\"", StringComparison.Ordinal) &&
        Regex.IsMatch(c.Sql, @"(?m)^\s*SELECT\b"));
    public IEnumerable<CapturedTranscriptCommand> Membership => Reads.Where(c =>
        c.Sql.Contains("t.\"Uuid\", t.\"Kind\"", StringComparison.Ordinal));
    public void Clear() => _commands.Clear();

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        _commands.Enqueue(new CapturedTranscriptCommand(command.CommandText,
            command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray()));
        return ValueTask.FromResult(result);
    }
}
