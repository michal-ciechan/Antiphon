// CARD-2140 S4: the one place the desktop direct runner's workspace-slot settings come from. A host-local JSON file
// (default C:\Antiphon\direct-slots.json, written by `desktop-slot-provision --direct-runner` with enabled false):
//
//   { "enabled": true, "root": "C:\\Antiphon\\slots", "secretPath": "C:\\Users\\me\\AppData\\Local\\Antiphon\\workspace-slot-secret",
//     "operatorTokenPath": "C:\\Users\\me\\AppData\\Local\\Antiphon\\operator-token" }
//
// operatorTokenPath is optional (the runner then reads its default, the same file the server and the CLI default to).
// DaemonSupervisor resolves it before every launch of the session-runner service, so the logon autostart, the AppHost's
// run-daemon and every restart (soft or --hard) pass the same settings. Off by default: no file, enabled false or any
// wrong value gives DirectWorkspaceSlots__Enabled=false and one log line naming the reason, and the runner starts without
// slots. The file (64 KiB) and the store id (1 KiB) are size-capped before they are read, and a root or credential path must
// be on a fixed local drive before it is touched. Anything Resolve still throws is caught once, at the launch
// (DaemonSupervisor), and is off too: a runner restart never fails because of this feature. The secret and the token are never
// read or printed here (only their files' presence); the runner's own owner-private check still decides whether it
// advertises workspaceSlotV1. A phone-home runner (CARD-1744) never gets these variables. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>The verdict: on (with the runner's variables) or off with the reason; Environment always sets Enabled.</summary>
    public sealed record DirectSlotRunnerPlan(bool On, string Reason, string Root, IReadOnlyList<KeyValuePair<string, string>> Environment)
    {
        /// <summary>The log line (paths only, never a secret).</summary>
        public string Summary => On
            ? "Direct workspace slots on: root=" + Root + " " + string.Join(" ", Environment.Where(pair => pair.Key != "DirectWorkspaceSlots__Enabled"
                && pair.Key != "DirectWorkspaceSlots__Root").Select(pair => pair.Key + "=" + pair.Value))
            : "Direct workspace slots off: " + Reason;
    }

    /// <summary>The desktop direct runner's slot settings file (see the file comment).</summary>
    public static class DirectSlotRunnerSettings
    {
        /// <summary>The settings file the supervisor reads.</summary>
        public const string DefaultPath = @"C:\Antiphon\direct-slots.json";

        public const string EnabledKey = "DirectWorkspaceSlots__Enabled";
        public const string RootKey = "DirectWorkspaceSlots__Root";
        public const string SecretKey = "SessionRunner__WorkspaceSlotSecretPath";
        public const string OperatorKey = "Operator__TokenPath";

        private const long SettingsLimit = 64 * 1024;
        private const long StoreIdLimit = 1024;
        private static readonly string[] Keys = { "enabled", "root", "secretPath", "operatorTokenPath" };
        private static readonly Regex DriveRooted = new Regex(@"^[A-Za-z]:[\\/]", RegexOptions.CultureInvariant);
        private static readonly JsonDocumentOptions Reading = new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

        /// <summary>
        /// Reads and checks the settings once; a wrong value is off with its reason. An I/O failure throws: the launch's one
        /// guard turns it into Unreadable. fixedDrive is the A-1 seam (null: Windows asks the drive type, elsewhere any).
        /// </summary>
        public static DirectSlotRunnerPlan Resolve(IFileSystem files, string path, Func<string, bool> fixedDrive = null)
        {
            fixedDrive ??= FixedDrive;
            if (string.IsNullOrWhiteSpace(path) || !files.File.Exists(path)) return Off("not-configured (" + path + " absent)");
            if (files.FileInfo.New(path).Length > SettingsLimit) return Off("settings-too-large");
            JsonElement settings;
            try
            {
                using var document = JsonDocument.Parse(files.File.ReadAllText(path), Reading);
                settings = document.RootElement.Clone();
            }
            catch (JsonException) { return Off("settings-malformed"); }
            if (settings.ValueKind != JsonValueKind.Object) return Off("settings-malformed");
            foreach (var property in settings.EnumerateObject())
                if (!Keys.Contains(property.Name, StringComparer.Ordinal)) return Off("unknown-key:" + property.Name);
            if (!settings.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.True) return Off("disabled");

            var rootText = Text(settings, "root");
            if (rootText.Length == 0) return Off("root-missing");
            var refusal = DesktopSlotProvision.TextRefusal(rootText);
            if (refusal.Length > 0) return Off("root-refused:" + refusal);
            var root = DesktopSlotProvision.SlotPath(rootText);
            if (!fixedDrive(root)) return Off("root-not-fixed-drive");
            if (!files.Directory.Exists(root)) return Off("root-missing");
            // The dedicated clone must be its own repository (a linked worktree has .git\commondir): the runner checks it again.
            var git = files.Path.Combine(root, "repos", "antiphon", ".git");
            if (!files.File.Exists(files.Path.Combine(git, "HEAD")) || !files.Directory.Exists(files.Path.Combine(git, "objects"))
                || files.File.Exists(files.Path.Combine(git, "commondir")))
                return Off("clone-missing");
            var store = files.Path.Combine(root, "workspace-store-id");
            if (!files.File.Exists(store) || files.FileInfo.New(store).Length > StoreIdLimit
                || !Guid.TryParse(files.File.ReadAllText(store).Trim(), out var id) || id == Guid.Empty)
                return Off("store-id-missing");

            var secret = Text(settings, "secretPath");
            if (!Credential(files, secret, fixedDrive)) return Off("secret-missing");
            var environment = new List<KeyValuePair<string, string>>
            {
                new(EnabledKey, "true"), new(RootKey, root), new(SecretKey, secret),
            };
            if (settings.TryGetProperty("operatorTokenPath", out _))
            {
                var token = Text(settings, "operatorTokenPath");
                if (!Credential(files, token, fixedDrive)) return Off("operator-token-missing");
                if (string.Equals(token, secret, StringComparison.OrdinalIgnoreCase))
                    return Off("secret-is-operator-token");
                environment.Add(new(OperatorKey, token));
            }
            return new DirectSlotRunnerPlan(true, null, root, environment);
        }

        /// <summary>The launch guard's verdict for whatever Resolve threw (CARD-2140 S4 D-1).</summary>
        public static DirectSlotRunnerPlan Unreadable(Exception failure) => Off("settings-unreadable (" + failure.GetType().Name + ")");

        /// <summary>The settings text the provisioner writes: off, with the root and the secret file.</summary>
        public static string Template(string root, string secretPath) =>
            new JsonObject { ["enabled"] = false, ["root"] = root, ["secretPath"] = secretPath }
                .ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

        private static DirectSlotRunnerPlan Off(string reason) =>
            new DirectSlotRunnerPlan(false, reason, null, new[] { new KeyValuePair<string, string>(EnabledKey, "false") });

        private static string Text(JsonElement settings, string name) =>
            settings.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? (value.GetString() ?? "").Trim() : "";

        // A local absolute path on a fixed drive to a non-empty file. The value is never read here.
        private static bool Credential(IFileSystem files, string path, Func<string, bool> fixedDrive) =>
            path.Length > 0 && (DriveRooted.IsMatch(path) || System.IO.Path.IsPathFullyQualified(path)) && !path.StartsWith(@"\\", StringComparison.Ordinal)
            && fixedDrive(path) && files.File.Exists(path) && files.FileInfo.New(path).Length > 0;

        // A-1: on Windows only a drive-letter path on a fixed drive (as the runner checks), so an offline mapped drive never
        // stalls a launch; the drive type is read without touching the path.
        private static bool FixedDrive(string path) =>
            !OperatingSystem.IsWindows() || DriveRooted.IsMatch(path) && new DriveInfo(path.Substring(0, 2)).DriveType == DriveType.Fixed;
    }
}
