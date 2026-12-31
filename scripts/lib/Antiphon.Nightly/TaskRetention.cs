// CARD-2896 S4: the operator side of task retention. The CLI runs it as
//
//   antiphon-scripts task-retention list [--root <task-id>] [--limit <n>]
//   antiphon-scripts task-retention restore --root <task-id> [--archive <archive-id>] [--execute] [--again] [--by <name>]
//   antiphon-scripts task-retention prune-archives [--execute]
//
// (scripts/antiphon task-retention on sh, scripts\antiphon.cmd task-retention on Windows).
//
// list: GET /api/operator/task-retention/archives, the archives of deleted task trees, newest first (ids, times, counts, sizes;
// never row content). restore: POST /api/operator/task-retention/restore. Without --execute it is a dry run: the server does the
// whole restore in one transaction and rolls it back, and the answer says what would come back. --execute puts the tree back with
// its original ids; --again allows an archive that was restored before; --by names who asked (default: the account name).
// prune-archives: POST /api/operator/task-retention/archives/prune, the archives' own retention (Retention:TaskRetentionArchiveDays):
// a dry run unless --execute, refused by the server while Retention:TaskRetentionMode is Off.
//
// Every call sends the operator token (read from the token file, never printed). Output (host.Out): the server's answer as indented
// JSON. Exit 0 answered (restore: Restored, or WouldRestore on a dry run); 1 the token file is missing, the request failed, or the
// restore was refused (its status and detail on host.Error); 2 usage (NightlyUsageException). Plain C#: no PowerShell types. ASCII
// only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The task-retention command's options.</summary>
    public sealed class TaskRetentionOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "task-retention <list [--root <task-id>] [--limit <n>] | restore --root <task-id> [--archive <archive-id>] [--execute] [--again] [--by <name>] | prune-archives [--execute]>";

        private static readonly string[] Verbs = { "list", "restore", "prune-archives" };

        /// <summary>list, restore or prune-archives.</summary>
        public string Verb { get; init; } = "";

        /// <summary>The root task id of the tree (list: optional filter; restore: required).</summary>
        public Guid? Root { get; init; }

        /// <summary>restore: the archive to use; null: the newest of the tree not yet restored.</summary>
        public Guid? Archive { get; init; }

        /// <summary>list: how many archives (1 to 1000).</summary>
        public int Limit { get; init; } = 100;

        /// <summary>restore and prune-archives: change data; false is a dry run.</summary>
        public bool Execute { get; init; }

        /// <summary>restore: allow an archive that was restored before.</summary>
        public bool Again { get; init; }

        /// <summary>restore: who asks (recorded on the archive).</summary>
        public string By { get; init; } = "";

        /// <summary>The API base (ANTIPHON_API), without a trailing slash.</summary>
        public string Api { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The operator token file's path.</summary>
        public string OperatorTokenFile { get; init; } = "";

        /// <summary>
        /// The arguments after the command name: the verb first, then its flags. The API, the token file and the default --by come
        /// from the CLI. A missing or unknown verb, a flag the verb does not take, an id that is not a GUID or a limit outside 1 to
        /// 1000 is a NightlyUsageException.
        /// </summary>
        public static TaskRetentionOptions Parse(IReadOnlyList<string> arguments, string api, string operatorTokenFile, string defaultBy)
        {
            var given = arguments ?? Array.Empty<string>();
            var verb = given.Count == 0 ? "" : given[0];
            if (!Verbs.Contains(verb, StringComparer.Ordinal))
                throw new NightlyUsageException("the first argument is the verb: list, restore or prune-archives, not '" + verb + "'");
            var flags = NightlyArgs.Parse(given.Skip(1).ToArray(), new[] { "--root", "--archive", "--limit", "--by" }, new[] { "--execute", "--again" });
            var allowed = verb switch
            {
                "list" => new[] { "--root", "--limit" },
                "restore" => new[] { "--root", "--archive", "--execute", "--again", "--by" },
                _ => new[] { "--execute" },
            };
            foreach (var flag in new[] { "--root", "--archive", "--limit", "--by", "--execute", "--again" })
            {
                if (flags.Has(flag) && !allowed.Contains(flag, StringComparer.Ordinal))
                    throw new NightlyUsageException(verb + " does not take " + flag);
            }
            var root = Id(flags, "--root");
            if (verb == "restore" && root is null) throw new NightlyUsageException("restore requires --root <task-id> (the tree's root task)");
            var limit = 100;
            if (flags.Has("--limit") && (!int.TryParse(flags.Value("--limit"), NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit < 1 || limit > 1000))
                throw new NightlyUsageException("--limit takes a whole number from 1 to 1000");
            var by = flags.Value("--by", defaultBy ?? "");
            if (flags.Has("--by") && string.IsNullOrWhiteSpace(by)) throw new NightlyUsageException("--by needs a non-empty name");
            if (by.Length > 200) throw new NightlyUsageException("--by is at most 200 characters");
            return new TaskRetentionOptions
            {
                Verb = verb,
                Root = root,
                Archive = Id(flags, "--archive"),
                Limit = limit,
                Execute = flags.Switch("--execute"),
                Again = flags.Switch("--again"),
                By = by,
                Api = OperatorApi.Base(api),
                OperatorTokenFile = operatorTokenFile ?? "",
            };
        }

        private static Guid? Id(NightlyArgs flags, string flag)
        {
            if (!flags.Has(flag)) return null;
            var text = flags.Value(flag);
            if (!Guid.TryParse(text, out var id) || id == Guid.Empty) throw new NightlyUsageException(flag + " takes a task or archive id (a GUID), not '" + text + "'");
            return id;
        }
    }

    /// <summary>The task-retention command.</summary>
    public static class TaskRetention
    {
        /// <summary>Each request's deadline: a restore runs in one transaction on the server.</summary>
        public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);

        /// <summary>Runs the verb; see the file header for the exit codes.</summary>
        public static int Run(TaskRetentionOptions options, NightlyHost host, IFileSystem files, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (http == null) throw new ArgumentNullException(nameof(http));
            var token = OperatorApi.ReadToken(files, options.OperatorTokenFile, out var refusal);
            if (token == null)
            {
                host.Error.WriteLine(refusal);
                return 1;
            }
            var headers = new Dictionary<string, string>(StringComparer.Ordinal) { [OperatorApi.OperatorTokenHeader] = token };
            string method = "POST", path;
            JsonObject body = null;
            switch (options.Verb)
            {
                case "list":
                    method = "GET";
                    path = "/api/operator/task-retention/archives?limit=" + options.Limit.ToString(CultureInfo.InvariantCulture)
                        + (options.Root is Guid root ? "&root=" + root.ToString("D") : "");
                    break;
                case "restore":
                    path = "/api/operator/task-retention/restore";
                    body = new JsonObject
                    {
                        ["rootTaskId"] = options.Root.Value.ToString("D"),
                        ["dryRun"] = !options.Execute,
                        ["again"] = options.Again,
                        ["restoredBy"] = options.By,
                    };
                    if (options.Archive is Guid archive) body["archiveId"] = archive.ToString("D");
                    break;
                case "prune-archives":
                    path = "/api/operator/task-retention/archives/prune";
                    body = new JsonObject { ["execute"] = options.Execute };
                    break;
                default:
                    throw new NightlyUsageException("unknown verb '" + options.Verb + "'");
            }

            NightlyReportHttpResponse answer;
            try
            {
                answer = http(method, options.Api + path, headers, body == null ? null : OperatorApi.Json(body));
            }
            catch (Exception e)
            {
                // A transport failure: no status. The exception text names the address, never a header.
                host.Error.WriteLine("task-retention " + options.Verb + " request failed: " + e.Message);
                return 1;
            }
            if (!OperatorApi.Succeeded(answer))
            {
                host.Error.WriteLine("task-retention " + options.Verb + " failed: " + OperatorApi.Failure(answer));
                return 1;
            }
            JsonNode parsed;
            try
            {
                parsed = JsonNode.Parse(answer.Body ?? "");
            }
            catch (JsonException)
            {
                host.Error.WriteLine("task-retention " + options.Verb + " answered with something that is not JSON.");
                return 1;
            }
            host.Out.WriteLine(OperatorApi.Pretty(parsed));
            if (options.Verb == "restore")
            {
                if (parsed?["adjustments"] is JsonArray adjustments && adjustments.Count > 0)
                    host.Out.WriteLine("Rows naming a row that is gone: " + adjustments.Count + " adjustment(s) listed above (cleared links, rows left out); the archive keeps them.");
                var status = parsed?["status"]?.GetValue<string>() ?? "";
                if (status == "WouldRestore")
                {
                    host.Out.WriteLine("Dry run: nothing was restored. Run again with --execute to put the tree back.");
                    return 0;
                }
                if (status != "Restored")
                {
                    host.Error.WriteLine("Restore refused (" + status + "): " + (parsed?["detail"]?.GetValue<string>() ?? "no detail"));
                    return 1;
                }
            }
            if (options.Verb == "prune-archives" && !options.Execute && parsed?["skipReason"] == null)
                host.Out.WriteLine("Dry run: no archive was deleted. Run again with --execute to delete the ones listed.");
            return 0;
        }
    }
}
