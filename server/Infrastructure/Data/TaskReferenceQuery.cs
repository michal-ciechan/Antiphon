using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-2896 S1. Renders predicate pieces for one table alias against the EF model, so an enum literal matches how its
/// column is stored (integer or name). <see cref="Cutoff"/> is the retention cutoff parameter.
/// </summary>
public sealed class TaskReferenceSqlScope(IModel model, string table, string alias, bool scoped = false)
{
    public const string CutoffParameter = "@retention_cutoff";

    /// <summary>CARD-2896 S3. The task ids a scoped query is limited to (uuid[]).</summary>
    public const string TargetsParameter = "@retention_targets";

    /// <summary>CARD-2896 S3. The same ids as lower-case text, with their eight-character short ids (text[]).</summary>
    public const string TargetTextsParameter = "@retention_target_texts";

    public string Table => table;
    public string Alias => alias;
    public string Cutoff => CutoffParameter;

    /// <summary>
    /// CARD-2896 S3. Whether the query reads only for <see cref="TargetsParameter"/>: the fresh check inside the delete transaction
    /// must not scan the whole table for a batch of at most a few dozen tasks.
    /// </summary>
    public bool Scoped => scoped;

    public TaskReferenceSqlScope For(string otherTable, string otherAlias) => new(model, otherTable, otherAlias, scoped);

    /// <summary>
    /// CARD-2896 S3. The texts a text or JSON value naming one of <paramref name="targets"/> can hold once trimmed and lower-cased:
    /// every form <see cref="Guid.TryParse(string?, out Guid)"/> reads back (D, N, B, P), and the eight-character short id.
    /// </summary>
    public static string[] TargetTexts(IEnumerable<Guid> targets) =>
        targets.SelectMany(id => new[] { id.ToString("D"), id.ToString("N"), id.ToString("B"), id.ToString("P"), id.ToString("N")[..8] })
            .Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>CARD-2896 S3. <c> AND task id column is a target</c> when scoped, nothing otherwise.</summary>
    public string OnlyTargets(string taskIdColumn) => scoped ? $" AND {taskIdColumn} = ANY({TargetsParameter})" : "";

    public string In<T>(string column, params T[] values) where T : struct, Enum =>
        $"""{alias}."{column}" IN ({Literals(column, values)})""";

    /// <summary>A null column counts as outside the values: in doubt, the row stays open.</summary>
    public string NotIn<T>(string column, params T[] values) where T : struct, Enum =>
        Property(column).IsNullable
            ? $"""({alias}."{column}" IS NULL OR {alias}."{column}" NOT IN ({Literals(column, values)}))"""
            : $"""{alias}."{column}" NOT IN ({Literals(column, values)})""";

    private string Literals<T>(string column, T[] values) where T : struct, Enum
    {
        if (values.Length == 0)
            throw new ArgumentException("At least one value is needed.", nameof(values));
        var mapping = (RelationalTypeMapping)Property(column).GetTypeMapping();
        var byName = (mapping.Converter?.ProviderClrType ?? mapping.ClrType) == typeof(string);
        return string.Join(", ", values.Select(value => byName
            ? $"'{value}'"
            : Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)));
    }

    public IProperty Property(string column) =>
        model.GetEntityTypes()
            .Where(entity => entity.GetTableName() == table)
            .SelectMany(entity => entity.GetProperties())
            .FirstOrDefault(property => property.GetColumnName() == column)
        ?? throw new InvalidOperationException($"No column {table}.{column} in the model.");
}

/// <summary>A raw reference row: the target is text so a short id can be resolved afterwards.</summary>
internal sealed record TaskReferenceRow(int Entry, Guid? OwnerTaskId, string? Target);

/// <summary>CARD-2896 S1. Builds the reference queries from <see cref="TaskReferenceInventory"/>.</summary>
public static class TaskReferenceQuery
{
    /// <summary>
    /// One <c>UNION ALL</c> part per generated entry. Columns: <c>Entry</c> (index into <paramref name="references"/>),
    /// <c>OwnerTaskId</c> (null for a hold) and <c>Target</c> (text).
    /// </summary>
    public static string BuildReferences(IModel model, IReadOnlyList<TaskReference> references, bool scoped = false)
    {
        var parts = new List<string>();
        for (var i = 0; i < references.Count; i++)
        {
            var reference = references[i];
            if (!reference.Generated)
                continue;
            parts.Add(Part(model, reference, i, scoped));
        }
        return string.Join("\nUNION ALL\n", parts);
    }

    /// <summary>
    /// Old terminal tasks that an existence dependency keeps. Columns as <see cref="BuildReferences"/>, with
    /// <c>Entry</c> indexing <paramref name="dependencies"/>. Only tasks that retention could otherwise select are read.
    /// </summary>
    public static string BuildExistenceHolds(IModel model, IReadOnlyList<TaskExistenceDependency> dependencies, bool scoped = false)
    {
        var q = new TaskReferenceSqlScope(model, "AgentTasks", "t", scoped);
        var old = $"""
            COALESCE(t."CompletedAt", t."CreatedAt") < {q.Cutoff}
                AND {q.In("Status", Domain.Enums.AgentTaskStatus.Succeeded, Domain.Enums.AgentTaskStatus.Failed, Domain.Enums.AgentTaskStatus.Canceled)}
            """;
        return string.Join("\nUNION ALL\n", dependencies.Select((dependency, i) => $"""
            SELECT {i} AS "Entry", NULL::uuid AS "OwnerTaskId", t."Id"::text AS "Target"
            FROM "AgentTasks" t
            WHERE {old}{q.OnlyTargets("t.\"Id\"")} AND ({dependency.HeldWhen(q)})
            """));
    }

    private static string JsonPath(string[] path) =>
        string.Concat(path.Select((key, i) => (i == path.Length - 1 ? " ->> '" : " -> '") + key + "'"));

    private static string Part(IModel model, TaskReference reference, int index, bool scoped)
    {
        var q = new TaskReferenceSqlScope(model, reference.Table, "r", scoped);
        var column = $"""r."{reference.Column}" """.TrimEnd();
        var target = reference.Form switch
        {
            TaskReferenceForm.Column => $"{column}::text",
            TaskReferenceForm.Json or TaskReferenceForm.JsonIdOrShortId =>
                // No braces: the raw query text goes through string.Format, so a #>> path literal would not survive.
                $"CASE WHEN pg_input_is_valid({column}::text, 'jsonb') THEN {column}::text::jsonb{JsonPath(reference.JsonPath!)} END",
            _ => throw new InvalidOperationException($"{reference.Name} is not read by the generated query."),
        };
        var owner = reference.Decision == TaskReferenceDecision.KeepsTarget
            ? $"""r."{reference.OwnerColumn}" """.TrimEnd()
            : "NULL::uuid";
        var open = reference.OpenWhen is { } predicate ? $" AND ({predicate(q)})" : "";
        // Scoped: a uuid column keeps its index; a text or JSON value is compared as the lower-case text a target can be written as.
        var only = !scoped ? ""
            : reference.Form == TaskReferenceForm.Column && (Nullable.GetUnderlyingType(q.Property(reference.Column).ClrType) ?? q.Property(reference.Column).ClrType) == typeof(Guid)
                ? $" AND {column} = ANY({TaskReferenceSqlScope.TargetsParameter})"
                : $" AND lower(regexp_replace({target}, '^[[:space:]]+|[[:space:]]+$', '', 'g')) = ANY({TaskReferenceSqlScope.TargetTextsParameter})";
        return $"""
            SELECT {index} AS "Entry", {owner} AS "OwnerTaskId", {target} AS "Target"
            FROM "{reference.Table}" r
            WHERE {column} IS NOT NULL{open}{only}
            """;
    }
}
