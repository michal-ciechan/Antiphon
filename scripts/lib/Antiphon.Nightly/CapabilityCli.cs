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
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
        private const string MissingCredential = "Operator credential file is missing or unreadable. Set ANTIPHON_OPERATOR_TOKEN_FILE to the owner-only file for this server.";
        private const string RefusedCredential = "Operator credential was refused. Verify ANTIPHON_API and refresh the operator credential file from the server.";
        private const string CheckGrant = "Check the grant with capability list before retrying.";
        private const string RecoverBearer = "Check the grant with capability list, then rotate or revoke it to recover.";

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
                string token;
                try
                {
                    token = OperatorApi.ReadToken(files, operatorTokenPath, out _);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                    or System.Security.SecurityException)
                {
                    return BoardCli.Refuse(host, MissingCredential);
                }

                if (token == null || token.Any(ch => ch < '!' || ch > '~'))
                    return BoardCli.Refuse(host, MissingCredential);
                headers[OperatorApi.OperatorTokenHeader] = token;
            }

            JsonNode answer;
            string failure;
            switch (options.Verb)
            {
                case "list":
                {
                    if (!Send(http, options.Api, "list", "GET", Collection, null, null, out answer, out failure)) return BoardCli.Refuse(host, failure);
                    var rows = BoardCli.Items(answer);
                    if (rows.Count == 0)
                    {
                        host.Out.WriteLine("No delegation capabilities.");
                        return 0;
                    }
                    foreach (var row in rows)
                    {
                        var state = BoardCli.Truthy(BoardCli.Get(row, "revokedAt")) ? "revoked" : BoardCli.Truthy(BoardCli.Get(row, "rotatedAt")) ? "rotated" : "active";
                        host.Out.WriteLine(BoardCli.Text(BoardCli.Get(row, "name")) + "  " + BoardCli.Text(BoardCli.Get(row, "id")) + "  " + state + "  roots: "
                            + BoardCli.Join(BoardCli.Get(row, "roots")));
                    }
                    return 0;
                }
                case "issue":
                {
                    var body = new JsonObject { ["name"] = options.Name, ["roots"] = new JsonArray(options.Roots.Select(root => (JsonNode)JsonValue.Create(root)).ToArray()) };
                    if (!string.IsNullOrWhiteSpace(options.BoardId)) body["boardId"] = options.BoardId;
                    if (!string.IsNullOrWhiteSpace(options.ProjectId)) body["projectId"] = options.ProjectId;
                    if (!Send(http, options.Api, options.Verb, "POST", Collection, headers, OperatorApi.Json(body), out answer, out failure)) return BoardCli.Refuse(host, failure);
                    var name = StringProperty(answer, "name");
                    var path = Store(host, files, options.Store, name, StringProperty(answer, "token"), protect);
                    if (path == null) return 1;
                    host.Out.WriteLine("Issued capability '" + name + "' stored at " + path);
                    host.Out.WriteLine("Roots: " + BoardCli.Join(BoardCli.Get(answer, "roots")));
                    return 0;
                }
                default:
                {
                    var id = ResolveId(options, host, http);
                    if (id == null) return 1;
                    var route = Collection + "/" + Uri.EscapeDataString(id) + "/" + options.Verb;
                    if (!Send(http, options.Api, options.Verb, "POST", route, headers, null, out answer, out failure)) return BoardCli.Refuse(host, failure);
                    var name = StringProperty(answer, "name");
                    if (options.Verb == "revoke")
                    {
                        if (string.IsNullOrWhiteSpace(name))
                            return BoardCli.Refuse(host, "Capability revoke returned invalid data. " + CheckGrant);
                        host.Out.WriteLine("Revoked capability '" + name + "'");
                        return 0;
                    }
                    var path = Store(host, files, options.Store, name, StringProperty(answer, "token"), protect);
                    if (path == null) return 1;
                    host.Out.WriteLine("Rotated capability '" + name + "' stored at " + path);
                    return 0;
                }
            }
        }

        private static bool Send(NightlyReportHttp http, string api, string action, string method, string route,
            IReadOnlyDictionary<string, string> headers, string body, out JsonNode answer, out string failure)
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
                    answer = string.IsNullOrWhiteSpace(response.Body) ? null : JsonNode.Parse(response.Body);
            }
            catch (JsonException)
            {
                if (success)
                {
                    failure = subject + " returned invalid data." + recovery;
                    return false;
                }
            }

            if (success)
                return true;

            failure = response.Status == 403 && StringProperty(answer, "code") == "operator_token_required"
                ? RefusedCredential
                : subject + " failed (HTTP " + response.Status + ")." + (response.Status >= 500 ? recovery : "");
            return false;
        }

        private static string StringProperty(JsonNode node, string name) =>
            BoardCli.Get(node, name) is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";

        // --id as given; else the one capability of that name (ignoring case, as -eq compared): the unrevoked one, or the only
        // one when every match is revoked. null after one stderr line when none or several match.
        private static string ResolveId(CapabilityCliOptions options, NightlyHost host, NightlyReportHttp http)
        {
            if (!string.IsNullOrWhiteSpace(options.Id)) return options.Id;
            if (!Send(http, options.Api, "lookup", "GET", Collection, null, null, out var answer, out var failure))
            {
                host.Error.WriteLine(failure);
                return null;
            }
            var named = BoardCli.Items(answer).Where(row => string.Equals(BoardCli.Text(BoardCli.Get(row, "name")), options.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            var hits = named.Where(row => !BoardCli.Truthy(BoardCli.Get(row, "revokedAt"))).ToList();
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
            var id = StringProperty(hits[0], "id");
            if (!string.IsNullOrWhiteSpace(id)) return id;
            host.Error.WriteLine("Capability lookup returned invalid data.");
            return null;
        }

        // Writes <store>\<name>.dpapi (the store created first) and answers its path; null after one stderr line when the answer
        // has no token or a name that is not a file name. The token is never printed.
        private static string Store(NightlyHost host, IFileSystem files, string store, string name, string token, Func<byte[], byte[]> protect)
        {
            if (string.IsNullOrWhiteSpace(token))
            {
                host.Error.WriteLine("Capability response did not include a bearer. " + RecoverBearer);
                return null;
            }
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == ".."
                || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(new[] { '/', '\\' }) >= 0)
            {
                host.Error.WriteLine("Capability response did not include a valid store name. " + RecoverBearer);
                return null;
            }
            try
            {
                files.Directory.CreateDirectory(store);
                var path = Path.Combine(store, name + ".dpapi");
                files.File.WriteAllBytes(path, protect(Encoding.UTF8.GetBytes(token)));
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
