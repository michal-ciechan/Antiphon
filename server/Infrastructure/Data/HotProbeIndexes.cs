namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-2906. The partial indexes for the empty queue and task probes, and the
/// startup statement that skips a valid match, raises on an unusable one, and
/// otherwise builds with plain <c>CREATE INDEX</c> while the heap is below 1 GB.
/// See docs/database-migrations.md.
/// </summary>
public static class HotProbeIndexes
{
    public const long HeapLimitBytes = 1024L * 1024 * 1024;
    public const string Procedure = "docs/database-migrations.md#card-2906-queue-probe-indexes";

    public const string DeliveredSpillName = "IX_SessionQueuedMessages_DeliveredSpillReceipt";
    public const string DeliveredSpillFilter =
        "((\"Status\" = 1) AND (\"DeliveryVerdict\" = 0) AND (\"RemoteSpillBody\" IS NOT NULL) AND (\"DeliveryAttempts\" > 0))";

    public const string InterruptedSentName = "IX_SessionQueuedMessages_InterruptedSent";
    public const string InterruptedSentFilter =
        "((\"Status\" = 1) AND (\"DeliveryVerdict\" IS NULL) AND (\"LastDeliveryStartedAt\" IS NOT NULL))";

    public const string ReleasedSeatName = "IX_AgentTasks_ReleasedSeatAnswer";
    public const string ReleasedSeatFilter =
        "((\"ReleasedSeatAnswerId\" IS NOT NULL) AND (\"ReleasedSeatAnswer\" IS NOT NULL))";

    public const string UnreleasedSlotName = "IX_AgentTasks_UnreleasedWorkspaceSlot";
    public const string UnreleasedSlotFilter =
        "((\"RemoteWorkspaceSlotId\" IS NOT NULL) AND (\"RemoteWorkspaceSlotReleasedAt\" IS NULL))";

    public const string CompletionHoldName = "IX_SessionQueuedMessages_CompletionHold";
    public const string CompletionHoldFilter =
        "((\"Status\" = 0) AND (\"DeliveryAttempts\" = 0) AND (\"SourceTaskId\" IS NOT NULL) AND (\"ContentDigest\" IS NOT NULL) AND (\"HoldUntil\" IS NOT NULL))";

    /// <summary>
    /// The few land events from before land requests, out of every task event. The attention feed reads them each time,
    /// and the types are its <c>HistoricalLandEventTypes</c>.
    /// </summary>
    public const string HistoricalLandName = "IX_AgentTaskEvents_HistoricalLand";
    public const string HistoricalLandFilter =
        "((\"LandRequestId\" IS NULL) AND (\"Type\" = ANY (ARRAY[21, 22, 24, 29, 30])))";

    // Keep each published migration's index list independent.
    public static string EnsureHistoricalLandSql { get; } = Build([
        Spec("AgentTaskEvents", HistoricalLandName, HistoricalLandFilter,
            ["\"AgentTaskId\"", "\"At\""], ["uuid_ops", "timestamptz_ops"]),
    ]);

    /// <summary>The tasks of a pool agent. The dispatcher asks for them several times in every tick.</summary>
    public const string TaskAgentName = "IX_AgentTasks_AgentId_Assigned";
    public const string TaskAgentFilter = "(\"AgentId\" IS NOT NULL)";

    /// <summary>The tasks a session started.</summary>
    public const string TaskParentName = "IX_AgentTasks_ParentSessionId";
    public const string TaskParentFilter = "(\"ParentSessionId\" IS NOT NULL)";

    public static string EnsureTaskOwnerSql { get; } = Build([
        Spec("AgentTasks", TaskAgentName, TaskAgentFilter, ["\"AgentId\""], ["uuid_ops"]),
        Spec("AgentTasks", TaskParentName, TaskParentFilter, ["\"ParentSessionId\""], ["uuid_ops"]),
    ]);

    /// <summary>
    /// <c>IX_AgentTasks_AgentId</c> held only the tasks with a requested alias. An index on every assigned task that an
    /// operator built under that name already serves <see cref="EnsureTaskOwnerSql"/>, so the name alone does not decide.
    /// </summary>
    public const string DropAliasAgentIndexSql = """
        DO $drop$
        BEGIN
            IF EXISTS (SELECT 1 FROM pg_index i WHERE i.indexrelid = to_regclass('"IX_AgentTasks_AgentId"')
                AND pg_get_expr(i.indpred, i.indrelid) = '("RequestedModelAlias" IS NOT NULL)') THEN
                DROP INDEX "IX_AgentTasks_AgentId";
            END IF;
        END
        $drop$;
        """;

    public static string EnsureCompletionHoldSql { get; } = Build([
        Spec("SessionQueuedMessages", CompletionHoldName, CompletionHoldFilter,
            ["\"AgentSessionId\"", "\"HoldUntil\""], ["uuid_ops", "timestamptz_ops"]),
    ]);

    public static string EnsureSql { get; } = Build(
        [
            // AgentTasks first: a heap that is not below 1 GB raises before a later CREATE INDEX.
            Spec("AgentTasks", ReleasedSeatName, ReleasedSeatFilter,
                ["\"ReleasedSeatAnswerAcceptedAt\"", "\"Id\""],
                ["timestamptz_ops", "uuid_ops"]),
            Spec("AgentTasks", UnreleasedSlotName, UnreleasedSlotFilter,
                ["\"CompletedAt\"", "\"Id\""],
                ["timestamptz_ops", "uuid_ops"]),
            Spec("SessionQueuedMessages", DeliveredSpillName, DeliveredSpillFilter,
                ["\"AgentSessionId\""],
                ["uuid_ops"]),
            Spec("SessionQueuedMessages", InterruptedSentName, InterruptedSentFilter,
                ["\"AgentSessionId\"", "\"LastDeliveryStartedAt\"", "\"Sequence\""],
                ["uuid_ops", "timestamptz_ops", "int8_ops"]),
        ]);

    private static string Build(Probe[] specs)
    {
        return "DO $index$\nDECLARE\n"
            + "    heap_bytes bigint;\n"
            + "    candidate record;\n"
            + "    target_table regclass;\n"
            + "BEGIN\n"
            + string.Concat(specs.Select(Block))
            + "END\n$index$;\n";
    }

    private static Probe Spec(string table, string name, string filter, string[] columns, string[] opclasses) =>
        new(table, name, filter, columns, opclasses);

    private static string Block(Probe spec)
    {
        var joins = new System.Text.StringBuilder();
        var checks = new System.Text.StringBuilder();
        for (var i = 0; i < spec.Columns.Length; i++)
        {
            joins.Append(
                $"                            LEFT JOIN pg_opclass opc{i} ON opc{i}.oid = i.indclass[{i}]\n");
            checks.Append(
                $"                                    AND opc{i}.opcnamespace = 'pg_catalog'::regnamespace AND opc{i}.opcname = '{spec.Opclasses[i]}'\n");
            checks.Append(
                $"                                    AND CASE WHEN c.relkind = 'i' THEN pg_get_indexdef(c.oid, {i + 1}, false) = '{spec.Columns[i]}' ELSE false END\n");
        }
        var optionText = string.Join(" ", spec.Columns.Select(_ => "0"));
        var columns = string.Join(", ", spec.Columns);
        var filter = spec.Filter.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
            BEGIN
                -- {{spec.Name}}
                target_table := to_regclass('"{{spec.Table}}"');
                WITH index_identity AS (
                        SELECT c.oid, c.relname, n.nspname, c.relkind, c.relowner, i.indrelid,
                            i.indisvalid, i.indisready, i.indislive, i.indisunique, i.indisexclusion,
                            CASE WHEN c.relkind = 'i' THEN pg_get_expr(i.indpred, i.indrelid) ELSE NULL END AS indpred_text,
                            CASE WHEN c.relkind = 'i' THEN i.indoption::text ELSE NULL END AS option_text,
                            CASE WHEN c.relkind = 'i' THEN i.indcollation::text ELSE NULL END AS collation_text,
                            (c.relkind = 'i' AND c.relowner = t.relowner AND i.indrelid = t.oid
                                AND c.relnamespace = t.relnamespace
                                AND a.amname = 'btree' AND NOT i.indisunique AND NOT i.indisexclusion
                                AND i.indnatts = {{spec.Columns.Length}} AND i.indnkeyatts = {{spec.Columns.Length}}
                                AND i.indoption::text = '{{optionText}}' AND i.indcollation::text = '{{optionText}}'
            {{checks}}                                AND CASE WHEN i.indpred IS NOT NULL THEN pg_get_expr(i.indpred, i.indrelid) = '{{filter}}' ELSE false END)
                                IS TRUE AS matches
                        FROM pg_class t
                        JOIN pg_namespace n ON n.oid = t.relnamespace
                        JOIN pg_class c ON c.relnamespace = t.relnamespace
                        LEFT JOIN pg_index i ON i.indexrelid = c.oid
                        LEFT JOIN pg_am a ON a.oid = c.relam
            {{joins}}                        WHERE t.oid = target_table AND (i.indrelid = t.oid OR c.relname = '{{spec.Name}}')
                    )
                    SELECT * INTO candidate FROM index_identity
                    WHERE matches OR relname = '{{spec.Name}}'
                    ORDER BY (relname = '{{spec.Name}}') DESC,
                        (indisvalid AND indisready AND indislive) DESC NULLS LAST, oid
                    LIMIT 1;

                IF FOUND THEN
                    IF NOT candidate.matches THEN
                        RAISE EXCEPTION 'Hot probe index % does not match the expected identity (oid=%, kind=%, table=%, owner=%, indisunique=%, indisexclusion=%). See {{Procedure}}.',
                            candidate.relname, candidate.oid, candidate.relkind, candidate.indrelid, candidate.relowner,
                            candidate.indisunique, candidate.indisexclusion
                            USING DETAIL = format('definition=%s pred=%s option=%s collation=%s',
                                CASE WHEN candidate.relkind = 'i' THEN pg_get_indexdef(candidate.oid) ELSE '' END,
                                candidate.indpred_text, candidate.option_text, candidate.collation_text);
                    END IF;
                    IF NOT (candidate.indisvalid AND candidate.indisready AND candidate.indislive) THEN
                        RAISE EXCEPTION 'Hot probe index % is unusable (oid=%, indisvalid=%, indisready=%, indislive=%). Drop it with DROP INDEX CONCURRENTLY. See {{Procedure}}.',
                            candidate.relname, candidate.oid, candidate.indisvalid, candidate.indisready, candidate.indislive;
                    END IF;
                    RAISE LOG 'Skipping hot probe index %.% (oid=%); it is already valid.',
                        candidate.nspname, candidate.relname, candidate.oid;
                ELSE
                    heap_bytes := pg_relation_size(target_table);
                    IF heap_bytes >= {{HeapLimitBytes}} THEN
                        RAISE EXCEPTION 'No usable hot probe index % found. % heap is % bytes, which is not below {{HeapLimitBytes}} bytes. See {{Procedure}}.',
                            '{{spec.Name}}', '{{spec.Table}}', heap_bytes;
                    END IF;
                    CREATE INDEX "{{spec.Name}}" ON "{{spec.Table}}" ({{columns}}) WHERE {{spec.Filter}};
                END IF;
            END;

            """;
    }

    private sealed record Probe(string Table, string Name, string Filter, string[] Columns, string[] Opclasses);
}
