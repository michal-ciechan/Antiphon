using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>What a step does to its rows.</summary>
public enum TaskTreeDeleteKind
{
    /// <summary>The rows are deleted.</summary>
    Delete,

    /// <summary>The rows stay and a foreign key column is set to null (the database would do it on delete).</summary>
    SetNull,
}

/// <summary>
/// CARD-2896 S3. One step of deleting a task tree. <see cref="Where"/> selects the rows over alias <see cref="Alias"/> with
/// <see cref="TaskTreeDeletePlan.MembersParameter"/> and <see cref="TaskTreeDeletePlan.RootsParameter"/>; <see cref="Member"/> is the
/// member task each row belongs to; <see cref="Key"/> is the primary key column when it is a single column (null otherwise).
/// </summary>
public sealed record TaskTreeDeleteStep(string Name, string Table, string Alias, string? Key, string Member, string Where,
    TaskTreeDeleteKind Kind = TaskTreeDeleteKind.Delete, string? NulledColumn = null)
{
    /// <summary>
    /// A foreign key of the table onto itself that the database does not resolve (AgentTasks.ParentTaskId): the write deletes only
    /// rows nothing selected still references, and runs again until it deletes nothing.
    /// </summary>
    public string? LeafColumn { get; init; }

    /// <summary>
    /// A foreign key (<c>Table.Column</c>) whose every referencing row this step deletes, because it selects exactly the rows that
    /// reference rows another step deletes. No row that stays can reference through it, so it is no hold.
    /// </summary>
    public string? Covers { get; init; }

    /// <summary>
    /// How many rows a database cascade from this step's rows would delete: rows of tables that cascade from it and that no earlier
    /// step removed. Run before the step; it must be zero, so the archive holds every row the delete removes. Null: nothing cascades.
    /// </summary>
    public string? CascadeSql { get; init; }

    private string Leaf => LeafColumn is null ? ""
        : $"""
             AND NOT EXISTS (SELECT 1 FROM "{Table}" leaf WHERE leaf."{LeafColumn}" = {Alias}."{Key}")
            """.TrimEnd();

    /// <summary>The rows as (member, to_jsonb text), locked, so they cannot change before the step runs.</summary>
    public string ReadSql => $"""
        SELECT {Member} AS "Member", to_jsonb({Alias})::text AS "Row" FROM "{Table}" {Alias} WHERE {Where} FOR UPDATE OF {Alias}
        """;

    /// <summary>
    /// The statement that changes the rows, returning what it changed. A set-null step returns the row before the change: the
    /// nulled column is put back into the returned row, so it hashes like the archived one.
    /// </summary>
    public string WriteSql => Kind == TaskTreeDeleteKind.Delete
        ? $"""
            DELETE FROM "{Table}" {Alias} WHERE {Where}{Leaf} RETURNING {Member} AS "Member", to_jsonb({Alias})::text AS "Row"
            """
        : $"""
            WITH changed AS (
                SELECT {Alias}.ctid AS row_id, {Member} AS member, {Alias}."{NulledColumn}" AS old_value
                FROM "{Table}" {Alias} WHERE {Where} FOR UPDATE OF {Alias}
            )
            UPDATE "{Table}" {Alias} SET "{NulledColumn}" = NULL FROM changed c WHERE {Alias}.ctid = c.row_id
            RETURNING c.member AS "Member", (to_jsonb({Alias}) || jsonb_build_object('{NulledColumn}', c.old_value))::text AS "Row"
            """;

    /// <summary>
    /// Per member: how many rows the step will archive and their bytes of row text, locking them as <see cref="ReadSql"/> does, so a
    /// batch can be sized before any row text leaves the database.
    /// </summary>
    public string SizeSql => $"""
        SELECT s."Member", count(*)::int AS "Rows", sum(octet_length(s."Row"))::bigint AS "Bytes"
        FROM ({ReadSql}) s
        GROUP BY s."Member"
        """;

    /// <summary>How many rows the step still selects: zero once it has run.</summary>
    public string CountSql => $"""SELECT count(*)::int AS "Value" FROM "{Table}" {Alias} WHERE {Where}""";
}

/// <summary>
/// CARD-2896 S3. A foreign key the database does not resolve on delete (Restrict, NoAction, or one EF resolves in the client), from
/// <see cref="DependentTable"/> into rows a step deletes. A dependent row the deletion does not remove keeps the tree, or the delete
/// would fail with 23503.
/// </summary>
public sealed record TaskTreeRestrictEdge(string DependentTable, string Column, string PrincipalTable, string HoldSql)
{
    public string Name => $"restrict:{DependentTable}.{Column}";
}

/// <summary>
/// CARD-2896 S3. Every row deleting a task tree removes or changes, in an order the foreign keys allow, built from
/// <see cref="TaskReferenceInventory"/> and the EF model. A table goes with the tree when the inventory says so (GoesWithTree, or the
/// closed rows of a HoldsWhileOpen entry); two more steps follow from those: the attempts of a deleted worktree retirement (their foreign
/// key restricts) and the queue rows of a deleted completion note (the note's only message link). A set-null foreign key into a deleted
/// table becomes a set-null step. Children are deleted explicitly, so the archive hashes what was really deleted, and a database cascade
/// afterwards must find nothing. A cascade foreign key from a table outside the plan, or a set-null one into a table other than
/// AgentTasks, is refused when the plan is built.
/// </summary>
public static class TaskTreeDeletePlan
{
    public const string MembersParameter = "@retention_members";
    public const string RootsParameter = "@retention_roots";

    private const string Tasks = "AgentTasks";

    public static IReadOnlyList<TaskTreeDeleteStep> Build(IModel model)
    {
        var steps = new List<TaskTreeDeleteStep>();
        var closed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var reference in TaskReferenceInventory.References.Where(r => r.Form == TaskReferenceForm.Column))
        {
            if (reference.Decision == TaskReferenceDecision.HoldsWhileOpen && reference.ClosedRowsGoWithTree)
            {
                var q = new TaskReferenceSqlScope(model, reference.Table, "r");
                var where = $"""r."{reference.Column}" = ANY({MembersParameter}) AND NOT COALESCE(({reference.OpenWhen!(q)}), TRUE)""";
                closed[reference.Table] = where;
                steps.Add(new(reference.Name, reference.Table, "r", SingleKey(model, reference.Table), $"""r."{reference.Column}" """.TrimEnd(), where));
            }
            else if (reference.Decision == TaskReferenceDecision.GoesWithTree && reference.Table is not Tasks and not "TaskRetentionMarks")
            {
                steps.Add(new(reference.Name, reference.Table, "r", SingleKey(model, reference.Table), $"""r."{reference.Column}" """.TrimEnd(),
                    $"""r."{reference.Column}" = ANY({MembersParameter})"""));
            }
        }

        // The attempts of a retirement that goes: their foreign key restricts the retirement's delete.
        if (closed.TryGetValue("TaskWorktreeRetirements", out var retirements))
            steps.Add(new("TaskWorktreeRetirementAttempts.RetirementId", "TaskWorktreeRetirementAttempts", "a", "Id",
                """(SELECT r."TaskId" FROM "TaskWorktreeRetirements" r WHERE r."Id" = a."RetirementId")""",
                $"""a."RetirementId" IN (SELECT r."Id" FROM "TaskWorktreeRetirements" r WHERE {retirements})""")
            {
                Covers = "TaskWorktreeRetirementAttempts.RetirementId",
            });

        // The queue rows of a note that goes. Either side can hold the only message link.
        if (closed.TryGetValue("AgentTaskLandNotifications", out var notes))
        {
            var link = """(n."Id" = s."SourceLandNotificationId" OR (s."SourceLandNotificationId" IS NULL AND s."Id" = n."QueueMessageId" AND s."SourceTaskId" = n."TaskId"))""";
            var finished = $"""(SELECT r."Id", r."QueueMessageId", r."TaskId" FROM "AgentTaskLandNotifications" r WHERE {notes})""";
            steps.Add(new("SessionQueuedMessages.SourceLandNotificationId", "SessionQueuedMessages", "s", "Id",
                $"""(SELECT n."TaskId" FROM {finished} n WHERE {link} LIMIT 1)""",
                $"""EXISTS (SELECT 1 FROM {finished} n WHERE {link})"""));
        }

        steps.Add(new("TaskRetentionMarks.RootTaskId", "TaskRetentionMarks", "r", "RootTaskId", """r."RootTaskId" """.TrimEnd(),
            $"""r."RootTaskId" = ANY({RootsParameter})"""));

        var tables = steps.Select(s => s.Table).Append(Tasks).ToHashSet(StringComparer.Ordinal);
        foreach (var foreignKey in ReferencingKeys(model, tables))
        {
            var dependent = foreignKey.DeclaringEntityType.GetTableName()!;
            if (foreignKey.DeleteBehavior == DeleteBehavior.Cascade && !tables.Contains(dependent))
                throw new InvalidOperationException(
                    $"{dependent} cascades from {foreignKey.PrincipalEntityType.GetTableName()} but no step deletes it: decide it in TaskReferenceInventory.");
            if (foreignKey.DeleteBehavior != DeleteBehavior.SetNull)
                continue;
            if (foreignKey.PrincipalEntityType.GetTableName() != Tasks || foreignKey.Properties.Count != 1)
                throw new InvalidOperationException($"{dependent} sets null on delete of {foreignKey.PrincipalEntityType.GetTableName()}: not planned.");
            var column = foreignKey.Properties[0].GetColumnName();
            var deleted = steps.FirstOrDefault(s => s.Table == dependent && s.Kind == TaskTreeDeleteKind.Delete);
            var notDeleted = deleted is null ? ""
                : deleted.Key is not { } key || deleted.Alias == "n"
                    ? throw new InvalidOperationException($"{dependent} is deleted and set null by the plan but has no single key.")
                    : $"""
                         AND NOT EXISTS (SELECT 1 FROM "{dependent}" {deleted.Alias} WHERE {deleted.Alias}."{key}" = n."{key}" AND {deleted.Where})
                        """.TrimEnd();
            steps.Add(new($"{dependent}.{column}:set-null", dependent, "n", SingleKey(model, dependent), $"""n."{column}" """.TrimEnd(),
                $"""n."{column}" = ANY({MembersParameter}){notDeleted}""", TaskTreeDeleteKind.SetNull, column));
        }

        var ordered = Order(model, steps);
        ordered.Add(new(Tasks, Tasks, "r", "Id", """r."Id" """.TrimEnd(), $"""r."Id" = ANY({MembersParameter})"""));
        return ordered.Select(step => step.Kind == TaskTreeDeleteKind.Delete ? WithCascade(model, WithLeaf(model, step)) : step).ToList();
    }

    /// <summary>The count of rows that would cascade from the step's rows; a row the step deletes itself does not count.</summary>
    private static TaskTreeDeleteStep WithCascade(IModel model, TaskTreeDeleteStep step)
    {
        var parts = new List<string>();
        var table = new HashSet<string>(StringComparer.Ordinal) { step.Table };
        foreach (var foreignKey in ReferencingKeys(model, table).Where(fk => fk.DeleteBehavior == DeleteBehavior.Cascade))
        {
            if (foreignKey.Properties.Count != 1 || foreignKey.PrincipalKey.Properties.Count != 1)
                throw new InvalidOperationException($"{foreignKey.DeclaringEntityType.GetTableName()} cascades from {step.Table} with a composite key: not planned.");
            var dependent = foreignKey.DeclaringEntityType.GetTableName()!;
            var column = foreignKey.Properties[0].GetColumnName();
            var principalKey = foreignKey.PrincipalKey.Properties[0].GetColumnName();
            var selected = $"""SELECT {step.Alias}."{principalKey}" FROM "{step.Table}" {step.Alias} WHERE {step.Where}""";
            var self = dependent != step.Table ? ""
                : step.Key is null
                    ? throw new InvalidOperationException($"{step.Table} cascades onto itself but has no single key.")
                    : $"""
                         AND d."{step.Key}" NOT IN (SELECT {step.Alias}."{step.Key}" FROM "{step.Table}" {step.Alias} WHERE {step.Where})
                        """.TrimEnd();
            parts.Add($"""(SELECT count(*) FROM "{dependent}" d WHERE d."{column}" IN ({selected}){self})""");
        }
        return parts.Count == 0 ? step : step with { CascadeSql = $"""SELECT ({string.Join(" + ", parts)})::int AS "Value" """.TrimEnd() };
    }

    /// <summary>
    /// The foreign keys into rows a step deletes that the database does not resolve. Not listed: one whose column the inventory already
    /// holds with no open condition, or whose closed rows go with the tree (the rows left behind are the open ones it holds).
    /// </summary>
    public static IReadOnlyList<TaskTreeRestrictEdge> RestrictEdges(IModel model, IReadOnlyList<TaskTreeDeleteStep> steps)
    {
        var deletes = steps.Where(s => s.Kind == TaskTreeDeleteKind.Delete).ToList();
        var tables = deletes.Select(s => s.Table).ToHashSet(StringComparer.Ordinal);
        // Every row such an entry's column names already keeps the tree, or the plan leaves exactly the open rows the entry holds.
        var heldAlways = TaskReferenceInventory.References
            .Where(r => r.Decision == TaskReferenceDecision.HoldsWhileOpen && r.Form == TaskReferenceForm.Column
                && (r.OpenWhen is null || r.ClosedRowsGoWithTree))
            .Select(r => $"{r.Table}.{r.Column}").ToHashSet(StringComparer.Ordinal);
        // A task column the inventory already decides: KeepsTarget holds the target while an owner outside the tree names it, and a
        // same-tree column (ParentTaskId) never points out of the tree. A row breaking that is caught by the delete's 23503 backstop.
        heldAlways.UnionWith(TaskReferenceInventory.References
            .Where(r => r.Table == Tasks && r.Form == TaskReferenceForm.Column
                && r.Decision is TaskReferenceDecision.KeepsTarget or TaskReferenceDecision.GoesWithTree)
            .Select(r => $"{r.Table}.{r.Column}"));
        heldAlways.UnionWith(steps.Where(s => s.Covers is not null).Select(s => s.Covers!));
        var edges = new List<TaskTreeRestrictEdge>();
        foreach (var foreignKey in ReferencingKeys(model, tables))
        {
            if (foreignKey.DeleteBehavior is DeleteBehavior.Cascade or DeleteBehavior.SetNull)
                continue;
            var dependent = foreignKey.DeclaringEntityType.GetTableName()!;
            var principal = foreignKey.PrincipalEntityType.GetTableName()!;
            if (foreignKey.Properties.Count != 1)
                throw new InvalidOperationException($"{dependent} references {principal} with a composite key: not planned.");
            var column = foreignKey.Properties[0].GetColumnName();
            if (heldAlways.Contains($"{dependent}.{column}"))
                continue;
            var step = deletes.Single(s => s.Table == principal);
            var principalKey = foreignKey.PrincipalKey.Properties[0].GetColumnName();
            var dependentStep = deletes.FirstOrDefault(s => s.Table == dependent);
            var dependentKey = SingleKey(model, dependent);
            var stays = dependentStep is null ? ""
                : dependentKey is null
                    ? throw new InvalidOperationException($"{dependent} has no single key to tell its deleted rows apart.")
                    : $"""
                         AND NOT EXISTS (SELECT 1 FROM "{dependent}" {dependentStep.Alias} WHERE {dependentStep.Alias}."{dependentKey}" = d."{dependentKey}" AND {dependentStep.Where})
                        """.TrimEnd();
            var sql = $"""
                SELECT p.member AS "Value" FROM (SELECT {step.Alias}."{principalKey}" AS key, {step.Member} AS member FROM "{principal}" {step.Alias} WHERE {step.Where}) p
                WHERE EXISTS (SELECT 1 FROM "{dependent}" d WHERE d."{column}" = p.key{stays})
                """;
            edges.Add(new(dependent, column, principal, sql));
        }
        return edges;
    }

    /// <summary>
    /// The foreign keys (<c>Table.Column</c>) into rows the plan deletes that the model has the database resolve on delete (cascade or
    /// set null). Each is a planned step or refused by <see cref="Build"/>; a database key that resolves on delete and is not listed
    /// here would remove or change rows the archive does not hold.
    /// </summary>
    public static IReadOnlySet<string> DatabaseResolvedKeys(IModel model, IReadOnlyList<TaskTreeDeleteStep> steps) =>
        ReferencingKeys(model, steps.Where(s => s.Kind == TaskTreeDeleteKind.Delete).Select(s => s.Table).ToHashSet(StringComparer.Ordinal))
            .Where(fk => fk.DeleteBehavior is DeleteBehavior.Cascade or DeleteBehavior.SetNull && fk.Properties.Count == 1)
            .Select(fk => $"{fk.DeclaringEntityType.GetTableName()}.{fk.Properties[0].GetColumnName()}")
            .ToHashSet(StringComparer.Ordinal);

    private static TaskTreeDeleteStep WithLeaf(IModel model, TaskTreeDeleteStep step)
    {
        var self = model.GetEntityTypes().Where(e => e.GetTableName() == step.Table && e.FindOwnership() is null)
            .SelectMany(e => e.GetForeignKeys())
            .Where(fk => fk.PrincipalEntityType.GetTableName() == step.Table && fk.DeleteBehavior is not (DeleteBehavior.Cascade or DeleteBehavior.SetNull))
            .ToList();
        if (self.Count == 0)
            return step;
        if (self.Count > 1 || self[0].Properties.Count != 1 || step.Key is null)
            throw new InvalidOperationException($"{step.Table} references itself in a way the plan cannot order.");
        return step with { LeafColumn = self[0].Properties[0].GetColumnName() };
    }

    private static IEnumerable<IForeignKey> ReferencingKeys(IModel model, IReadOnlySet<string> tables) =>
        model.GetEntityTypes()
            .Where(e => e.GetTableName() is { } name && tables.Contains(name) && e.FindOwnership() is null)
            .SelectMany(e => e.GetReferencingForeignKeys())
            .Where(fk => !fk.IsOwnership && fk.DeclaringEntityType.GetTableName() is not null)
            .Distinct()
            .OrderBy(fk => fk.DeclaringEntityType.GetTableName(), StringComparer.Ordinal)
            .ThenBy(fk => fk.Properties[0].GetColumnName(), StringComparer.Ordinal);

    private static string? SingleKey(IModel model, string table)
    {
        var key = model.GetEntityTypes().First(e => e.GetTableName() == table).FindPrimaryKey();
        return key is { Properties.Count: 1 } ? key.Properties[0].GetColumnName() : null;
    }

    /// <summary>Dependents before principals among the planned tables; set-null steps after the deletes; otherwise as listed.</summary>
    private static List<TaskTreeDeleteStep> Order(IModel model, List<TaskTreeDeleteStep> steps)
    {
        var deletes = steps.Where(s => s.Kind == TaskTreeDeleteKind.Delete).ToList();
        var tables = deletes.Select(s => s.Table).ToHashSet(StringComparer.Ordinal);
        var before = deletes.ToDictionary(s => s.Table, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        foreach (var foreignKey in ReferencingKeys(model, tables))
        {
            var dependent = foreignKey.DeclaringEntityType.GetTableName()!;
            var principal = foreignKey.PrincipalEntityType.GetTableName()!;
            if (dependent != principal && tables.Contains(dependent) && before.TryGetValue(principal, out var set))
                set.Add(dependent);
        }
        // Not a foreign key: the queue-row step finds its rows through the notes, so it runs while they still exist.
        if (before.TryGetValue("AgentTaskLandNotifications", out var notes) && tables.Contains("SessionQueuedMessages"))
            notes.Add("SessionQueuedMessages");
        var ordered = new List<TaskTreeDeleteStep>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        while (ordered.Count < deletes.Count)
        {
            var next = deletes.FirstOrDefault(s => !placed.Contains(s.Table) && before[s.Table].All(placed.Contains))
                ?? throw new InvalidOperationException("The planned tables reference each other in a cycle.");
            ordered.Add(next);
            placed.Add(next.Table);
        }
        ordered.AddRange(steps.Where(s => s.Kind == TaskTreeDeleteKind.SetNull));
        return ordered;
    }
}
