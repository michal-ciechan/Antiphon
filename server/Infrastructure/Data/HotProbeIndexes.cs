namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-2906. The partial indexes for the empty queue and task probes, and the
/// startup statement that adopts a matching index or builds one only while the
/// table is still small. Production tables over the inline limit refuse before
/// <c>SHARE ROW EXCLUSIVE</c>. See docs/database-migrations.md.
/// </summary>
public static class HotProbeIndexes
{
    public const int InlineSizeLimitBytes = 8 * 1024 * 1024;
    public const int InlineRowLimit = 100_000;
    public const string InlineBytesSetting = "antiphon.hot_probe_index_inline_bytes";
    public const string InlineRowsSetting = "antiphon.hot_probe_index_inline_rows";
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

    public static string EnsureSql { get; } = Build();

    private static string Build()
    {
        var specs = new[]
        {
            // AgentTasks first: a table over the inline limit refuses before any write lock,
            // including a lock on SessionQueuedMessages later in this statement.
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
        };
        return "DO $index$\nDECLARE\n"
            + "    adopted boolean;\n"
            + "    total_bytes bigint;\n"
            + "    inline_bytes bigint;\n"
            + "    inline_rows integer;\n"
            + "    candidate record;\n"
            + "    target_table regclass;\n"
            + "BEGIN\n"
            + $"    inline_bytes := LEAST({InlineSizeLimitBytes}, GREATEST(0, COALESCE(\n"
            + $"        NULLIF(current_setting('{InlineBytesSetting}', true), '')::bigint, {InlineSizeLimitBytes})));\n"
            + $"    inline_rows := LEAST({InlineRowLimit}, GREATEST(0, COALESCE(\n"
            + $"        NULLIF(current_setting('{InlineRowsSetting}', true), '')::integer, {InlineRowLimit})));\n"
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
                adopted := false;
                LOCK TABLE "{{spec.Table}}" IN ACCESS SHARE MODE;
                target_table := to_regclass('"{{spec.Table}}"');
                FOR attempt IN 1..2 LOOP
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
                        RAISE LOG 'Adopted hot probe index %.% (oid=%).',
                            candidate.nspname, candidate.relname, candidate.oid;
                        adopted := true;
                        EXIT;
                    END IF;

                    total_bytes := pg_total_relation_size(target_table);
                    IF total_bytes >= inline_bytes THEN
                        RAISE EXCEPTION 'No usable hot probe index % found. % is above the inline size limit (% bytes, must be below %). See {{Procedure}}.',
                            '{{spec.Name}}', '{{spec.Table}}', total_bytes, inline_bytes;
                    END IF;
                    IF attempt = 1 THEN
                        LOCK TABLE "{{spec.Table}}" IN SHARE ROW EXCLUSIVE MODE;
                    END IF;
                END LOOP;

                IF NOT adopted THEN
                    IF (SELECT count(*) FROM (SELECT 1 FROM "{{spec.Table}}" LIMIT inline_rows + 1) AS bounded)
                        > inline_rows THEN
                        RAISE EXCEPTION 'No usable hot probe index % found. % is above the inline row limit (% rows). See {{Procedure}}.',
                            '{{spec.Name}}', '{{spec.Table}}', inline_rows;
                    END IF;
                    CREATE INDEX "{{spec.Name}}" ON "{{spec.Table}}" ({{columns}}) WHERE {{spec.Filter}};
                END IF;
            END;

            """;
    }

    private sealed record Probe(string Table, string Name, string Filter, string[] Columns, string[] Opclasses);
}
