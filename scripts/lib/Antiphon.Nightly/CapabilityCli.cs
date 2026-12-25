// CARD-0398: operator issue, rotate, revoke and list for a named Delegation Capability. It replaced scripts/capability.ps1
// (deleted 2026-11-23, unit 24 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md); the CLI runs it as
// `antiphon-scripts capability <verb> [...]` (scripts\antiphon.cmd capability on Windows, scripts/antiphon capability on sh).
//
//   capability issue  --name <n> --roots <dir>[,dir...] [--board-id <guid>] [--project-id <guid>]
//   capability rotate --name <n> | --id <guid>
//   capability revoke --name <n> | --id <guid>
//   capability list
//
// The CLI is the only writer of the capability store: the server answers the raw token once on issue and rotate, and this
// command writes it, DPAPI-protected for the current Windows user, to <store>\<name>.dpapi and prints the name, the path and
// the roots, never the token. The delegate command (--capability <name>) reads it back (UnprotectCurrentUser, what ProtectedData CurrentUser reads). The store is
// ANTIPHON_CAPABILITY_STORE, else %LOCALAPPDATA%\Antiphon\capabilities (the CLI passes it in). DPAPI is Windows only: off
// Windows the CLI passes no protector and issue and rotate refuse before any request, so no token is issued that cannot be
// stored. Mutations authenticate with the operator file. Metadata requests carry no credentials. Exit 0 means success.
// Exit 1 reports a refusal on stderr. Usage errors are NightlyUsageException (the CLI's exit 2). ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace Antiphon.Nightly
{
    /// <summary>The capability command's options (capability.ps1 &lt;verb&gt; -Name -Roots -BoardId -ProjectId -Id).</summary>
    public sealed class CapabilityCliOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "capability <issue --name <n> --roots <dir>[,dir...] [--board-id <guid>] [--project-id <guid>] | rotate (--name <n> | --id <guid>)"
            + " | revoke (--name <n> | --id <guid>) | list>";

        private static readonly string[] Verbs = { "issue", "rotate", "revoke", "list" };
        private static readonly string[] Valued = { "--name", "--roots", "--board-id", "--project-id", "--id" };

        /// <summary>issue, rotate, revoke or list.</summary>
        public string Verb { get; init; } = "list";

        /// <summary>The capability's name (issue; rotate and revoke without --id).</summary>
        public string Name { get; init; } = "";

        /// <summary>issue: the roots the capability may delegate under.</summary>
        public IReadOnlyList<string> Roots { get; init; } = Array.Empty<string>();

        /// <summary>issue: the board it is scoped to; empty: none.</summary>
        public string BoardId { get; init; } = "";

        /// <summary>issue: the project it is scoped to; empty: none.</summary>
        public string ProjectId { get; init; } = "";

        /// <summary>rotate and revoke: the capability's id; empty: looked up by name.</summary>
        public string Id { get; init; } = "";

        /// <summary>The API base (ANTIPHON_API), without a trailing slash.</summary>
        public string Api { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The capability store directory.</summary>
        public string Store { get; init; } = "";

        /// <summary>
        /// The verb and the flags after the command name; the API and the store come from the CLI. A missing verb, issue
        /// without --name or --roots, rotate or revoke without --name or --id, or a flag the verb does not take is a
        /// NightlyUsageException.
        /// </summary>
        public static CapabilityCliOptions Parse(IReadOnlyList<string> arguments, string api, string store)
        {
            var verb = BoardCli.Verb(arguments, Verbs, null, out var rest);
            var flags = NightlyArgs.Parse(rest, Valued, Array.Empty<string>());
            switch (verb)
            {
                case "issue":
                    BoardCli.Only(flags, verb, Valued, new[] { "--name", "--roots", "--board-id", "--project-id" });
                    if (string.IsNullOrWhiteSpace(flags.Value("--name"))) throw new NightlyUsageException("issue requires --name");
                    if (flags.List("--roots").Count == 0) throw new NightlyUsageException("issue requires --roots");
                    break;
                case "list":
                    BoardCli.Only(flags, verb, Valued, Array.Empty<string>());
                    break;
                default:
                    BoardCli.Only(flags, verb, Valued, new[] { "--name", "--id" });
                    if (string.IsNullOrWhiteSpace(flags.Value("--name")) && string.IsNullOrWhiteSpace(flags.Value("--id")))
                        throw new NightlyUsageException(verb + " requires --name or --id");
                    break;
            }
            return new CapabilityCliOptions
            {
                Verb = verb,
                Name = flags.Value("--name", ""),
                Roots = flags.List("--roots"),
                BoardId = flags.Value("--board-id", ""),
                ProjectId = flags.Value("--project-id", ""),
                Id = flags.Value("--id", ""),
                Api = OperatorApi.Base(api),
                Store = store ?? "",
            };
        }
    }

    /// <summary>The Delegation Capability issue, rotate, revoke and list (capability.ps1).</summary>
    public static class CapabilityCli
    {
        private const string Collection = "/api/delegation-capabilities";
        private const string MissingCredential = "Operator credential file is unavailable or unsafe. Set ANTIPHON_OPERATOR_TOKEN_FILE to the absolute local path of the owner-private file for this server (4 KiB maximum).";
        private const string RefusedCredential = "Operator credential was refused. Verify ANTIPHON_API and refresh the operator credential file from the server.";
        private const string CheckGrant = "Check the grant with capability list before retrying.";
        private const string RevokeUnconfirmed = "Could not confirm the revoke. The grant may be active or revoked. " + CheckGrant;
        private const string RecoverBearer = "Check the grant with capability list, then rotate or revoke it to recover.";
        private const string InvalidStoreName = "Capability name is invalid for the DPAPI store.";
        private const string StoreCollision = "Capability name collides with an installed DPAPI filename.";

        private static readonly DateTimeOffset EarliestRevocation = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset RevocationCutoffWithoutDate = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private static readonly TimeSpan RevocationDateTolerance = TimeSpan.FromMinutes(5);

        private sealed record Grant(string Id, string Name, string[] Roots, DateTimeOffset? CreatedAt, DateTimeOffset? RevokedAt, bool Rotated)
        {
            public bool Revoked => RevokedAt.HasValue;
        }
        private sealed record Reply(JsonElement Payload, string Location, DateTimeOffset? Date);

        /// <summary>
        /// Runs the verb: the lines on host.Out; exit 0, or 1 after one line on host.Error. protect seals a token for the store
        /// (ProtectCurrentUser in production; null off Windows, where issue and rotate refuse before any request).
        /// </summary>
        public static int Run(CapabilityCliOptions options, NightlyHost host, IFileSystem files, NightlyReportHttp http,
            string operatorTokenPath, Func<byte[], byte[]> protect)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (http == null) throw new ArgumentNullException(nameof(http));
            if ((options.Verb == "issue" || options.Verb == "rotate") && protect == null)
                return BoardCli.Refuse(host, "capability " + options.Verb + " writes a DPAPI-protected token and runs on Windows only.");

            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (options.Verb != "list")
            {
                var token = OperatorApi.ReadPrivateToken(operatorTokenPath);
                if (token == null)
                    return BoardCli.Refuse(host, MissingCredential);
                headers[OperatorApi.OperatorTokenHeader] = token;
            }

            Reply answer;
            string failure;
            switch (options.Verb)
            {
                case "list":
                {
                    if (!Send(http, options.Api, "list", "GET", Collection, null, null, out answer, out failure)) return BoardCli.Refuse(host, failure);
                    var rows = ReadList(answer.Payload);
                    if (rows == null)
                        return BoardCli.Refuse(host, "Capability list returned invalid data.");
                    if (rows.Length == 0)
                    {
                        host.Out.WriteLine("No delegation capabilities.");
                        return 0;
                    }
                    foreach (var row in rows)
                    {
                        var state = row.Revoked ? "revoked" : row.Rotated ? "rotated" : "active";
                        host.Out.WriteLine(row.Name + "  " + row.Id + "  " + state + "  roots: " + string.Join(", ", row.Roots));
                    }
                    return 0;
                }
                case "issue":
                {
                    var name = options.Name.Trim();
                    if (!IsStoreName(name)) return BoardCli.Refuse(host, InvalidStoreName);
                    var posixRoots = NormalizeSubmittedRoots(options.Roots, posix: true);
                    var windowsRoots = NormalizeSubmittedRoots(options.Roots, posix: false);
                    if (posixRoots == null && windowsRoots == null)
                        return BoardCli.Refuse(host, "Capability issue requires absolute server directory paths.");
                    var body = new JsonObject { ["name"] = name, ["roots"] = new JsonArray(options.Roots.Select(root => (JsonNode)JsonValue.Create(root)).ToArray()) };
                    if (!string.IsNullOrWhiteSpace(options.BoardId)) body["boardId"] = options.BoardId;
                    if (!string.IsNullOrWhiteSpace(options.ProjectId)) body["projectId"] = options.ProjectId;
                    using var publication = AcquireDestinationLock(host, files, options.Store, name);
                    if (publication == null || !CheckDestination(host, files, options.Store, name)) return 1;
                    if (!Send(http, options.Api, options.Verb, "POST", Collection, headers, OperatorApi.Json(body), out answer, out failure)) return BoardCli.Refuse(host, failure);
                    var issued = ReadGrant(answer.Payload);
                    if (issued == null || !string.Equals(issued.Name, name, StringComparison.Ordinal)
                        || !RootsMatch(issued.Roots, posixRoots) && !RootsMatch(issued.Roots, windowsRoots)
                        || !string.Equals(answer.Location, Collection + "/" + issued.Id, StringComparison.Ordinal))
                        return BoardCli.Refuse(host, "Capability issue returned invalid data. " + RecoverBearer);
                    var path = Store(host, files, options.Store, name, StringProperty(answer.Payload, "token"), protect);
                    if (path == null) return 1;
                    host.Out.WriteLine("Issued capability '" + name + "' stored at " + path);
                    host.Out.WriteLine("Roots: " + string.Join(", ", options.Roots));
                    return 0;
                }
                case "rotate":
                {
                    var byId = !string.IsNullOrWhiteSpace(options.Id);
                    var target = byId ? ResolveTarget(options, host, http) : null;
                    if (byId && target == null) return 1;
                    var name = byId ? target.Name : options.Name;
                    if (!IsStoreName(name)) return BoardCli.Refuse(host, InvalidStoreName);
                    using var publication = AcquireDestinationLock(host, files, options.Store, name);
                    if (publication == null) return 1;
                    target ??= ResolveTarget(options, host, http);
                    if (target == null || !CheckDestination(host, files, options.Store, target.Name)) return 1;
                    var route = Collection + "/" + target.Id + "/rotate";
                    if (!Send(http, options.Api, "rotate", "POST", route, headers, null, out answer, out failure)) return BoardCli.Refuse(host, failure);
                    if (!MatchesTarget(ReadGrant(answer.Payload), target))
                        return BoardCli.Refuse(host, "Capability rotate returned invalid data. " + RecoverBearer);
                    var path = Store(host, files, options.Store, target.Name, StringProperty(answer.Payload, "token"), protect);
                    if (path == null) return 1;
                    host.Out.WriteLine("Rotated capability '" + target.Name + "' stored at " + path);
                    return 0;
                }
                case "revoke":
                {
                    var target = ResolveTarget(options, host, http);
                    if (target == null) return 1;
                    var route = Collection + "/" + target.Id;
                    if (!Send(http, options.Api, "revoke", "POST", route + "/revoke", headers, null, out var post, out failure))
                        return BoardCli.Refuse(host, failure);
                    if (!Send(http, options.Api, "revoke confirmation", "GET", route, null, null, out var detail, out _))
                        return BoardCli.Refuse(host, RevokeUnconfirmed);

                    var receipt = ReadGrant(post.Payload);
                    var persisted = ReadGrant(detail.Payload);
                    if (!ConfirmsRevocation(receipt, target, persisted?.CreatedAt, post.Date ?? detail.Date)
                        || !ConfirmsRevocation(persisted, target, receipt?.CreatedAt, detail.Date ?? post.Date))
                        return BoardCli.Refuse(host, RevokeUnconfirmed);
                    host.Out.WriteLine("Revoked capability '" + target.Name + "'");
                    return 0;
                }
                default:
                    throw new NightlyUsageException(CapabilityCliOptions.Usage);
            }
        }

        private static bool MatchesTarget(Grant actual, Grant target) => actual != null
            && string.Equals(actual.Id, target.Id, StringComparison.Ordinal)
            && string.Equals(actual.Name, target.Name, StringComparison.Ordinal);

        /// <summary>
        /// Each response must identify the grant and show a revocation at or after 2020-01-01 UTC and
        /// every known creation time. Use its HTTP Date, falling back to the other response's Date,
        /// and allow five minutes beyond that server time. With neither Date, require a timestamp
        /// before 2100-01-01 UTC as a coarse sanity limit independent of the client clock.
        /// </summary>
        private static bool ConfirmsRevocation(Grant actual, Grant target, DateTimeOffset? otherCreatedAt,
            DateTimeOffset? serverDate)
        {
            if (!MatchesTarget(actual, target) || actual.RevokedAt is not { } revokedAt
                || revokedAt < EarliestRevocation || revokedAt < target.CreatedAt
                || revokedAt < actual.CreatedAt || revokedAt < otherCreatedAt)
                return false;

            return serverDate is { } date
                ? revokedAt - date <= RevocationDateTolerance
                : revokedAt < RevocationCutoffWithoutDate;
        }

        private static bool Send(NightlyReportHttp http, string api, string action, string method, string route,
            IReadOnlyDictionary<string, string> headers, string body, out Reply answer, out string failure)
        {
            answer = null;
            failure = null;
            var subject = "Capability " + action;
            var recovery = method == "POST" ? " " + CheckGrant : "";
            NightlyReportHttpResponse response;
            try
            {
                response = http(method, api + route, headers, body);
            }
            catch (Exception)
            {
                failure = subject + " request failed." + recovery;
                return false;
            }

            if (response == null)
            {
                failure = subject + " request failed." + recovery;
                return false;
            }

            var success = OperatorApi.Succeeded(response);
            try
            {
                if (success || response.Status == 403)
                    answer = new Reply(string.IsNullOrWhiteSpace(response.Body) ? default : JsonSerializer.Deserialize<JsonElement>(response.Body),
                        response.Location, response.Date);
            }
            catch (JsonException)
            {
                if (success)
                {
                    failure = action == "revoke" ? RevokeUnconfirmed : subject + " returned invalid data." + recovery;
                    return false;
                }
            }

            if (success)
                return true;

            failure = response.Status == 403 && answer != null && StringProperty(answer.Payload, "code") == "operator_token_required"
                ? RefusedCredential
                : subject + " failed (HTTP " + response.Status + ")." + (response.Status >= 500 ? recovery : "");
            return false;
        }

        private static string StringProperty(JsonElement row, string name)
        {
            try
            {
                return row.ValueKind == JsonValueKind.Object && row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() : "";
            }
            catch (InvalidOperationException)
            {
                // JsonElement decodes escaped characters lazily, including in property names.
                return "";
            }
        }

        private static Grant ReadGrant(JsonElement row)
        {
            try
            {
                var id = StringProperty(row, "id");
                var name = StringProperty(row, "name");
                if (!Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty || !IsGrantName(name)
                    || !row.TryGetProperty("roots", out var roots) || roots.ValueKind != JsonValueKind.Array || roots.GetArrayLength() is < 1 or > 8
                    || !ReadOptionalId(row, "boardId") || !ReadOptionalId(row, "projectId")
                    || !ReadTimestamp(row, "createdAt", out var created) || !ReadTimestamp(row, "lastUsedAt", out _)
                    || !ReadTimestamp(row, "revokedAt", out var revoked, requireOffset: true)
                    || !ReadTimestamp(row, "rotatedAt", out var rotated))
                    return null;
                var paths = new List<string>(roots.GetArrayLength());
                foreach (var value in roots.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.String) return null;
                    var path = value.GetString();
                    if (!IsRootPath(path)) return null;
                    paths.Add(path);
                }
                return new Grant(id, name, paths.ToArray(), created, revoked, rotated.HasValue);
            }
            catch (InvalidOperationException)
            {
                return null;
            }
        }

        private static bool ReadTimestamp(JsonElement row, string name, out DateTimeOffset? timestamp, bool requireOffset = false)
        {
            timestamp = null;
            if (!row.TryGetProperty(name, out var date) || date.ValueKind == JsonValueKind.Null)
                return true;
            if (date.ValueKind != JsonValueKind.String || !date.TryGetDateTimeOffset(out var parsed))
                return false;
            if (requireOffset)
            {
                var text = date.GetString();
                if (!text.Contains('T') || !text.EndsWith('Z') && (text.Length < 6 || text[^6] is not ('+' or '-')))
                    return false;
            }
            timestamp = parsed;
            return true;
        }

        private static bool ReadOptionalId(JsonElement row, string name) => !row.TryGetProperty(name, out var id)
            || id.ValueKind == JsonValueKind.Null || (id.ValueKind == JsonValueKind.String && id.TryGetGuid(out _));

        private static bool IsRootPath(string value) => value.Length > 1 && !value.Any(char.IsControl)
            && (value[0] == '/' || value.StartsWith(@"\\", StringComparison.Ordinal)
                || (value.Length > 3 && char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] is '/' or '\\'));

        private static bool RootsMatch(string[] actual, List<string> expected) =>
            expected != null && actual.SequenceEqual(expected, StringComparer.Ordinal);

        private static List<string> NormalizeSubmittedRoots(IReadOnlyList<string> roots, bool posix)
        {
            var normalized = new List<string>(roots.Count);
            foreach (var root in roots)
            {
                var trimmed = root.Trim();
                if (!IsRootPath(trimmed)) return null;
                // The paths belong to the server. A leading // can be Unix or Windows UNC.
                if (posix ? trimmed[0] != '/' : trimmed[0] == '/' && !trimmed.StartsWith("//", StringComparison.Ordinal))
                    return null;
                string full;
                try
                {
                    full = posix ? NormalizePosixRoot(trimmed) : Path.GetFullPath(trimmed);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return null;
                }
                var comparison = posix ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
                if (!normalized.Contains(full, comparison))
                    normalized.Add(full);
            }
            return normalized;
        }

        private static string NormalizePosixRoot(string root)
        {
            var parts = new List<string>();
            foreach (var part in root.Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == "..")
                {
                    if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                }
                else if (part != ".")
                {
                    parts.Add(part);
                }
            }
            return "/" + string.Join("/", parts) + (parts.Count > 0 && root.EndsWith('/') ? "/" : "");
        }

        private static bool IsGrantName(string name) => name.Length is > 0 and <= 64
            && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');

        private static Grant[] ReadList(JsonElement payload)
        {
            if (payload.ValueKind != JsonValueKind.Array) return null;
            var grants = payload.EnumerateArray().Select(ReadGrant).ToArray();
            return grants.Any(grant => grant == null) ? null : grants;
        }

        private static Grant ResolveTarget(CapabilityCliOptions options, NightlyHost host, NightlyReportHttp http)
        {
            if (!string.IsNullOrWhiteSpace(options.Id))
            {
                if (!Guid.TryParse(options.Id, out var guid) || guid == Guid.Empty)
                {
                    host.Error.WriteLine("Capability id must be a non-empty GUID.");
                    return null;
                }
                var id = guid.ToString("D");
                if (!Send(http, options.Api, "lookup", "GET", Collection + "/" + id, null, null, out var detail, out var problem))
                {
                    host.Error.WriteLine(problem);
                    return null;
                }
                var target = ReadGrant(detail.Payload);
                if (target != null && string.Equals(target.Id, id, StringComparison.Ordinal)) return target;
                host.Error.WriteLine("Capability lookup returned invalid data.");
                return null;
            }
            if (!Send(http, options.Api, "lookup", "GET", Collection, null, null, out var answer, out var failure))
            {
                host.Error.WriteLine(failure);
                return null;
            }
            var rows = ReadList(answer.Payload);
            if (rows == null)
            {
                host.Error.WriteLine("Capability lookup returned invalid data.");
                return null;
            }
            var named = rows.Where(row => string.Equals(row.Name, options.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var exact = named.Where(row => string.Equals(row.Name, options.Name, StringComparison.Ordinal)).ToList();
            if (exact.Count != 0) named = exact;
            var hits = named.Where(row => !row.Revoked).ToList();
            if (hits.Count == 0) hits = named;
            if (hits.Count == 0)
            {
                host.Error.WriteLine("No capability named '" + options.Name + "'.");
                return null;
            }
            if (hits.Count > 1)
            {
                host.Error.WriteLine("Capability name '" + options.Name + "' is ambiguous; pass --id.");
                return null;
            }
            return hits[0];
        }

        private static bool IsStoreName(string name)
        {
            if (!IsGrantName(name) || name is "." or "..") return false;
            var device = name.Split('.')[0].ToUpperInvariant();
            return device is not ("CON" or "PRN" or "AUX" or "NUL")
                && !(device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal) || device.StartsWith("LPT", StringComparison.Ordinal))
                    && char.IsAsciiDigit(device[3]));
        }

        internal static string InstalledPath(IFileSystem files, string store, string name)
        {
            if (!IsStoreName(name) || !files.Directory.Exists(store)) return null;
            var filename = name + ".dpapi";
            return files.Directory.EnumerateFiles(store, filename)
                .FirstOrDefault(path => string.Equals(Path.GetFileName(path), filename, StringComparison.Ordinal));
        }

        private static bool CheckDestination(NightlyHost host, IFileSystem files, string store, string name)
        {
            try
            {
                if (!HasCaseCollision(files, store, name + ".dpapi")) return true;
                BoardCli.Refuse(host, StoreCollision);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                BoardCli.Refuse(host, "Could not inspect the DPAPI store.");
            }
            return false;
        }

        private static bool HasCaseCollision(IFileSystem files, string store, string filename) => files.Directory.EnumerateFiles(store)
            .Select(Path.GetFileName).Any(existing => string.Equals(existing, filename, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(existing, filename, StringComparison.Ordinal));

        /// <summary>
        /// Lock the full store path and case-folded blob name. Issue and rotation by name can both derive this
        /// key before HTTP because the blob is named after the grant, and name lookup ignores case.
        /// Keep the empty lock file after close so each contender opens the same file.
        /// </summary>
        private static Stream AcquireDestinationLock(NightlyHost host, IFileSystem files, string store, string name)
        {
            try
            {
                files.Directory.CreateDirectory(store);
                var path = Path.GetFullPath(Path.Combine(store, ".capability-" + name.ToLowerInvariant() + ".dpapi.lock"));
                var elapsed = Stopwatch.StartNew();
                while (true)
                {
                    try
                    {
                        return files.File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (IOException)
                    {
                        if (elapsed.Elapsed >= TimeSpan.FromSeconds(5))
                        {
                            host.Error.WriteLine("Could not acquire the capability destination lock within 5 seconds.");
                            return null;
                        }
                        Thread.Sleep(50);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                host.Error.WriteLine("Could not open the capability destination lock.");
            }
            return null;
        }

        // Publish sealed bytes only after validation and a fresh filename check. A new destination
        // uses a no-overwrite move, including when a different spelling races on Windows.
        private static string Store(NightlyHost host, IFileSystem files, string store, string name, string token, Func<byte[], byte[]> protect)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                host.Error.WriteLine("Capability response did not include a bearer. " + RecoverBearer);
                return null;
            }
            if (token.Length != 64 || !token.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            {
                host.Error.WriteLine("Capability response included an invalid bearer. " + RecoverBearer);
                return null;
            }
            try
            {
                files.Directory.CreateDirectory(store);
                var filename = name + ".dpapi";
                var path = Path.Combine(store, filename);
                var replace = InstalledPath(files, store, name) != null;
                if (HasCaseCollision(files, store, filename))
                {
                    host.Error.WriteLine(StoreCollision + " " + RecoverBearer);
                    return null;
                }
                var sealedBytes = protect(Encoding.UTF8.GetBytes(token));
                var temp = Path.Combine(store, ".capability-" + Guid.NewGuid().ToString("N") + ".tmp");
                var file = files.File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                try
                {
                    using (file) file.Write(sealedBytes);
                    files.File.Move(temp, path, overwrite: replace);
                }
                finally
                {
                    files.File.Delete(temp);
                }
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or NotSupportedException or Win32Exception or CryptographicException)
            {
                host.Error.WriteLine("Could not store the DPAPI-protected bearer. " + RecoverBearer);
                return null;
            }
        }

        /// <summary>
        /// DPAPI for the current user (CryptProtectData, no entropy, no UI): what ProtectedData.Protect(data, null,
        /// DataProtectionScope.CurrentUser) writes, so ProtectedData.Unprotect reads it back. Windows only.
        /// </summary>
        public static byte[] ProtectCurrentUser(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI is Windows only.");
            var input = new DataBlob { Size = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
            try
            {
                Marshal.Copy(data, 0, input.Data, data.Length);
                var output = new DataBlob();
                if (!CryptProtectData(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var sealedBytes = new byte[output.Size];
                    Marshal.Copy(output.Data, sealedBytes, 0, output.Size);
                    return sealedBytes;
                }
                finally
                {
                    LocalFree(output.Data);
                }
            }
            finally
            {
                // The plain token does not outlive the call in unmanaged memory.
                Marshal.Copy(new byte[data.Length], 0, input.Data, data.Length);
                Marshal.FreeHGlobal(input.Data);
            }
        }

        /// <summary>
        /// Opens what ProtectCurrentUser sealed (CryptUnprotectData, no entropy, no UI): what ProtectedData.Unprotect(data, null,
        /// DataProtectionScope.CurrentUser) answers. The delegate command reads a capability's token with it. Windows only;
        /// a blob another user sealed, or one that is not DPAPI, throws.
        /// </summary>
        public static byte[] UnprotectCurrentUser(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("DPAPI is Windows only.");
            var input = new DataBlob { Size = data.Length, Data = Marshal.AllocHGlobal(Math.Max(1, data.Length)) };
            try
            {
                Marshal.Copy(data, 0, input.Data, data.Length);
                var output = new DataBlob();
                if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, ref output))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    var plain = new byte[output.Size];
                    Marshal.Copy(output.Data, plain, 0, output.Size);
                    return plain;
                }
                finally
                {
                    // The plain token does not outlive the call in unmanaged memory.
                    Marshal.Copy(new byte[output.Size], 0, output.Data, output.Size);
                    LocalFree(output.Data);
                }
            }
            finally
            {
                Marshal.FreeHGlobal(input.Data);
            }
        }

        private const int UiForbidden = 0x1;

        [StructLayout(LayoutKind.Sequential)]
        private struct DataBlob
        {
            public int Size;
            public IntPtr Data;
        }

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptProtectData(ref DataBlob dataIn, string description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);
    }
}
