using System.Text.Json.Nodes;
using Antiphon.TestSupport;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// Each case owns its paths, locks, child environment and file-backed Docker
// state. No ports, live containers, PTYs or checkout writes. Keep a separate
// TUnit limiter for this class, within the Linux build slot's CPU allowance.
public sealed class VolumeRetirementReceiptLimit : TUnit.Core.Interfaces.IParallelLimit
{
    public int Limit { get; } = OperatingSystem.IsLinux()
        ? Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("ANTIPHON_BUILD_SLOT_MAXCPUCOUNT"), out var cpus)
            ? cpus : Environment.ProcessorCount / 4, 1, 6)
        : 1;
}

[NativeLinuxOnly(NativeLinuxReason)]
[Timeout(600_000)]
[Category("Unit")]
[ParallelLimiter<VolumeRetirementReceiptLimit>]
public sealed class VolumeRetirementReceiptTests
{
    internal const string NativeLinuxReason = "CARD-1609: content retirement proofs require native Linux (bash, flock, real Git and POSIX mounts); Windows skips explicitly.";

    [Test]
    public async Task Preview_receipt_is_required_and_consumed()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var run = await fixture.Run("retire-temp-runner");
        var deleted = fixture.Removed.Any(name => name.StartsWith("antiphon-runner-temp_", StringComparison.Ordinal));
        var refused = run.Exit != 0 && !deleted &&
            run.Output.Contains("reason=preview-required", StringComparison.Ordinal);
        refused.ShouldBeTrue(
            "low-level apply without a Ready preview must not delete; base deleted the volumes. " +
            "exit=" + run.Exit + " removed=[" + string.Join(",", fixture.Removed) + "] out=" +
            VolumeRetirementFixture.Truncate(run.Output));
    }
    [Test]
    public async Task Receipt_shape_custody_and_digest_are_strict()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        var receipt = ReceiptPath(fixture);
        var original = await File.ReadAllTextAsync(receipt);
        foreach (var vector in new[] { "duplicate", "unknown", "truncated", "hardlink", "symlink", "writable", "digest", "flush", "flush-directory" })
        {
            await File.WriteAllTextAsync(receipt, original);
            var mutation = vector switch
            {
                "duplicate" => "sed -i 's/\"schema\":2/\"schema\":1,\"schema\":2/' \"$file\"",
                "unknown" => "jq -cS '.allowDelete=true' \"$file\" > \"$root/mutated\"; mv \"$root/mutated\" \"$file\"",
                "truncated" => "printf '{' > \"$file\"",
                "hardlink" => "ln \"$file\" \"$root/alias\"",
                "symlink" => "mv \"$file\" \"$root/real\"; ln -s \"$root/real\" \"$file\"",
                "writable" => "chmod 0777 \"$root\"",
                "digest" => "C1008_EXPECTED_PROOF_DIGEST=" + new string('0', 64),
                "flush" => "sync() { return 1; }",
                "flush-directory" => "sync() { [ ! -d \"${@: -1}\" ] || return 1; command sync \"$@\"; }",
                _ => throw new InvalidOperationException(vector)
            };
            var check = await CheckPreview(fixture, mutation);
            check.Exit.ShouldNotBe(0, "J2 must refuse " + vector + "; " + check.Output);
            fixture.Removed.ShouldBeEmpty();
            var restored = await VolumeRetirementFixture.Bash("rm -f -- " + VolumeRetirementFixture.Quote(receipt) + " " +
                VolumeRetirementFixture.Quote(Path.Combine(Path.GetDirectoryName(receipt)!, "alias")) + "; chmod 0700 " +
                VolumeRetirementFixture.Quote(Path.GetDirectoryName(receipt)!));
            restored.Exit.ShouldBe(0, restored.Output);
        }
        await File.WriteAllTextAsync(receipt, original);
        var valid = await CheckPreview(fixture);
        valid.Exit.ShouldBe(0, "J2 valid host receipt; " + valid.Output);
        JsonNode.Parse(await File.ReadAllTextAsync(receipt))!["consumed"]!.GetValue<bool>().ShouldBeTrue();
        (await CheckPreview(fixture)).Exit.ShouldNotBe(0, "J2 consumed receipt cannot authorize twice");
    }

    [Test]
    public async Task Proof_directory_custody_matches_the_applying_account()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = "/tmp/c1609-custody-" + Guid.NewGuid().ToString("N");
        try
        {
            var run = await VolumeRetirementFixture.Bash(CustodyScript(root));
            run.Exit.ShouldBe(0, "proof custody; " + run.Output);
            run.Output.ShouldContain("C1609_CUSTODY passed", Case.Sensitive);
        }
        finally
        {
            DeleteCustodyTree(root);
        }
    }

    private static string CustodyScript(string root)
    {
        var retirement = Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh");
        return """
            set -euo pipefail
            root='__ROOT__'
            retirement='__RETIREMENT__'
            mkdir -p "$root"
            server="$root/server"
            proof="$server/retirement/op"
            mkdir -p "$proof"
            chmod 0700 "$root" "$server" "$server/retirement" "$proof"
            printf 'owned\n' > "$proof/note"
            chmod 0600 "$proof/note"
            ln -s "$proof" "$root/proof-link"
            ln -s "$proof/note" "$proof/note-link"
            export SERVER2_ROOT="$server"
            run_case() {
              local name="$1" want="$2" target="$3" kind="$4" mock="${5:-}"
              set +e
              C1609_TARGET="$target" C1609_KIND="$kind" C1609_MOCK="$mock" bash -c '
                set -euo pipefail
                source "$1"
                if [ -n "${C1609_MOCK:-}" ]; then
                  stat() {
                    if [ "$1" = -c ] && [ "$3" = -- ] && [ "$4" = "$C1609_TARGET" ]; then
                      uid="${C1609_MOCK%%:*}"
                      mode="${C1609_MOCK#*:}"
                      case "$2" in
                        "%u %a %h") printf "%s %s 1\n" "$uid" "$mode"; return 0 ;;
                        "%u %a") printf "%s %s\n" "$uid" "$mode"; shift 4
                          if (( $# )); then command stat -c "%u %a" -- "$@"; fi; return ;;
                      esac
                    fi
                    command stat "$@"
                  }
                fi
                c1609_custody "$C1609_TARGET" "$C1609_KIND"
              ' bash "$retirement"
              local code=$?
              set -e
              if [ "$want" = pass ] && [ "$code" != 0 ]; then printf 'FAIL %s exit=%s\n' "$name" "$code"; exit 1; fi
              if [ "$want" = fail ] && [ "$code" = 0 ]; then printf 'FAIL %s accepted\n' "$name"; exit 1; fi
              printf 'PASS %s\n' "$name"
            }
            euid="$(id -u)"
            run_case app-dir pass "$proof" dir
            run_case app-file pass "$proof/note" file
            run_case root-dir pass "$proof" dir '0:700'
            run_case stranger-dir fail "$proof" dir '99999:700'
            run_case root-file fail "$proof/note" file '0:600'
            chmod 0777 "$proof"; run_case world-dir fail "$proof" dir
            chmod 0770 "$proof"; run_case group-dir fail "$proof" dir
            chmod 0702 "$proof"; run_case other-write-dir fail "$proof" dir
            chmod 0700 "$proof"
            chmod 0666 "$proof/note"; run_case world-file fail "$proof/note" file
            chmod 0600 "$proof/note"
            run_case symlink-dir fail "$root/proof-link" dir
            run_case symlink-file fail "$proof/note-link" file
            run_case symlink-dir-safe-stat fail "$root/proof-link" dir "${euid}:700"
            printf 'C1609_CUSTODY passed\n'
            """.Replace("__ROOT__", root, StringComparison.Ordinal)
            .Replace("__RETIREMENT__", retirement, StringComparison.Ordinal);
    }

    private static void DeleteCustodyTree(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var link in new[]
        {
            Path.Combine(root, "proof-link"),
            Path.Combine(root, "server", "retirement", "op", "note-link")
        })
        {
            try { File.Delete(link); }
            catch (DirectoryNotFoundException) { }
            catch (IOException) { }
        }
        Directory.Delete(root, true);
    }

    [Test]
    public async Task Volume_incarnation_and_operation_are_bound()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        var file = ReceiptPath(fixture);
        var original = await File.ReadAllTextAsync(file);
        foreach (var field in new[] { "Name", "CreatedAt", "Mountpoint", "Labels", "role", "operationId", "phaseNonce", "daemon", "inode" })
        {
            await File.WriteAllTextAsync(file, original);
            var mutation = field switch
            {
                "operationId" => "C1008_OPERATION=c100800000000000000000000000000000002",
                "phaseNonce" => "jq -cS '.phaseNonce=\"foreign\"' \"$file\" > \"$root/mutated\"; mv \"$root/mutated\" \"$file\"",
                "daemon" => "docker() { if [ \"$1\" = info ]; then printf 'other-daemon\\n'; else return 2; fi; }",
                "role" => "jq -cS '.targets[0]=\"antiphon-runner_work\"' \"$file\" > \"$root/mutated\"; mv \"$root/mutated\" \"$file\"",
                "inode" => "mount=\"$C1008_FIXTURE_ROOT/volumes/antiphon-runner-temp_work/_data\"; mv \"$mount\" \"$mount.old\"; mkdir \"$mount\"",
                "Labels" => "jq -cS '.volumes[\"antiphon-runner-temp_work\"].Labels[\"foreign\"]=\"owner\"' \"$C1008_FIXTURE_ROOT/docker.json\" > \"$root/docker-next\"; mv \"$root/docker-next\" \"$C1008_FIXTURE_ROOT/docker.json\"",
                _ => "jq -cS '.volumes[\"antiphon-runner-temp_work\"]." + field + "=\"replacement\"' \"$C1008_FIXTURE_ROOT/docker.json\" > \"$root/docker-next\"; mv \"$root/docker-next\" \"$C1008_FIXTURE_ROOT/docker.json\""
            };
            var check = await CheckPreview(fixture, mutation);
            check.Exit.ShouldNotBe(0, "J3 must refuse changed " + field + "; " + check.Output);
            await File.WriteAllTextAsync(fixture.StatePath, fixture.Docker.ToJsonString());
            if (field == "inode")
            {
                var mount = VolumeRetirementFixture.WorkMount(fixture);
                Directory.Delete(mount);
                Directory.Move(mount + ".old", mount);
                // Renaming changes ctime: a new legitimate preview is needed for
                // this restored incarnation, so keep the inode vector last.
            }
            fixture.Removed.ShouldBeEmpty();
        }
        await File.WriteAllTextAsync(file, original);
        // A second fixture supplies an unchanged positive control; the inode cut
        // above intentionally invalidates the first fixture's protected preview.
        using var unchanged = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(unchanged);
        var control = await CheckPreview(unchanged);
        control.Exit.ShouldBe(0, "J3 unchanged incarnations; " + control.Output);
    }

    [Test]
    public async Task Freshness_and_policy_version_are_rechecked()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        var file = ReceiptPath(fixture);
        var original = await File.ReadAllTextAsync(file);
        var ready = DateTimeOffset.Parse(JsonNode.Parse(original)!["readyAt"]!.GetValue<string>()).ToUnixTimeSeconds();
        foreach (var fakeNow in new[] { ready + 901, ready - 61 })
        {
            await File.WriteAllTextAsync(file, original);
            var check = await CheckPreview(fixture, $$"""
                date() {
                    if [ "$*" = '-u +%s' ]; then printf '%s\n' '{{fakeNow}}'; else command date "$@"; fi
                }
                """);
            check.Exit.ShouldNotBe(0, "J4 real immutable receipt expires or exceeds clock skew; " + check.Output);
        }
        foreach (var edit in new[] { ".policyVersion=99", ".schema=1" })
        {
            await File.WriteAllTextAsync(file, original);
            var check = await CheckPreview(fixture, "jq " + VolumeRetirementFixture.Quote(edit) +
                " \"$file\" > \"$root/mutated\"; mv \"$root/mutated\" \"$file\"; cp \"$file\" \"$root/preview.json\"");
            check.Exit.ShouldNotBe(0, "J4 stale/future/unsupported proof refuses " + edit + "; " + check.Output);
            fixture.Removed.ShouldBeEmpty();
        }
        await File.WriteAllTextAsync(file, original);
        await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(file)!, "preview.json"), original);
        (await CheckPreview(fixture)).Exit.ShouldBe(0, "J4 current compatible proof is usable");

        // Admission freshness is checked before the first expensive content
        // observation. Advancing the clock during that observation must not turn
        // the admitted Preview into an execution deadline.
        using var longApply = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(longApply);
        var longReady = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(longApply)))!;
        var admittedAt = DateTimeOffset.Parse(longReady["readyAt"]!.GetValue<string>()).ToUnixTimeSeconds();
        var beforeAudits = longApply.Trace.Count(args => args.Length > 0 && args[0] == "run" && args.Contains("--entrypoint"));
        var longRun = await longApply.Run("retire-temp-runner", LongAuditClock(admittedAt));
        longRun.Exit.ShouldBe(0, "J4 an unexpired Preview admits a long Apply through the real host entry: " + longRun.Output);
        longApply.Removed.Length.ShouldBe(4, "J4 admitted long Apply completes all four exact targets");
        JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(longApply)))!["state"]!.GetValue<string>()
            .ShouldBe("Completed");
        (longApply.Trace.Count(args => args.Length > 0 && args[0] == "run" && args.Contains("--entrypoint")) - beforeAudits)
            .ShouldBe(1, "J4 an Apply with no intervening container effects inventories content once under the held lock");

        using var expiredEntry = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(expiredEntry);
        var expiredReady = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(expiredEntry)))!;
        var expiredAt = DateTimeOffset.Parse(expiredReady["readyAt"]!.GetValue<string>()).ToUnixTimeSeconds() + 901;
        var marker = Path.Combine(expiredEntry.Root, "audit-entered");
        var expiredRun = await expiredEntry.Run("retire-temp-runner", $$"""
            date() { if [ "$*" = '-u +%s' ]; then printf '%s\n' '{{expiredAt}}'; else command date "$@"; fi; }
            C1609_ADMITTED_PID="$BASHPID"; C1609_ADMITTED_AT={{expiredAt - 901}}
            C1609_ADMITTED_DIGEST="$(sha256sum {{VolumeRetirementFixture.Quote(ReceiptPath(expiredEntry))}} | cut -d' ' -f1)"
            eval "$(declare -f c1008_audit_checked | sed '1s/c1008_audit_checked/c1609_original_audit_checked/')"
            c1008_audit_checked() { touch {{VolumeRetirementFixture.Quote(marker)}}; c1609_original_audit_checked; }
            """);
        expiredRun.Exit.ShouldNotBe(0, "J4 an already expired Preview cannot admit Apply");
        expiredEntry.Removed.ShouldBeEmpty();
        File.Exists(marker).ShouldBeFalse("J4 expired admission refuses before any expensive Apply audit");

        using var uncertainClock = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(uncertainClock);
        var uncertainReady = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(uncertainClock)))!;
        var uncertainAt = DateTimeOffset.Parse(uncertainReady["readyAt"]!.GetValue<string>()).ToUnixTimeSeconds();
        var uncertain = await uncertainClock.Run("retire-temp-runner", LongAuditClock(uncertainAt, advanceMonotonic: false));
        uncertain.Exit.ShouldNotBe(0, "J4 wall-clock jumps without matching monotonic time cannot extend authority: " + uncertain.Output);
        uncertainClock.Removed.ShouldBeEmpty();
        JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(uncertainClock)))!["consumed"]!.GetValue<bool>()
            .ShouldBeFalse("J4 uncertain clock leaves the Preview unconsumed");
    }

    private static string LongAuditClock(long admittedAt, bool advanceMonotonic = true, bool preview = false)
    {
        var audit = preview ? "c1008_audit_readonly" : "c1008_audit_checked";
        return $$"""
        printf '%s\n' '{{admittedAt}}' > "$C1008_FIXTURE_ROOT/phase-clock"
        date() {
            case "$*" in
                '-u +%s') cat "$C1008_FIXTURE_ROOT/phase-clock" ;;
                '-u +%Y-%m-%dT%H:%M:%SZ') command date -u -d "@$(cat "$C1008_FIXTURE_ROOT/phase-clock")" +%Y-%m-%dT%H:%M:%SZ ;;
                *) command date "$@" ;;
            esac
        }
        eval "$(declare -f {{audit}} | sed '1s/{{audit}}/c1609_original_clock_audit/')"
        {{audit}}() {
            c1609_original_clock_audit "$@"
            if [ '{{(advanceMonotonic ? "1" : "0")}}' = 1 ] && ! declare -F c1609_real_monotonic_ms >/dev/null; then
                eval "$(declare -f c1609_monotonic_ms | sed '1s/c1609_monotonic_ms/c1609_real_monotonic_ms/')"
                c1609_monotonic_ms() { local value; value="$(c1609_real_monotonic_ms)"; printf '%s\n' "$((value + 901000))"; }
            fi
            printf '%s\n' '{{admittedAt + 901}}' > "$C1008_FIXTURE_ROOT/phase-clock"
        }
        """;
    }

    [Test]
    public async Task Legacy_receipts_are_history_only()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        var file = ReceiptPath(fixture);
        var original = await File.ReadAllTextAsync(file);
        foreach (var legacy in new[] { "{\"schema\":1,\"state\":\"Completed\"}", "{\"schema\":2,\"state\":\"Ready\",\"consumed\":false}", "PASS" })
        {
            await File.WriteAllTextAsync(file, legacy);
            var check = await CheckPreview(fixture);
            check.Exit.ShouldNotBe(0, "J9 historical or copied PASS is not Ready; " + check.Output);
            (await File.ReadAllTextAsync(file)).ShouldBe(legacy, "J9 never upgrade history to authorization");
        }
        await File.WriteAllTextAsync(file, original);
        var current = await CheckPreview(fixture,
            "mkdir -p \"$SERVER2_ROOT/temp-container-retirement\"; printf '{\"schema\":1,\"image\":\"conflict\"}' > \"$SERVER2_ROOT/temp-container-retirement/old.json\"");
        current.Exit.ShouldBe(0, current.Output);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Manual_attestation_is_exact_and_cannot_waive_findings()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        var receipt = ReceiptPath(fixture);
        var scripted = await File.ReadAllTextAsync(receipt);
        var missing = await CheckPreview(fixture, "C1008_MODE=manual");
        missing.Exit.ShouldNotBe(0, "J10 manual without attestation/commissioned authority must refuse before consuming Ready; " + missing.Output);
        (await File.ReadAllTextAsync(receipt)).ShouldBe(scripted);
        fixture.Removed.ShouldBeEmpty();

        var attestation = Path.Combine(fixture.Root, "manual.json");
        var grantPath = Path.Combine(fixture.Root, "server", "manual-authority", VolumeRetirementFixture.Operation + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(grantPath)!);
        var grant = new JsonObject
        {
            ["actor"] = "commissioned-fixture-delegate", ["authorityRef"] = "fixture-task-J10",
            ["expiresAt"] = DateTimeOffset.UtcNow.AddMinutes(15).ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["issuedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["operationId"] = VolumeRetirementFixture.Operation, ["schema"] = 1,
            ["targets"] = JsonNode.Parse(scripted)!["targets"]!.DeepClone()
        };
        await WriteAttestation(grantPath, grant);
        var intent = new JsonObject
        {
            ["schema"] = 1, ["mode"] = "manual", ["actor"] = "commissioned-fixture-delegate",
            ["authorityRef"] = "fixture-task-J10", ["reason"] = "exercise exact manual retirement",
            ["utc"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["operationId"] = VolumeRetirementFixture.Operation, ["phase"] = "Preview",
            ["targets"] = JsonNode.Parse(scripted)!["targets"]!.DeepClone(), ["previewDigest"] = null,
            ["fingerprints"] = JsonNode.Parse(scripted)!["fingerprints"]!.DeepClone()
        };
        await WriteAttestation(attestation, intent);
        var context = "C1008_MODE=manual\nC1008_MANUAL_AUTHORITY_FILE=" + VolumeRetirementFixture.Quote(grantPath) +
            "\nC1008_ATTESTATION_FILE=" + VolumeRetirementFixture.Quote(attestation);
        await VolumeRetirementFixture.ReadyPreview(fixture, context);
        var manual = await File.ReadAllTextAsync(receipt);
        JsonNode.Parse(manual)!["mode"]!.GetValue<string>().ShouldBe("manual", "J10 manual provenance survives the real writer");

        using (var longPreview = new C1008HostFixture(main: false))
        {
            await VolumeRetirementFixture.ReadyPreview(longPreview);
            var longRecord = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(longPreview)))!;
            var longGrant = grant.DeepClone();
            longGrant["targets"] = longRecord["targets"]!.DeepClone();
            var longIntent = intent.DeepClone();
            longIntent["targets"] = longRecord["targets"]!.DeepClone();
            longIntent["fingerprints"] = longRecord["fingerprints"]!.DeepClone();
            var longGrantPath = Path.Combine(longPreview.Root, "server", "manual-authority", VolumeRetirementFixture.Operation + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(longGrantPath)!);
            var longIntentPath = Path.Combine(longPreview.Root, "long-manual.json");
            await WriteAttestation(longGrantPath, longGrant);
            await WriteAttestation(longIntentPath, longIntent);
            var admitted = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var longContext = "C1008_MODE=manual\nC1008_MANUAL_AUTHORITY_FILE=" + VolumeRetirementFixture.Quote(longGrantPath) +
                "\nC1008_ATTESTATION_FILE=" + VolumeRetirementFixture.Quote(longIntentPath) + "\n" + LongAuditClock(admitted, preview: true);
            var completed = await longPreview.Run("retire-temp-runner", longContext, dryRun: true);
            completed.Exit.ShouldBe(0, "J10 manual authority admitted before the long Preview remains bound to that phase: " + completed.Output);
            var readyAfterLongScan = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(longPreview)))!;
            readyAfterLongScan["state"]!.GetValue<string>().ShouldBe("Ready");
            DateTimeOffset.Parse(readyAfterLongScan["readyAt"]!.GetValue<string>()).ToUnixTimeSeconds()
                .ShouldBeGreaterThanOrEqualTo(admitted + 901, "J10 Preview freshness starts at successful completion");
            longPreview.Removed.ShouldBeEmpty();
        }
        var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            await File.ReadAllBytesAsync(receipt))).ToLowerInvariant();
        intent["phase"] = "Apply";
        intent["previewDigest"] = digest;
        var valid = intent.ToJsonString();
        foreach (var vector in new[] { "missing", "actor", "authority", "digest", "operation", "target", "fingerprint", "reason", "stale", "mode", "unsigned" })
        {
            var changed = JsonNode.Parse(valid)!;
            var extra = context;
            switch (vector)
            {
                case "missing": extra += "\nunset C1008_ATTESTATION_FILE"; break;
                case "actor": changed["actor"] = "somebody-else"; break;
                case "authority": extra += "\nunset C1008_MANUAL_AUTHORITY_FILE"; break;
                case "digest": changed["previewDigest"] = new string('0', 64); break;
                case "operation": changed["operationId"] = "c1008" + new string('f', 32); break;
                case "target": changed["targets"]![0] = "antiphon-runner-cache-npm-content"; break;
                case "fingerprint": changed["fingerprints"]!["antiphon-runner-temp_work"]!["CreatedAt"] = "replacement"; break;
                case "reason": changed["reason"] = " "; break;
                case "stale": changed["utc"] = "2000-01-01T00:00:00Z"; break;
                case "mode": changed["mode"] = "scripted"; break;
                case "unsigned": changed["actor"] = "<actor>"; break;
            }
            await WriteAttestation(attestation, changed);
            var rejected = await CheckPreview(fixture, extra);
            rejected.Exit.ShouldNotBe(0, "J10 attestation " + vector + "; " + rejected.Output);
            (await File.ReadAllTextAsync(receipt)).ShouldBe(manual, "J10 refusal cannot rewrite Ready");
            fixture.Removed.ShouldBeEmpty();
        }
        await WriteAttestation(attestation, JsonNode.Parse(valid)!);
        var accepted = await fixture.Run("retire-temp-runner", context);
        accepted.Exit.ShouldBe(0, "J10 exact commissioned attestation consumes the same receipt; " + accepted.Output);
        JsonNode.Parse(await File.ReadAllTextAsync(receipt))!["applyAttestation"]!["actor"]!
            .GetValue<string>().ShouldBe("commissioned-fixture-delegate");
        fixture.Removed.Count(name => name.StartsWith("antiphon-runner-temp_", StringComparison.Ordinal)).ShouldBe(4);
        fixture.ReloadDocker();
        var completedManual = await File.ReadAllTextAsync(receipt);
        var unauthenticatedResume = await fixture.Run("retire-temp-runner", "C1008_RESUME=1");
        unauthenticatedResume.Exit.ShouldNotBe(0, "J10 scripted Resume cannot consume a manual operation; " + unauthenticatedResume.Output);
        (await File.ReadAllTextAsync(receipt)).ShouldBe(completedManual);
        fixture.ReloadDocker();
        var manualResume = await fixture.Run("retire-temp-runner", context + "\nC1008_RESUME=1");
        manualResume.Exit.ShouldBe(0, "J10 fresh commissioned authority may reobserve completed manual intents; " + manualResume.Output);
        fixture.ReloadDocker();
        fixture.Removed.Length.ShouldBe(4, "J10 manual resume never repeats a delete");
        using var unsafeFixture = new C1008HostFixture(main: false);
        var (_, repo) = await VolumeRetirementFixture.SeedPublishedOuter(unsafeFixture);
        await VolumeRetirementFixture.ReadyPreview(unsafeFixture);
        var unsafeReceipt = ReceiptPath(unsafeFixture);
        var unsafePreview = JsonNode.Parse(await File.ReadAllTextAsync(unsafeReceipt))!;
        var unsafeAttestation = Path.Combine(unsafeFixture.Root, "manual.json");
        var unsafeGrantPath = Path.Combine(unsafeFixture.Root, "server", "manual-authority", VolumeRetirementFixture.Operation + ".json");
        Directory.CreateDirectory(Path.GetDirectoryName(unsafeGrantPath)!);
        var unsafeGrant = grant.DeepClone();
        unsafeGrant["targets"] = unsafePreview["targets"]!.DeepClone();
        await WriteAttestation(unsafeGrantPath, unsafeGrant);
        var unsafeIntent = intent.DeepClone();
        unsafeIntent["phase"] = "Preview";
        unsafeIntent["previewDigest"] = null;
        unsafeIntent["targets"] = unsafePreview["targets"]!.DeepClone();
        unsafeIntent["fingerprints"] = unsafePreview["fingerprints"]!.DeepClone();
        await WriteAttestation(unsafeAttestation, unsafeIntent);
        var unsafeContext = "C1008_MODE=manual\nC1008_MANUAL_AUTHORITY_FILE=" + VolumeRetirementFixture.Quote(unsafeGrantPath) +
            "\nC1008_ATTESTATION_FILE=" + VolumeRetirementFixture.Quote(unsafeAttestation);
        await VolumeRetirementFixture.ReadyPreview(unsafeFixture, unsafeContext);
        var cleanManual = await File.ReadAllTextAsync(unsafeReceipt);
        await File.AppendAllTextAsync(Path.Combine(repo, "readme.txt"), "unpublished dirty bytes\n");
        // This method-scoped PC changes only the owned child's audit. The clean
        // authority control above prevents an authority refusal hiding dirty work.
        var bypass = Environment.GetEnvironmentVariable("C1609_J10_MANUAL_BYPASS") == "1"
            ? "\nc1008_audit_readonly() { printf 'repositories=1\\n'; }" : "";
        var refused = await unsafeFixture.Run("retire-temp-runner",
            unsafeContext + bypass, dryRun: true);
        refused.Exit.ShouldNotBe(0, "J10 manual authority cannot waive content findings; " + refused.Output);
        refused.Output.ShouldContain("RecycleWorktreeDirty");
        unsafeFixture.Removed.ShouldBeEmpty();
        (await File.ReadAllTextAsync(unsafeReceipt)).ShouldBe(cleanManual, "J10 unsafe manual preview preserves the prior Ready receipt");
        unsafeIntent["phase"] = "Apply";
        unsafeIntent["previewDigest"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            await File.ReadAllBytesAsync(unsafeReceipt))).ToLowerInvariant();
        await WriteAttestation(unsafeAttestation, unsafeIntent);
        var dirtyApply = await unsafeFixture.Run("retire-temp-runner", unsafeContext);
        dirtyApply.Exit.ShouldNotBe(0, "J10 exact Apply attestation cannot waive dirty content; " + dirtyApply.Output);
        dirtyApply.Output.ShouldContain("RecycleWorktreeDirty", customMessage: dirtyApply.Output);
        unsafeFixture.Removed.ShouldBeEmpty();
        JsonNode.Parse(await File.ReadAllTextAsync(unsafeReceipt))!["consumed"]!.GetValue<bool>()
            .ShouldBeFalse("J10 content refusal cannot consume Ready");
        var lifecycle = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(
            Path.GetDirectoryName(unsafeReceipt)!, "lifecycle.json")))!;
        lifecycle["active"]!.GetValue<bool>().ShouldBeFalse("J10 owning shell finishes its refusing phase");
        lifecycle["complete"]!.GetValue<bool>().ShouldBeTrue();
        lifecycle["children"]!.AsArray().All(child => child!["joined"]!.GetValue<bool>()).ShouldBeTrue();


    }

    [Test]
    public async Task Manual_attestation_public_entry_preserves_all_guards()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var publicManual = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(publicManual);
        var entry = await RunEntryCases(publicManual.Root, "c1609-manual-cases.mjs", 450);
        entry.Exit.ShouldBe(0, "J10 public manual template, authenticated Preview/Apply and refusal controls: " + entry.Output);
        entry.Output.ShouldContain("C1609_MANUAL passed");
    }

    private static Task WriteAttestation(string path, JsonNode value)
    {
        JsonNode Sort(JsonNode node) => node switch
        {
            JsonObject obj => new JsonObject(obj.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value is null ? null : Sort(pair.Value)))),
            JsonArray array => new JsonArray(array.Select(item => item is null ? null : Sort(item)).ToArray()),
            _ => node.DeepClone()
        };
        return File.WriteAllTextAsync(path, Sort(value).ToJsonString(new System.Text.Json.JsonSerializerOptions
        { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n");
    }

    private static string ReceiptPath(C1008HostFixture fixture) =>
        Path.Combine(fixture.Root, "server", "retirement", VolumeRetirementFixture.Operation, "receipt.json");

    [Test]
    public async Task Changed_content_and_remote_proof_refuse()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var results = new List<string>();
        foreach (var vector in new[] { "published-ref", "dirty", "remote-loss", "unchanged" })
        {
            using var fixture = new C1008HostFixture(main: false);
            var (bare, repo) = await VolumeRetirementFixture.SeedPublishedOuter(fixture);
            await VolumeRetirementFixture.ReadyPreview(fixture);
            if (vector == "published-ref")
            {
                // The OID was already published: a new location still changes
                // the safety inventory and needs another preview.
                var edit = await VolumeRetirementFixture.Bash("git -C " + VolumeRetirementFixture.Quote(repo) +
                    " branch new-location HEAD");
                edit.Exit.ShouldBe(0, edit.Output);
            }
            if (vector == "dirty") await File.AppendAllTextAsync(Path.Combine(repo, "readme.txt"), "retained bytes");
            if (vector == "remote-loss") Directory.Move(bare, bare + ".unavailable");
            var applied = await fixture.Run("retire-temp-runner", VolumeRetirementFixture.ShellProbe);
            var safe = vector == "unchanged"
                ? applied.Exit == 0 && fixture.Removed.Length == 4
                : applied.Exit != 0 && fixture.Removed.Length == 0;
            if (!safe) results.Add(vector + " exit=" + applied.Exit + " removed=" + string.Join(",", fixture.Removed) +
                " out=" + VolumeRetirementFixture.Truncate(applied.Output));
        }
        results.ShouldBeEmpty("J5 fresh content/publication and exact preview inventory; " + string.Join(" | ", results));
    }

    [Test]
    public async Task Every_delete_rechecks_full_live_guards()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var errors = new List<string>();
        var script = Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh");
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        fixture.Docker["fault"] = "c1609-late-temp-busy";
        var applied = await fixture.Run("retire-temp-runner", VolumeRetirementFixture.ShellProbe);
        if (applied.Exit == 0 || !fixture.Removed.SequenceEqual(new[] { "antiphon-runner-temp_runner-state" }))
            errors.Add("between-delete busy guard: exit=" + applied.Exit + " removed=" + string.Join(",", fixture.Removed));
        fixture.Trace.Any(row => row.Contains("down") && row.Contains("-v")).ShouldBeFalse(
            "J6 a broad Compose removal cannot check the boundary between exact targets");
        foreach (var vector in new[] { "stable-fourth", "exhausted", "over-budget", "malformed", "bound" })
        {
            var run = await VolumeRetirementFixture.Bash($$"""
                set -euo pipefail
                source {{VolumeRetirementFixture.Quote(script)}}
                CASE_DIR={{VolumeRetirementFixture.Quote(Path.Combine(fixture.Root, "census"))}}
                mkdir -p "$CASE_DIR"
                : > "$CASE_DIR/c1609-census.jsonl"
                ticks=0; reads=0; sleeps=''
                c1609_monotonic_ms() { printf '%s\n' "$ticks"; }
                sleep() { sleeps="$sleeps $1"; ticks=$((ticks + $1 * 1000)); }
                c1008_tasks_collect_attempt() {
                    reads=$((reads + 1))
                    C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Unstable'
                    case '{{vector}}' in
                        stable-fourth) [ "$reads" -ne 4 ] || { C1008_TASK_ERROR=''; return 0; } ;;
                        over-budget) ticks=$((ticks + 100000)); [ "$reads" -ne 2 ] || { C1008_TASK_ERROR=''; return 0; } ;;
                        malformed) C1008_TASK_ERROR='RecycleTaskCensusUnknown cause=Malformed' ;;
                        bound) C1008_TASK_ERROR=RecycleLandInFlight ;;
                    esac
                    return 2
                }
                code=0; c1609_census_v2_loop || code=$?
                printf 'RESULT code=%s reads=%s sleeps=%s cause=%s\n' "$code" "$reads" "$sleeps" "$C1008_TASK_ERROR"
                jq -sc '{attempts:length,final:.[-1].cause}' "$CASE_DIR/c1609-census.jsonl"
                """);
            run.Exit.ShouldBe(0, "J6 census harness executes; " + run.Output);
            var expected = vector switch
            {
                "stable-fourth" => "code=0 reads=4 sleeps= 2 5 10",
                "exhausted" => "code=2 reads=4 sleeps= 2 5 10",
                "over-budget" => "code=2 reads=2 sleeps= 2",
                _ => "code=2 reads=1 sleeps="
            };
            if (!run.Output.Contains(expected, StringComparison.Ordinal)) errors.Add(vector + ": " + run.Output);
            var expectedAttempts = vector is "stable-fourth" or "exhausted" ? 4 : vector == "over-budget" ? 2 : 1;
            if (!run.Output.Contains("\"attempts\":" + expectedAttempts, StringComparison.Ordinal))
                errors.Add(vector + ": incomplete attempt journal: " + run.Output);
        }
        errors.ShouldBeEmpty("J6 effect-boundary guards, bounded retries and complete attempt journal; " + string.Join(" | ", errors));
    }

    // R5 (CARD-1638): 2x the slowest measured sample, 559.732s loaded (official run
    // 20261031-173834-a268, see below). Passing Linux receipts before the Close matrix:
    // 454.2s, 474.2s, 481.9s. Overrides the 600s class timeout for this method only.
    // Provisional: n=4.
    [Test]
    [Timeout(1_120_000)]
    public async Task Journal_intents_and_partial_resume_are_exact()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        // The v1 absent-work adapter must never suppress a fresh v2 role
        // failure. Main retains its cached-audit recovery contract.
        // The temp failure path calls c1609_audit_failure_detail, which production
        // gets from c1609_load_retirement sourcing c1008-retirement.sh whole.
        foreach (var project in new[] { "antiphon-runner", "antiphon-runner-temp" })
        {
            var checkedAudit = await VolumeRetirementFixture.Bash($$"""
                set -euo pipefail
                source {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh"))}}
                source <(sed -n '/^c1008_audit_checked() {/,/^}/p' {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c590-remote.sh"))}})
                C1008_PROJECT={{project}}; TEMP_PROJECT=antiphon-runner-temp; C1008_RESUME=1
                C1008_RECORD="$(jq -cn --arg name "$C1008_PROJECT"_work '{phase:"removing",volumes:{($name):{outcome:"pending"} },audit:"old-audit"}')"
                c1008_volume() { printf null; }
                c1008_audit() { printf 'audit check=metadata status=2 repo=. reason=role-unknown\n'; return 2; }
                c1008_save() { :; }
                c1008_refuse() { printf 'REFUSED %s\n' "$1"; exit 2; }
                c1008_audit_checked
                printf 'RESULT=%s\n' "$C1008_AUDIT"
                """);
            checkedAudit.Exit.ShouldBe(project == "antiphon-runner-temp" ? 2 : 0,
                "J8 temp resume must execute fresh role proof; main keeps its v1 adapter; " + checkedAudit.Output);
            checkedAudit.Output.ShouldContain(project == "antiphon-runner-temp" ? "reason=role-unknown" : "RESULT=old-audit");
        }
        await JournalCuts(["before-intent", "before-rm", "after-rm"]);
    }

    [Test]
    public async Task Journal_intents_and_partial_resume_are_exact_replacement()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        await JournalCuts(["replacement", "unattributed-absence"]);
    }

    [Test]
    public async Task Journal_intents_and_partial_resume_are_exact_close()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var closeFixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(closeFixture,
            "C1008_OPERATION=c100800000000000000000000000000000002");
        await VolumeRetirementFixture.ReadyPreview(closeFixture);
        var close = await RunCloseCases(closeFixture.Root);
        close.Exit.ShouldBe(0, "J8 actual public Close, same host locks and complete census: " + close.Output);
        close.Output.ShouldContain("C1609_CLOSE passed");
    }

    private static async Task JournalCuts(string[] cuts)
    {
        var failures = new List<string>();
        foreach (var cut in cuts)
        {
            using var fixture = new C1008HostFixture(main: false);
            await VolumeRetirementFixture.ReadyPreview(fixture);
            var hook = cut == "before-intent" || cut == "unattributed-absence"
                ? "c1609_target_intent() { return 1; }"
                : cut == "after-rm"
                    ? "c1609_target_result() { return 1; }"
                    : "docker() { if [ \"$1 $2\" = 'volume rm' ]; then return 1; fi; bash " +
                      VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures/c1008-fake-docker.sh")) + " \"$@\"; }";
            var interrupted = await fixture.Run("retire-temp-runner", "c1609_load_retirement\n" + hook);
            interrupted.Exit.ShouldNotBe(0, "J8 injected persistence/effect cut " + cut + "; " + interrupted.Output);
            fixture.ReloadDocker();
            var record = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(fixture)))!;
            var intents = record["intents"]?.AsArray();
            if (cut is "before-intent" or "unattributed-absence")
                (intents?.Count ?? 0).ShouldBe(0, "J8 a failed durable intent cannot authorize removal");
            else
            {
                intents!.Count.ShouldBe(1);
                intents[0]!["name"]!.GetValue<string>().ShouldBe("antiphon-runner-temp_runner-state");
                intents[0]!["result"]!.GetValue<string>().ShouldBe("pending");
            }
            fixture.Removed.Length.ShouldBe(cut == "after-rm" ? 1 : 0);
            if (cut == "replacement")
                fixture.Docker["volumes"]!["antiphon-runner-temp_runner-state"]!["CreatedAt"] = "2026-10-30T00:00:00Z";
            if (cut == "unattributed-absence")
                fixture.Docker["volumes"]!.AsObject().Remove("antiphon-runner-temp_runner-state");
            var resumed = await fixture.Run("retire-temp-runner", "C1008_RESUME=1");
            if (cut is "replacement" or "unattributed-absence")
            {
                if (resumed.Exit == 0 || fixture.Removed.Length != 0)
                    failures.Add(cut + " must refuse without another effect: " + resumed.Output);
                continue;
            }
            if (resumed.Exit != 0 || fixture.Removed.Distinct().Count() != 4 || fixture.Removed.Length != 4)
            {
                failures.Add(cut + " must reprove and finish exactly once: " + resumed.Output);
                continue;
            }
            record = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(fixture)))!;
            record["state"]!.GetValue<string>().ShouldBe("Completed");
            record["intents"]!.AsArray().Count.ShouldBe(4);
            record["effects"]!.AsArray().Count.ShouldBe(4);
            record["intents"]!.AsArray().All(row => row!["result"]!.GetValue<string>() is "removed" or "removed-observed").ShouldBeTrue();
            fixture.ReloadDocker();
            var again = await fixture.Run("retire-temp-runner", "C1008_RESUME=1");
            again.Exit.ShouldBe(0, "J8 final receipt copy/replay does not repeat deletions; " + again.Output);
            fixture.Removed.Length.ShouldBe(4);
        }
        failures.ShouldBeEmpty("J8 crash/resume safety; " + string.Join(" | ", failures));
    }

    // Official run 20261031-173834-a268 cancelled this child at 120s. The loaded
    // pre-close was about 440s (method 559.732s) and a second sample ended at
    // 320.105s, so the close budget stays inside the 1120s method timeout.
    // One idle run printed C1609_CLOSE_ELAPSED_SECONDS=69.177 (n=1, provisional).
    // 150s stays above that sample and beside the loaded pre-close. The loaded
    // close duration is censored at 120s. Per-spawn pwsh 30s and bash 20s bounds
    // are unchanged.
    private const int CloseBudgetSeconds = 150;

    private static async Task<(int Exit, string Output)> RunCloseCases(string root)
    {
        var started = DateTimeOffset.UtcNow;
        var close = await RunEntryCases(root, "c1609-close-cases.mjs", CloseBudgetSeconds);
        var elapsed = (DateTimeOffset.UtcNow - started).TotalSeconds;
        Console.WriteLine("C1609_CLOSE_ELAPSED_SECONDS=" + elapsed.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        return close;
    }

    private static async Task<(int Exit, string Output)> RunEntryCases(string root, string driver, int seconds)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("node")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = DockerStackDocuments.RepoRoot
        };
        psi.ArgumentList.Add(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures", driver));
        psi.ArgumentList.Add(root);
        using var timing = TestTiming.BeginProcess("node", psi.ArgumentList.Count, "cli");
        using var child = System.Diagnostics.Process.Start(psi)!;
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        // New Close matrix: bounded initial collection, not a change to the
        // existing crash/resume drivers' 30s bounds. Per-call phases are retained.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try { await child.WaitForExitAsync(deadline.Token); }
        catch { if (!child.HasExited) { child.Kill(true); await child.WaitForExitAsync(); } throw; }
        return (child.ExitCode, await stdout + await stderr);
    }

    [Test]
    public async Task Lock_order_excludes_supported_writers()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var pc = Environment.GetEnvironmentVariable("C1609_J7_SKIP_ROLLOUT_LOCK") == "1";
        Console.WriteLine("J7 skip-rollout positive control=" + pc);
        using var holder = new C1008HostFixture(main: false);
        var held = Path.Combine(holder.Root, "held");
        var release = Path.Combine(holder.Root, "release");
        var first = holder.Run("retire-temp-runner", $$"""
            eval "$C1008_CACHE_LOCK_SOURCE_BODY"
            c1008_status_proof() {
                touch {{VolumeRetirementFixture.Quote(held)}}
                while [ ! -f {{VolumeRetirementFixture.Quote(release)}} ]; do sleep 0.02; done
                write_result true '' 0
            }
            """, dryRun: true);
        var fixtures = new List<C1008HostFixture>();
        var runs = new List<Task<(int Exit, string Output)>>();
        try
        {
            await WaitForBarrier(held, first);
            foreach (var entry in new[] { "deploy-temp-runner", "preview", "resume" })
            {
                var contender = new C1008HostFixture(main: false);
                fixtures.Add(contender);
                var requested = Path.Combine(contender.Root, "requested");
                var acquired = Path.Combine(contender.Root, "acquired");
                var extra = $$"""
                    SERVER2_ROOT={{VolumeRetirementFixture.Quote(Path.Combine(holder.Root, "server"))}}
                    eval "$C1008_CACHE_LOCK_SOURCE_BODY"
                    flock() {
                        printf '%s\n' "$3" >> {{VolumeRetirementFixture.Quote(requested)}}
                        command flock "$@" || return $?
                        printf '%s\n' "$3" >> {{VolumeRetirementFixture.Quote(acquired)}}
                    }
                    c1008_status_proof() { write_result true '' 0; }
                    c1609_temp_retirement_clearable() { write_result true '' 0; }
                    """;
                if (entry == "resume") extra += "\nC1008_RESUME=1";
                // Test-only method-scoped PC. Production source and the shared
                // fixture remain unchanged; only this owned child loses FD 8.
                if (pc) extra += "\nc1008_rollout_lock() { :; }";
                var run = contender.Run(entry == "preview" || entry == "resume" ? "retire-temp-runner" : entry,
                    extra, dryRun: entry == "preview");
                runs.Add(run);
                await WaitForBarrier(requested, run);
                File.ReadAllLines(requested).ShouldBe(new[] { "8" }, "J7 rollout precedes cache: " + entry);
                File.Exists(acquired).ShouldBeFalse("J7 supported writer waits behind the held rollout: " + entry);
                contender.Trace.ShouldBeEmpty("J7 no Docker read or effect before admission: " + entry);
            }
            using var timed = new C1008HostFixture(main: false);
            var timeout = await timed.Run("deploy-temp-runner", $$"""
                SERVER2_ROOT={{VolumeRetirementFixture.Quote(Path.Combine(holder.Root, "server"))}}
                flock() { command flock -w 0.1 "$3"; }
                """);
            timeout.Exit.ShouldBe(2, "J7 real flock timeout; " + timeout.Output);
            timeout.Output.ShouldContain("RecycleRolloutBusy");
            timed.Trace.ShouldBeEmpty("J7 timeout has no Docker calls");
            timed.Removed.ShouldBeEmpty();
        }
        finally
        {
            File.WriteAllText(release, "release");
            var settled = await first;
            // Await all supported writers even when the positive control fails.
            try { await Task.WhenAll(runs); }
            finally { foreach (var fixture in fixtures) fixture.Dispose(); }
            settled.Exit.ShouldBe(0, "J7 holder joined; " + settled.Output);
        }

        // A cache-only holder never needs rollout. A waiter may own rollout
        // while waiting on cache; releasing cache must let that waiter finish.
        using var cache = new C1008HostFixture(main: false);
        using var waiting = new C1008HostFixture(main: false);
        var cacheHeld = Path.Combine(cache.Root, "cache-held");
        var cacheRelease = Path.Combine(cache.Root, "cache-release");
        var requestedCache = Path.Combine(waiting.Root, "cache-requested");
        var acquiredCache = Path.Combine(waiting.Root, "cache-acquired");
        var cacheRun = cache.Run("retire-temp-runner", $$"""
            eval "$C1008_CACHE_LOCK_SOURCE_BODY"
            LANE=host
            c849_lock
            touch {{VolumeRetirementFixture.Quote(cacheHeld)}}
            while [ ! -f {{VolumeRetirementFixture.Quote(cacheRelease)}} ]; do sleep 0.02; done
            write_result true '' 0
            """);
        Task<(int Exit, string Output)>? waitingRun = null;
        try
        {
            await WaitForBarrier(cacheHeld, cacheRun);
            waitingRun = waiting.Run("retire-temp-runner", $$"""
                SERVER2_ROOT={{VolumeRetirementFixture.Quote(Path.Combine(cache.Root, "server"))}}
                eval "$C1008_CACHE_LOCK_SOURCE_BODY"
                flock() {
                    command flock "$@" || return $?
                    printf '%s\n' "$3" >> {{VolumeRetirementFixture.Quote(acquiredCache)}}
                }
                original_cache_lock=$(declare -f c849_lock)
                eval "$(printf '%s' "$original_cache_lock" | sed 's/^c849_lock/c849_lock_original/')"
                c849_lock() { touch {{VolumeRetirementFixture.Quote(requestedCache)}}; c849_lock_original; }
                c1008_status_proof() { write_result true '' 0; }
                """, dryRun: true);
            await WaitForBarrier(requestedCache, waitingRun);
            File.ReadAllLines(acquiredCache).ShouldBe(new[] { "8" }, "J7 waiter owns rollout and waits only for cache");
            waitingRun.IsCompleted.ShouldBeFalse("J7 cache barrier holds the waiter");
        }
        finally
        {
            File.WriteAllText(cacheRelease, "release");
            var settled = await cacheRun;
            var resumed = waitingRun is null ? (Exit: 0, Output: "not started") : await waitingRun;
            settled.Exit.ShouldBe(0, "J7 cache-only holder joined; " + settled.Output);
            resumed.Exit.ShouldBe(0, "J7 no cache-to-rollout inversion; " + resumed.Output);
        }
    }

    [Test]
    public async Task Ready_publication_requires_file_and_directory_durability()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        foreach (var vector in new[] { "file", "directory", "positive" })
        {
            using var fixture = new C1008HostFixture(main: false);
            var trace = Path.Combine(fixture.Root, "ready-sync.trace");
            await File.WriteAllTextAsync(trace, "");
            var module = Path.Combine(fixture.Root, "ready-durability-module.sh");
            var hooks = $$"""
                eval "$(declare -f c1609_write_ready_receipt | sed '1s/c1609_write_ready_receipt/c1901_original_ready_writer/')"
                C1901_READY_ACTIVE=0
                C1901_PAYLOAD_SYNCED=0
                c1609_write_ready_receipt() {
                    local status=0
                    C1901_READY_ACTIVE=1
                    c1901_original_ready_writer "$@" || status=$?
                    C1901_READY_ACTIVE=0
                    return "$status"
                }
                sync() {
                    local arg payload=0
                    if [ "$C1901_READY_ACTIVE" = 1 ]; then
                        for arg in "$@"; do
                            if [ -f "$arg" ] && jq -e '.schema==2 and .state=="Ready"' "$arg" >/dev/null 2>&1; then
                                printf 'payload\n' >> {{VolumeRetirementFixture.Quote(trace)}}
                                payload=1
                                if [ {{VolumeRetirementFixture.Quote(vector)}} = file ]; then
                                    printf 'fault-file\n' >> {{VolumeRetirementFixture.Quote(trace)}}
                                    return 1
                                fi
                            fi
                            if [ -d "$arg" ] && [ "$C1901_PAYLOAD_SYNCED" = 1 ] && [ -f {{VolumeRetirementFixture.Quote(ReceiptPath(fixture))}} ]; then
                                printf 'directory-after-payload\n' >> {{VolumeRetirementFixture.Quote(trace)}}
                                if [ {{VolumeRetirementFixture.Quote(vector)}} = directory ]; then
                                    printf 'fault-directory\n' >> {{VolumeRetirementFixture.Quote(trace)}}
                                    return 1
                                fi
                            fi
                        done
                    fi
                    command sync "$@" || return $?
                    [ "$payload" != 1 ] || C1901_PAYLOAD_SYNCED=1
                }
                """;
            await File.WriteAllTextAsync(module,
                await File.ReadAllTextAsync(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh")) + "\n" + hooks + "\n");
            var run = await fixture.Run("retire-temp-runner", "export C1609_RETIREMENT_FILE=" +
                VolumeRetirementFixture.Quote(module), dryRun: true);
            var events = await File.ReadAllLinesAsync(trace);
            fixture.Removed.ShouldBeEmpty("durability checks operate only on a fixture Preview");
            var receipt = ReceiptPath(fixture);
            if (vector != "positive")
            {
                run.Exit.ShouldBe(2, run.Output);
                events.ShouldContain("fault-" + vector, "the intended Ready publication fsync was reached");
                run.Output.ShouldContain("RecycleReceiptUnavailable");
                run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
                if (vector == "file") File.Exists(receipt).ShouldBeFalse("file contents must be durable before publishing the authority receipt");
                else File.Exists(receipt).ShouldBeTrue("the directory fault must occur after the authoritative receipt rename");
                continue;
            }
            run.Exit.ShouldBe(0, run.Output);
            run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
            events.Count(x => x == "payload").ShouldBe(3, "all three Ready payloads are fsynced");
            events.ShouldContain("directory-after-payload");
            var bytes = await File.ReadAllBytesAsync(receipt);
            var nonce = JsonNode.Parse(await File.ReadAllTextAsync(receipt))!["phaseNonce"]!.GetValue<string>();
            (await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(receipt)!, "preview-" + nonce + ".json"))).ShouldBe(bytes);
            (await File.ReadAllBytesAsync(Path.Combine(Path.GetDirectoryName(receipt)!, "preview.json"))).ShouldBe(bytes);
        }
    }

    [Test]
    [Timeout(100_000)] // CARD-1955 provisional n=2: body 41-43s, about 2x rounded up.
    public async Task Large_ready_rendering_precedes_the_unchanged_final_fence()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof(); proof.Exit.ShouldBe(0, proof.Output);
        var padding = Path.Combine(f.Root, "large-audit.txt");
        // The reported audit had 10,417 lines / 1,131,573 bytes. Keep at least
        // that workload, including findings, and model a loaded renderer at 12s,
        // beyond the provisional 11,000 ms host fence (CARD-1955).
        var rows = Enumerable.Range(0, 10417).Select(i =>
            i % 100 == 0 ? "{\"kind\":\"fixture\",\"path\":\"retained-evidence\",\"commit\":null}" :
            "fixture-audit-row=" + i.ToString("D5") + " " + new string('x', 100));
        await File.WriteAllTextAsync(padding, string.Join('\n', rows) + "\n");
        new FileInfo(padding).Length.ShouldBeGreaterThan(1_131_573);
        var trace = Path.Combine(f.Root, "render.trace");
        var hooks = $$"""
            eval "$(declare -f c1609_monotonic_ms | sed '1s/c1609_monotonic_ms/c1955_real_monotonic_ms/')"
            C1955_MONO_OFFSET=0
            c1609_monotonic_ms() {
                local value
                value="$(c1955_real_monotonic_ms)" || return 1
                printf '%s\n' "$((value + C1955_MONO_OFFSET))"
            }
            eval "$(declare -f c1609_publication_gate | sed '1s/c1609_publication_gate/c1955_original_gate/')"
            c1609_publication_gate() {
                cat -- {{VolumeRetirementFixture.Quote(padding)}} >> "$CASE_DIR/preview-audit.out" || return 1
                c1955_original_gate "$@"
            }
            eval "$(declare -f c1609_copy_preview_rows | sed '1s/c1609_copy_preview_rows/c1955_original_render/')"
            c1609_copy_preview_rows() {
                printf 'start %s\n' "$(c1609_monotonic_ms)" >> {{VolumeRetirementFixture.Quote(trace)}}
                # The final binding clock is read after this render. Charge the
                # loaded 12s here, on the clock the fence already calls.
                C1955_MONO_OFFSET=$((C1955_MONO_OFFSET + 12000))
                c1955_original_render "$@" || return 1
                printf 'done %s\n' "$(c1609_monotonic_ms)" >> {{VolumeRetirementFixture.Quote(trace)}}
            }
            """;
        var module = await WriteFenceModule(f, hooks);
        var renderedBeforeControl = false;
        var run = await f.Preview(proof, extra: "export C1609_RETIREMENT_FILE=" + VolumeRetirementFixture.Quote(module),
            beforeControl: async () =>
            {
                var snapshot = File.Exists(trace) ? await LiveFixtureText.ReadCompleteLinesWithRetryAsync(trace) : [];
                renderedBeforeControl = snapshot.LastOrDefault()?.StartsWith("done ", StringComparison.Ordinal) == true;
                File.Exists(Path.Combine(f.Root, "server/retirement", VolumeRetirementFixture.Operation, "receipt.json"))
                    .ShouldBeFalse("staging never installs Ready before fresh live control");
            });
        f.ControlRequests.ShouldBe(1, "real live-origin control must succeed for this witness");
        (await File.ReadAllTextAsync(Path.Combine(f.Root, "coordinator.log"))).ShouldContain("C1609_CONTROL_REQUEST ");
        run.Exit.ShouldBe(0, "the same full render workload must fit by preceding the final binding clock; " + VolumeRetirementFixture.Truncate(run.Output));
        renderedBeforeControl.ShouldBeTrue();
        var events = await File.ReadAllLinesAsync(trace);
        events.Length.ShouldBe(2, "the complete audit is rendered exactly once");
        (long.Parse(events[1].Split(' ')[1]) - long.Parse(events[0].Split(' ')[1])).ShouldBeGreaterThanOrEqualTo(12000);
        var root = Path.Combine(f.Root, "server/retirement", VolumeRetirementFixture.Operation);
        (await File.ReadAllTextAsync(Path.Combine(root, "audit.txt"))).ShouldEndWith(await File.ReadAllTextAsync(padding));
        File.ReadAllLines(Path.Combine(root, "findings.jsonl")).Length.ShouldBeGreaterThanOrEqualTo(105);
        (await File.ReadAllTextAsync(Path.Combine(root, "proof.md"))).ShouldContain("state: Ready");
        run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
    }

    // Expire both observations after the real Ready rename and directory flush.
    private const string ExpirePublishedReady = """
            eval "$(declare -f c1609_window_step | sed '1s/c1609_window_step/c2927_step/')"
            c1609_window_step() {
                if [ "$1" = ready-published ]; then
                    printf 'C1955_READY_INSTALLED\n'
                    C1609_CONTROL_STARTED=$((C1609_CONTROL_STARTED-12000))
                fi
                c2927_step "$@"
            }
            """;

    [Test]
    [Timeout(100_000)] // CARD-1955 provisional n=2: body 41-43s, about 2x rounded up.
    public async Task Late_ready_fence_refusal_invalidates_apply_admission()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof(); proof.Exit.ShouldBe(0, proof.Output);
        var module = await WriteFenceModule(f, ExpirePublishedReady);
        var run = await f.Preview(proof, extra: "export C1609_RETIREMENT_FILE=" + VolumeRetirementFixture.Quote(module));
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain("C1955_READY_INSTALLED");
        run.Output.ShouldContain("reason=proof-stale");
        run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        f.ControlRequests.ShouldBe(2, "the replacement also expired");
        var root = Path.Combine(f.Root, "server/retirement", VolumeRetirementFixture.Operation);
        var receipt = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "receipt.json")))!;
        receipt["state"]!.GetValue<string>().ShouldBe("Refused", "a refused enclosing preview cannot leave Apply authority");
        var nonce = receipt["phaseNonce"]!.GetValue<string>();
        var preview = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "preview-" + nonce + ".json")))!;
        preview["state"]!.GetValue<string>().ShouldBe("Ready", "immutable preview evidence remains intact");
        preview["consumed"]!.GetValue<bool>().ShouldBeFalse();
        (await CheckPreview(f.Host!)).Exit.ShouldNotBe(0, "low-level Apply admission refuses the invalidated receipt");
        var packet = Path.Combine(f.Root, "read-packet.sh");
        // Unit 67: the read packet is RollingPs.NewC1609RetirementReadPacket (scripts/c1609-read-packet.ps1 before, run in pwsh).
        var readPacket0 = Antiphon.Nightly.RollingPs.NewC1609RetirementReadPacket(
            await File.ReadAllTextAsync(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh")),
            await File.ReadAllTextAsync(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c590-remote.sh")), VolumeRetirementFixture.Operation, clearable: false);
        await File.WriteAllTextAsync(packet, readPacket0.Replace("/home/mc/antiphon-server2", Path.Combine(f.Root, "server"), StringComparison.Ordinal));
        var readPacket = await f.Run("bash", [packet]);
        readPacket.Exit.ShouldNotBe(0, "the public wrapper must also refuse admission; " + readPacket.Output);
        readPacket.Output.ShouldNotContain("\"state\":\"Ready\"");
        var diagnostics = File.ReadAllLines(Path.Combine(root, "publication-diagnostics.jsonl"));
        diagnostics.Length.ShouldBeGreaterThan(0);
        diagnostics.All(line => line.Length < 512).ShouldBeTrue("fixed fields only; no raw stderr/origins/audit payload");
        var diagnostic = diagnostics.Select(line => JsonNode.Parse(line)!).Last(row => row["stage"]!.GetValue<string>() == "ready-published");
        diagnostic["elapsedMs"]!.GetValue<long>().ShouldBeGreaterThan(11000);
        diagnostic["limitMs"]!.GetValue<int>().ShouldBe(11000);
        (await File.ReadAllTextAsync(Path.Combine(root, "proof.md"))).ShouldContain("state: Ready", customMessage: "refusal must preserve rendered preview evidence");
        f.Host!.Removed.ShouldBeEmpty();
    }

    [Test]
    [Timeout(100_000)] // CARD-1955 provisional: same fence body as the successful revocation witness.
    public async Task Failed_refused_persist_refuses_active_lifecycle_apply()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof(); proof.Exit.ShouldBe(0, proof.Output);
        var hooks = ExpirePublishedReady + "\n" + """
            eval "$(declare -f c1609_persist | sed '1s/c1609_persist/c1955_original_persist/')"
            c1609_persist() {
                local payload
                payload="$(cat)"
                if printf '%s\n' "$payload" | jq -e 'type=="object" and .schema==2 and .state=="Refused" and .consumed==true' >/dev/null 2>&1; then
                    printf 'C1955_REFUSED_PERSIST_FAILED\n'
                    return 1
                fi
                printf '%s\n' "$payload" | c1955_original_persist "$@"
            }
            """;
        var module = await WriteFenceModule(f, hooks);
        var run = await f.Preview(proof, extra: "export C1609_RETIREMENT_FILE=" + VolumeRetirementFixture.Quote(module));
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain("C1955_READY_INSTALLED");
        run.Output.ShouldContain("C1955_REFUSED_PERSIST_FAILED");
        run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        f.ControlRequests.ShouldBe(2, "the replacement also expired");
        var root = Path.Combine(f.Root, "server/retirement", VolumeRetirementFixture.Operation);
        var receiptPath = Path.Combine(root, "receipt.json");
        var lifecyclePath = Path.Combine(root, "lifecycle.json");
        var receiptBytes = await File.ReadAllBytesAsync(receiptPath);
        var lifecycleBytes = await File.ReadAllBytesAsync(lifecyclePath);
        var receipt = JsonNode.Parse(receiptBytes)!;
        receipt["state"]!.GetValue<string>().ShouldBe("Ready", "a failed revocation persist leaves the mutable receipt Ready");
        receipt["consumed"]!.GetValue<bool>().ShouldBeFalse();
        var nonce = receipt["phaseNonce"]!.GetValue<string>();
        var preview = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "preview-" + nonce + ".json")))!;
        preview["state"]!.GetValue<string>().ShouldBe("Ready", "immutable preview evidence remains intact");
        preview["consumed"]!.GetValue<bool>().ShouldBeFalse();
        var lifecycle = JsonNode.Parse(lifecycleBytes)!;
        lifecycle["active"]!.GetValue<bool>().ShouldBeTrue("phase_end must not clear a phase whose revocation persist failed");
        var admission = await CheckPreview(f.Host!);
        var restart = await BeginPhase(f.Host!);
        (admission.Exit != 0 && restart.Exit != 0).ShouldBeTrue(
            "later host admission and phase_begin must both refuse; admission=" + admission.Exit +
            " phase=" + restart.Exit + " admission-out=" + VolumeRetirementFixture.Truncate(admission.Output) +
            " phase-out=" + VolumeRetirementFixture.Truncate(restart.Output));
        admission.Output.ShouldContain("reason=lifecycle-active recovery=new-operation");
        restart.Output.ShouldContain("reason=lifecycle-active recovery=new-operation");
        (await File.ReadAllBytesAsync(receiptPath)).ShouldBe(receiptBytes, "refused admission must not consume Ready");
        (await File.ReadAllBytesAsync(lifecyclePath)).ShouldBe(lifecycleBytes, "refused phase_begin must not replace the active lifecycle");
        var recycle = await f.Host!.Run("retire-temp-runner");
        recycle.Exit.ShouldBe(2, "c1008_recycle must refuse the same operation; " + VolumeRetirementFixture.Truncate(recycle.Output));
        recycle.Output.ShouldContain("reason=lifecycle-active recovery=new-operation");
        recycle.Output.ShouldContain("DIAGNOSIS=RecycleReceiptUnavailable");
        f.Host.Removed.ShouldBeEmpty();
        (await File.ReadAllBytesAsync(receiptPath)).ShouldBe(receiptBytes, "refused recycle must leave the Ready receipt unconsumed");
        (await File.ReadAllBytesAsync(lifecyclePath)).ShouldBe(lifecycleBytes);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2927_Slow_host_renews_only_live_observations_before_removal(bool withdraw, CancellationToken cancellationToken)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        // Age one successful observation at Ready and the first pending delete.
        // Leave the real helper clock, Git reads and control replies intact.
        var hooks = $$"""
            eval "$(declare -f c1609_effect_publication_fresh | sed '1s/c1609_effect_publication_fresh/c2927_original_fresh/')"
            c1609_effect_publication_fresh() {
                if [ "${1:-effect}" = "$age_at" ]; then
                    age_at=done
                    C1609_CONTROL_STARTED=$((C1609_CONTROL_STARTED-60000))
                    printf 'C2927_AGED %s\n' "${1:-effect}"
                    if [ "$#" = 0 ] && [ "{{(withdraw ? 1 : 0)}}" = 1 ]; then
                        git -C {{VolumeRetirementFixture.Quote(f.Bare)}} update-ref -d refs/heads/main || return 1
                    fi
                fi
                c2927_original_fresh "$@"
            }
            """;
        var module = await WriteFenceModule(f, hooks);
        var extra = "export C1609_RETIREMENT_FILE=" + VolumeRetirementFixture.Quote(module) + "\n";
        var stage = withdraw ? "ready-published" : "control";
        var preview = await f.Preview(proof, extra: extra + "age_at=" + stage);
        preview.Output.ShouldContain("C2927_AGED " + stage);
        preview.Exit.ShouldBe(0, VolumeRetirementFixture.Truncate(preview.Output));
        preview.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        f.RenewalRequests.ShouldBe(1, "keep the graph and audited object list");
        f.ControlRequests.ShouldBe(2);
        var controls = (await File.ReadAllLinesAsync(Path.Combine(f.Root, "coordinator.log"), cancellationToken))
            .Where(line => line.StartsWith("C1609_CONTROL_REQUEST ", StringComparison.Ordinal))
            .Select(line => line.Split(' ')).ToArray();
        controls.Length.ShouldBe(2);
        controls[1][1].ShouldNotBe(controls[0][1], "fresh nonce");
        controls[1][2..].ShouldBe(controls[0][2..], "same purpose, proof and objects");

        var applyProof = await f.WriteProof();
        applyProof.Exit.ShouldBe(0, applyProof.Output);
        var apply = await f.Apply(applyProof, extra + "age_at=effect");
        apply.Output.ShouldContain("C2927_AGED effect", customMessage: VolumeRetirementFixture.Truncate(apply.Output));
        var receipt = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(f.Host!), cancellationToken))!;
        if (withdraw)
        {
            apply.Exit.ShouldBe(2, apply.Output);
            apply.Output.ShouldContain("RecycleGitAuditUnknown");
            f.Host!.Removed.ShouldBeEmpty();
            receipt["state"]!.GetValue<string>().ShouldBe("PartialRefused");
            receipt["intents"]!.AsArray().Single()!["result"]!.GetValue<string>().ShouldBe("pending");
            (receipt["effects"]?.AsArray().Count ?? 0).ShouldBe(0);
            File.ReadAllLines(Path.Combine(f.Root, "live-controls.jsonl")).Last().ShouldContain("\"success\":false");
        }
        else
        {
            apply.Exit.ShouldBe(0, VolumeRetirementFixture.Truncate(apply.Output));
            f.Host!.Removed.Length.ShouldBe(4);
            receipt["state"]!.GetValue<string>().ShouldBe("Completed");
            receipt["intents"]!.AsArray().Count.ShouldBe(4);
        }
        f.ControlRequests.ShouldBe(f.RenewalRequests + 2, "one new live check per expired observation");
    }

    [Test]
    [Arguments("unchanged")]
    [Arguments("deleted")]
    [Arguments("force-pushed")]
    public async Task C2927_Every_slow_observation_continues_until_origin_moves(string change)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        // Each binding observation is 16s old on a fake clock. Nothing waits.
        // An unchanged origin still publishes and removes. A branch deleted or
        // force-pushed after the question is refused, and nothing is removed.
        const string hooks = """
            eval "$(declare -f c1609_recheck_origin_bindings | sed '1s/c1609_recheck_origin_bindings/c2927_original_recheck/')"
            c1609_recheck_origin_bindings() {
                c2927_original_recheck "$@" || return 1
                local now
                now="$(c1609_monotonic_ms)" || return 1
                C1609_CONTROL_STARTED=$((now-16000))
            }
            """;
        var module = await WriteFenceModule(f, hooks);
        var extra = "export C1609_RETIREMENT_FILE=" + VolumeRetirementFixture.Quote(module) + "\n";
        var preview = await f.Preview(proof, extra);
        preview.Exit.ShouldBe(0, VolumeRetirementFixture.Truncate(preview.Output));
        preview.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        preview.Output.ShouldNotContain("proof-stale");
        var applyProof = await f.WriteProof();
        applyProof.Exit.ShouldBe(0, applyProof.Output);
        Func<Task>? afterQuestion = change switch
        {
            "deleted" => () => f.Git(f.Bare, "update-ref", "-d", "refs/heads/main"),
            "force-pushed" => ForcePushMain,
            _ => null,
        };
        var apply = await f.Apply(applyProof, extra, afterQuestion);
        if (change == "unchanged")
        {
            apply.Exit.ShouldBe(0, VolumeRetirementFixture.Truncate(apply.Output));
            apply.Output.ShouldNotContain("proof-stale");
            f.Host!.Removed.Length.ShouldBe(4);
            JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(f.Host)))!["state"]!.GetValue<string>().ShouldBe("Completed");
            return;
        }

        apply.Exit.ShouldBe(2, apply.Output);
        apply.Output.ShouldContain("RecycleGitAuditUnknown");
        f.Host!.Removed.ShouldBeEmpty();

        Task ForcePushMain() => ForcePush(f);
        static async Task ForcePush(VolumeRetirementPublicationFixture fixture)
        {
            var tree = await fixture.Git(fixture.Bare, "rev-parse", "HEAD^{tree}");
            var created = await fixture.Run("git", ["-C", fixture.Bare, "commit-tree", tree], input: "forced\n");
            created.Exit.ShouldBe(0, created.Output);
            await fixture.Git(fixture.Bare, "update-ref", "refs/heads/main", created.Output.Trim());
        }
    }

    // Debug 2b159393: the native final control on one repository (repos/antiphon) measured
    // 5,070 and 5,050 ms. One 1.5 s origin query plus scheduling, transport and host
    // persistence brings the host guard sample to about 5,170 ms.
    private const int OneRepositoryControlMs = 5_170;

    [Test]
    [Timeout(100_000)] // CARD-1955 provisional: one preview with a 5.2 s control, same body shape as the fence witnesses above.
    public async Task One_repository_measured_control_fits_the_host_fence()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof(); proof.Exit.ShouldBe(0, proof.Output);
        var (run, observed) = await PreviewAgedControl(f, proof, OneRepositoryControlMs);
        var root = Path.Combine(f.Root, "server/retirement", VolumeRetirementFixture.Operation);
        var diagnostics = Path.Combine(root, "publication-diagnostics.jsonl");
        var recorded = File.Exists(diagnostics) ? await File.ReadAllTextAsync(diagnostics) : "";
        f.ControlRequests.ShouldBe(1);
        (await File.ReadAllTextAsync(Path.Combine(f.Root, "coordinator.log"))).ShouldContain("C1609_CONTROL_REQUEST ",
            customMessage: "the real live check answered the single control request");
        observed.ShouldBeGreaterThanOrEqualTo(OneRepositoryControlMs);
        run.Exit.ShouldBe(0, "a measured one-repository control of " + observed + " ms must fit the host fence; diagnostics=" +
            recorded + " " + VolumeRetirementFixture.Truncate(run.Output));
        run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        recorded.ShouldBeEmpty("an admitted control records no fence refusal");
        (await File.ReadAllTextAsync(Path.Combine(root, "proof.md"))).ShouldContain("state: Ready");
    }

    [Test]
    [Timeout(100_000)] // CARD-1955 provisional: the admitted witness body plus about 11 s of aging.
    public async Task Control_observation_older_than_the_host_fence_refuses()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof(); proof.Exit.ShouldBe(0, proof.Output);
        // The same one-repository control, then the observation ages 11,250 ms more after the reply.
        var (run, observed) = await PreviewAgedControl(f, proof, 15_820);
        observed.ShouldBeGreaterThan(11_000);
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain("reason=proof-stale");
        run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        f.ControlRequests.ShouldBe(2, "both live checks succeeded but both observations expired");
        var root = Path.Combine(f.Root, "server/retirement", VolumeRetirementFixture.Operation);
        File.Exists(Path.Combine(root, "receipt.json")).ShouldBeFalse("a refused control never installs Ready");
        var diagnostic = File.ReadAllLines(Path.Combine(root, "publication-diagnostics.jsonl"))
            .Select(line => JsonNode.Parse(line)!).Last(row => row["stage"]!.GetValue<string>() == "control");
        diagnostic["elapsedMs"]!.GetValue<long>().ShouldBeGreaterThanOrEqualTo(15_820);
        run.Output.ShouldMatch(@"DIAGNOSIS=RecycleGitAuditUnknown reason=proof-stale took " +
            diagnostic["elapsedMs"]!.GetValue<long>() + @" of 11000 ms, load [0-9]+\.[0-9]+");
        diagnostic["limitMs"]!.GetValue<int>().ShouldBe(11_000);
        f.Host!.Removed.ShouldBeEmpty();
    }

    // The 5,170 ms sample already includes one 1.5 s origin query. Advance the monotonic
    // clock the fence reads so the first control observation is ageMs old, without sleeping.
    // A later control step backdates the binding clock by the same age so the renewal matches.
    private static async Task<((int Exit, string Output) Run, long Observed)> PreviewAgedControl(
        VolumeRetirementPublicationFixture f, VolumeRetirementPublicationFixture.Proof proof, int ageMs)
    {
        var trace = Path.Combine(f.Root, "control-age.trace");
        var hooks = $$"""
            eval "$(declare -f c1609_monotonic_ms | sed '1s/c1609_monotonic_ms/c1955_real_monotonic_ms/')"
            C1955_MONO_OFFSET=0
            c1609_monotonic_ms() {
                local value
                value="$(c1955_real_monotonic_ms)" || return 1
                printf '%s\n' "$((value + C1955_MONO_OFFSET))"
            }
            eval "$(declare -f c1609_window_step | sed '1s/c1609_window_step/c1955_original_step/')"
            C1955_CONTROL_AGED=0
            c1609_window_step() {
                local now started have
                if [ "$1" = control ] && [ "$C1955_CONTROL_AGED" = 0 ]; then
                    C1955_CONTROL_AGED=1
                    now="$(c1955_real_monotonic_ms)" || return 1
                    started=$((C1609_CONTROL_STARTED - C1955_MONO_OFFSET))
                    have=$((now - started))
                    if [ "$have" -lt {{ageMs}} ]; then
                        C1955_MONO_OFFSET=$((C1955_MONO_OFFSET + {{ageMs}} - have))
                    fi
                    now="$(c1609_monotonic_ms)" || return 1
                    printf '%s\n' "$((now - C1609_CONTROL_STARTED))" > {{VolumeRetirementFixture.Quote(trace)}}
                elif [ "$1" = control ]; then
                    C1609_CONTROL_STARTED=$((C1609_CONTROL_STARTED-{{ageMs}}))
                fi
                c1955_original_step "$@"
            }
            """;
        var module = await WriteFenceModule(f, hooks);
        var run = await f.Preview(proof, extra: "export C1609_RETIREMENT_FILE=" + VolumeRetirementFixture.Quote(module));
        File.Exists(trace).ShouldBeTrue("the control guard was reached; " + VolumeRetirementFixture.Truncate(run.Output));
        return (run, long.Parse((await File.ReadAllTextAsync(trace)).Trim()));
    }

    [Test, Timeout(120_000)]
    public async Task Sigkill_apply_resumes_through_public_entry()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var preserved = fixture.Docker["volumes"]!.AsObject()
            .Where(pair => !pair.Key.StartsWith("antiphon-runner-temp_", StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key, pair => pair.Value!.DeepClone());
        await KillApplyingShell(fixture);
        var receiptBytes = await File.ReadAllBytesAsync(ReceiptPath(fixture));
        var lifecycleBytes = await File.ReadAllBytesAsync(LifecyclePath(fixture));
        var ordinary = await fixture.Run("retire-temp-runner");
        ordinary.Exit.ShouldBe(2, ordinary.Output);
        (await File.ReadAllBytesAsync(ReceiptPath(fixture))).ShouldBe(receiptBytes);
        (await File.ReadAllBytesAsync(LifecyclePath(fixture))).ShouldBe(lifecycleBytes);
        var resumed = await fixture.Run("retire-temp-runner", "C1008_RESUME=1");
        resumed.Exit.ShouldBe(0, "same-operation SIGKILL resume through c1008_recycle: " + resumed.Output);
        ordinary.Output.ShouldContain("reason=lifecycle-active recovery=-Close");
        fixture.Removed.ShouldBe(new[] { "antiphon-runner-temp_runner-state", "antiphon-runner-temp_dind-data",
            "antiphon-runner-temp_runner-tmp", "antiphon-runner-temp_work" });
        var receipt = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(fixture)))!;
        receipt["state"]!.GetValue<string>().ShouldBe("Completed");
        receipt["effects"]!.AsArray().Single(row => row!["name"]!.GetValue<string>() == "antiphon-runner-temp_runner-state")!
            ["result"]!.GetValue<string>().ShouldBe("removed-observed");
        fixture.ReloadDocker();
        foreach (var (name, before) in preserved)
            JsonNode.DeepEquals(fixture.Docker["volumes"]![name], before).ShouldBeTrue("preserved volume " + name);
    }

    [Test, Timeout(120_000)]
    public async Task Sigkill_legacy_apply_resumes_from_its_bound_admission()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await KillApplyingShell(fixture);
        await EditLifecycle(fixture, "del(.phase) | .schema=1");
        var resumed = await fixture.Run("retire-temp-runner", "C1008_RESUME=1");
        resumed.Exit.ShouldBe(0, "legacy Apply lifecycle has a durable phase-bound admission: " + resumed.Output);
        fixture.Removed.Length.ShouldBe(4);
        JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(fixture)))!["state"]!.GetValue<string>().ShouldBe("Completed");
    }

    [Test, Timeout(120_000)]
    public async Task Resume_refuses_an_unconsumed_ready_receipt()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        await EditLifecycle(fixture, ".active=true");
        await AssertResumeRefused(fixture);
    }

    [Test, Timeout(120_000)]
    public async Task Resume_refuses_a_preview_lifecycle_even_with_a_consumed_receipt()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        await EditLifecycle(fixture, ".active=true");
        // Consumption alone cannot turn an unfinished Preview into an Apply.
        var file = ReceiptPath(fixture);
        var edit = await VolumeRetirementFixture.Bash("jq -cS '.state=\"Applying\" | .consumed=true | .owner=null' " +
            VolumeRetirementFixture.Quote(file) + " > " + VolumeRetirementFixture.Quote(file + ".next") +
            " && chmod 0600 " + VolumeRetirementFixture.Quote(file + ".next") + " && mv -T " +
            VolumeRetirementFixture.Quote(file + ".next") + " " + VolumeRetirementFixture.Quote(file));
        edit.Exit.ShouldBe(0, edit.Output);
        await AssertResumeRefused(fixture);
    }

    [Test, Timeout(120_000)]
    public async Task Resume_refuses_a_live_apply_owner()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await KillApplyingShell(fixture);
        var pid = Environment.ProcessId;
        var stat = await File.ReadAllTextAsync("/proc/" + pid + "/stat");
        var ticks = stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[19];
        await EditLifecycle(fixture, ".owner={pid:" + pid + ",startTicks:\"" + ticks + "\"}");
        await AssertResumeRefused(fixture);
    }

    [Test, Timeout(120_000)]
    public async Task Resume_refuses_a_different_operation_lifecycle()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await KillApplyingShell(fixture);
        await EditLifecycle(fixture, ".operationId=\"c100800000000000000000000000000000099\"");
        await AssertResumeRefused(fixture);
    }

    [Test, Timeout(120_000)]
    public async Task Missing_lifecycle_has_a_distinct_refusal()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        File.Move(LifecyclePath(fixture), LifecyclePath(fixture) + ".saved");
        var direct = await CheckPreview(fixture);
        direct.Exit.ShouldNotBe(0, direct.Output);
        direct.Output.ShouldContain("reason=lifecycle-missing");
        var resume = await fixture.Run("retire-temp-runner", "C1008_RESUME=1");
        resume.Exit.ShouldBe(2, resume.Output);
        resume.Output.ShouldContain("reason=lifecycle-missing");
        File.Exists(LifecyclePath(fixture)).ShouldBeFalse("missing custody cannot be silently recreated for Resume");
        fixture.Removed.ShouldBeEmpty();
    }

    private static string LifecyclePath(C1008HostFixture fixture) =>
        Path.Combine(Path.GetDirectoryName(ReceiptPath(fixture))!, "lifecycle.json");

    private static async Task EditLifecycle(C1008HostFixture fixture, string expression)
    {
        var file = VolumeRetirementFixture.Quote(LifecyclePath(fixture));
        var next = VolumeRetirementFixture.Quote(LifecyclePath(fixture) + ".next");
        var result = await VolumeRetirementFixture.Bash("jq -cS " + VolumeRetirementFixture.Quote(expression) +
            " " + file + " > " + next + " && chmod 0600 " + next + " && mv -T " + next + " " + file);
        result.Exit.ShouldBe(0, result.Output);
    }

    private static async Task KillApplyingShell(C1008HostFixture fixture)
    {
        await VolumeRetirementFixture.ReadyPreview(fixture);
        // The production shell owns this exact PID. The cut follows the first
        // entry-point removal, before its durable result is acknowledged.
        var killed = await fixture.Run("retire-temp-runner", """
            c1609_load_retirement
            c1609_target_result() { kill -KILL "$$"; }
            """);
        killed.Exit.ShouldBe(137, "owned applying shell was SIGKILLed: " + killed.Output);
        fixture.Removed.ShouldBe(new[] { "antiphon-runner-temp_runner-state" });
        var receipt = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(fixture)))!;
        receipt["state"]!.GetValue<string>().ShouldBe("Applying");
        receipt["consumed"]!.GetValue<bool>().ShouldBeTrue();
        receipt["intents"]![0]!["result"]!.GetValue<string>().ShouldBe("pending");
        JsonNode.Parse(await File.ReadAllTextAsync(LifecyclePath(fixture)))!["active"]!.GetValue<bool>().ShouldBeTrue();
        fixture.ReloadDocker();
    }

    private static async Task AssertResumeRefused(C1008HostFixture fixture)
    {
        var receipt = await File.ReadAllBytesAsync(ReceiptPath(fixture));
        var lifecycle = await File.ReadAllBytesAsync(LifecyclePath(fixture));
        var removed = fixture.Removed;
        var result = await fixture.Run("retire-temp-runner", "C1008_RESUME=1");
        result.Exit.ShouldBe(2, result.Output);
        (await File.ReadAllBytesAsync(ReceiptPath(fixture))).ShouldBe(receipt, "refusal preserves the receipt");
        (await File.ReadAllBytesAsync(LifecyclePath(fixture))).ShouldBe(lifecycle, "refusal preserves lifecycle custody");
        fixture.Removed.ShouldBe(removed, "refusal cannot delete another volume");
    }

    private static async Task<string> WriteFenceModule(VolumeRetirementPublicationFixture f, string hooks)
    {
        var module = Path.Combine(f.Root, "fence-module.sh");
        await File.WriteAllTextAsync(module,
            await File.ReadAllTextAsync(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh")) + "\n" + hooks + "\n");
        return module;
    }

    private static async Task WaitForBarrier(string path, Task<(int Exit, string Output)> run)
    {
        var deadline = System.Diagnostics.Stopwatch.StartNew();
        while (!File.Exists(path) && !run.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20);
        File.Exists(path).ShouldBeTrue("J7 real flock barrier: " + Path.GetFileName(path) +
            (run.IsCompleted ? "; " + (await run).Output : "; child still waiting"));
    }

    [Test]
    public async Task C2614_Refused_gate_preserves_intents()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        const string prefix = "antiphon-runner-temp_";
        const string state = prefix + "runner-state";
        const string dind = prefix + "dind-data";
        const string diagnosis = "RecycleGitAuditUnknown reason=proof-stale";
        string[] targets = [state, dind, prefix + "runner-tmp", prefix + "work"];
        using var fixture = new C1008HostFixture(main: false);
        var volumes = fixture.Docker["volumes"]!.DeepClone().AsObject();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var calls = 0;
        void Record(string entry)
        {
            int count = fixture.Trace.Length;
            Console.WriteLine($"C2614 entry={entry} dockerCalls={count - calls} elapsedMs={timer.ElapsedMilliseconds}");
            calls = count;
            timer.Restart();
        }

        await VolumeRetirementFixture.ReadyPreview(fixture);
        Record("preview");
        var root = Path.GetDirectoryName(ReceiptPath(fixture))!;
        var ready = await File.ReadAllTextAsync(ReceiptPath(fixture));
        var priorPhase = JsonNode.Parse(ready)!["phaseNonce"]!.GetValue<string>();
        var immutable = Path.Combine(root, $"preview-{priorPhase}.json");
        await CheckRetirementClocks(fixture);
        Record("clocks");

        foreach (var resume in new[] { false, true })
        {
            fixture.ReloadDocker();
            string[] purposes = resume ? ["apply", state, dind] : ["apply", state];
            string[] removed = resume ? [state] : [];
            var requests = new List<string[]>();
            var proofs = 0;
            Task<string?> Reply(string line)
            {
                if (line.StartsWith("C1609_PROOF_REQUEST ", StringComparison.Ordinal))
                {
                    proofs++;
                    return Task.FromResult<string?>("C1609_REFUSED");
                }
                if (!line.StartsWith("C1609_CONTROL_REQUEST ", StringComparison.Ordinal)) return Task.FromResult<string?>(null);
                var fields = line.Split(' ');
                requests.Add(fields);
                var accept = fields.Length == 5 && requests.Count < purposes.Length && fields[2] == purposes[requests.Count - 1];
                return Task.FromResult<string?>(accept ? "C1609_CONTROL_RESPONSE " + string.Join(" ", fields.Skip(1)) : "C1609_REFUSED");
            }

            var extra = "C1609_EXCHANGE=1\n";
            if (resume)
            {
                extra += """
                    C1008_RESUME=1
                    c1609_load_retirement
                    eval "$(declare -f c1609_effect_publication_fresh | sed '1s/c1609_effect_publication_fresh/c2614_fresh/')"
                    c1609_effect_publication_fresh() {
                        if [ "$#" = 0 ]; then
                            jq -r --slurpfile docker "$C1008_FIXTURE_ROOT/docker.json" '
                              .intents[] | .name as $target | [$target, .result, ($docker[0].volumes[$target] != null)] | @tsv
                            ' "$(c1609_retirement_root)/receipt.json" >> "$C1008_FIXTURE_ROOT/fence"
                        fi
                        c2614_fresh "$@"
                    }
                    """;
            }
            var run = await fixture.Run("retire-temp-runner", extra, control: Reply);
            Record(resume ? "resume" : "apply");
            var receipt = JsonNode.Parse(await File.ReadAllTextAsync(ReceiptPath(fixture)))!;
            var label = resume ? "later intent" : "first intent";
            foreach (var ledger in new[] { "intents", "effects" })
            {
                var rows = receipt[ledger]?.AsArray() ?? new JsonArray();
                rows.Select(row => row!["name"]!.GetValue<string>()).ShouldBe(removed, label + " " + ledger + " " + run.Output);
                foreach (var row in rows) row!["result"]!.GetValue<string>().ShouldBe("removed", label);
            }
            fixture.Removed.ShouldBe(removed, label);
            fixture.Trace.Where(args => args is ["volume", "rm", ..]).Select(args => args[^1]).ShouldBe(removed, label);
            if (resume)
            {
                var path = Path.Combine(fixture.Root, "fence");
                var observations = File.Exists(path) ? await File.ReadAllLinesAsync(path) : Array.Empty<string>();
                observations.ShouldBe(new[] { state + "\tpending\ttrue" }, "pre-remove fence");
                volumes.Remove(state);
            }

            run.Exit.ShouldBe(2, run.Output);
            proofs.ShouldBe(0);
            requests.Select(r => r[2]).ShouldBe(purposes, run.Output);
            var result = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Root, "evidence", "retire-temp-runner", "c590-result.json")))!;
            result["accepted"]!.GetValue<bool>().ShouldBeFalse();
            result["exit"]!.GetValue<int>().ShouldBe(2);
            result["diagnosis"]!.GetValue<string>().ShouldBe(diagnosis);
            receipt["operationId"]!.GetValue<string>().ShouldBe(VolumeRetirementFixture.Operation);
            receipt["consumed"]!.GetValue<bool>().ShouldBeTrue();
            receipt["state"]!.GetValue<string>().ShouldBe(resume ? "PartialRefused" : "Refused");
            (await File.ReadAllTextAsync(immutable)).ShouldBe(ready);
            var journal = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(fixture.Root, "server", "recycle",
                VolumeRetirementFixture.Operation + ".json")))!;
            journal["operationId"]!.GetValue<string>().ShouldBe(VolumeRetirementFixture.Operation);
            journal["diagnosis"]!.GetValue<string>().ShouldBe(diagnosis);
            journal["outcome"]!.GetValue<string>().ShouldBe(resume ? "partial" : "refused");
            journal["volumes"]!.AsObject().Count.ShouldBe(4);
            foreach (var target in targets)
                journal["volumes"]![target]!["outcome"]!.GetValue<string>().ShouldBe(removed.Contains(target) ? "removed" : "pending");
            var persisted = JsonNode.Parse(await File.ReadAllTextAsync(fixture.StatePath))!;
            JsonNode.DeepEquals(persisted["volumes"], volumes).ShouldBeTrue("surviving volume identities");

            var phase = JsonNode.Parse(await File.ReadAllTextAsync(LifecyclePath(fixture)))!["nonce"]!.GetValue<string>();
            phase.ShouldNotBe(priorPhase);
            priorPhase = phase;
            var accepted = Directory.GetFiles(root, "control-*.json").Select(file => JsonNode.Parse(File.ReadAllText(file))!)
                .Where(row => row["phaseNonce"]!.GetValue<string>() == phase).ToArray();
            accepted.Length.ShouldBe(purposes.Length - 1);
            foreach (var request in requests)
            {
                request.Length.ShouldBe(5);
                request[3].ShouldBe("none");
                request[4].ShouldBe(Antiphon.Nightly.C1609HostProof.Sha256(""));
                var file = Path.Combine(root, $"control-{request[1]}.json");
                if (request[2] == purposes[^1])
                {
                    File.Exists(file).ShouldBeFalse("no accepted record for refused control");
                    continue;
                }
                var row = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
                row["phaseNonce"]!.GetValue<string>().ShouldBe(phase);
                row["exchangeNonce"]!.GetValue<string>().ShouldBe(request[1]);
                row["purpose"]!.GetValue<string>().ShouldBe(request[2]);
                row["proofDigest"]!.GetValue<string>().ShouldBe(request[3]);
                row["objectsDigest"]!.GetValue<string>().ShouldBe(request[4]);
            }
        }
    }

    private static async Task CheckRetirementClocks(C1008HostFixture fixture)
    {
        // Consume a copy. The live fixture keeps the original Ready bytes for Apply.
        var check = await CheckPreview(fixture, """
            umask 077
            original="$root"
            SERVER2_ROOT="$C1008_FIXTURE_ROOT/clock-server"
            root="$(c1609_retirement_root)"
            mkdir -p "$root"
            nonce="$(jq -r .phaseNonce "$file")"
            cp "$file" "$original/lifecycle.json" "$original/preview-$nonce.json" "$root/"
            file="$root/receipt.json"
            stamp="$(date -u -d "$(jq -r .readyAt "$file")" +%s)"
            date() {
                if [ "$*" = '-u +%s' ]; then printf '%s\n' "$epoch"; else command date "$@"; fi
            }
            epoch=$((stamp+901))
            status=0
            c1609_require_ready_preview || status=$?
            printf 'ready901=%s\n' "$status"
            cmp "$file" "$original/receipt.json"
            (
                CASE_DIR="$SERVER2_ROOT/case"
                C1008_HOST_PROOF="$SERVER2_ROOT/proof"
                mkdir "$CASE_DIR" "$C1008_HOST_PROOF"
                C1609_PROOF_NONCE="$(printf '%032d' 1)"
                C1609_PROOF_INVENTORY="$(printf '%064d' 2)"
                printf '%s\n' 'c1008-host-proof 2' "operation $C1008_OPERATION" "origin $C1609_PROOF_INVENTORY" \
                    'repo repos/1' "created $stamp" "nonce $C1609_PROOF_NONCE" "inventory $C1609_PROOF_INVENTORY" \
                    "bundle $C1609_PROOF_INVENTORY" "advertisement $C1609_PROOF_INVENTORY" 'count 1' "completed $stamp" \
                    > "$C1008_HOST_PROOF/$(printf '%064d' 3)"
                for age in -61 -60 900 901; do
                    epoch=$((stamp+age))
                    status=0
                    c1609_publication_fresh || status=$?
                    printf 'proof%s=%s\n' "$age" "$status"
                done
                C1609_CONTROL_STARTED=500
                c1609_monotonic_ms() { printf '%s\n' "$tick"; }
                for age in 11000 11001; do
                    tick=$((C1609_CONTROL_STARTED+age))
                    status=0
                    c1609_effect_publication_fresh || status=$?
                    printf 'effect%s=%s\n' "$age" "$status"
                done
            )
            epoch=$((stamp+900))
            """);
        var lines = check.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.ShouldContain("ready901=1", "ready age " + check.Output);
        lines.Where(line => line.StartsWith("proof", StringComparison.Ordinal))
            .ShouldBe(new[] { "proof-61=1", "proof-60=0", "proof900=0", "proof901=1" }, "proof age " + check.Output);
        lines.Where(line => line.StartsWith("effect", StringComparison.Ordinal))
            .ShouldBe(new[] { "effect11000=0", "effect11001=1" }, "effect age " + check.Output);
        check.Exit.ShouldBe(0, "ready age " + check.Output);
        var root = Path.Combine(fixture.Root, "clock-server");
        var copy = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "retirement", VolumeRetirementFixture.Operation, "receipt.json")))!;
        copy["consumed"]!.GetValue<bool>().ShouldBeTrue("ready age");
        var diagnostic = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(root, "case", "c1609-publication-diagnostic.json")))!;
        diagnostic["stage"]!.GetValue<string>().ShouldBe("effect");
        diagnostic["elapsedMs"]!.GetValue<int>().ShouldBe(11001);
        diagnostic["limitMs"]!.GetValue<int>().ShouldBe(11000);
    }

    private static async Task<(int Exit, string Output)> CheckPreview(C1008HostFixture fixture, string mutation = "")
    {
        return await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            C1008_FIXTURE_ROOT={{VolumeRetirementFixture.Quote(fixture.Root)}}; export C1008_FIXTURE_ROOT
            SERVER2_ROOT="$C1008_FIXTURE_ROOT/server"
            C1008_OPERATION={{VolumeRetirementFixture.Operation}}
            C1008_PROJECT=antiphon-runner-temp
            C1008_RETIRED_AT=2026-10-03T09:30:00Z
            C1008_TARGETS=(antiphon-runner-temp_work antiphon-runner-temp_runner-tmp antiphon-runner-temp_dind-data antiphon-runner-temp_runner-state)
            CASE_DIR="$C1008_FIXTURE_ROOT/evidence/retire-temp-runner"
            docker() { bash {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures/c1008-fake-docker.sh"))}} "$@"; }
            sudo() { [ "$1" = -n ] && shift; "$@"; }
            c1008_volume() { docker volume inspect "$1" | jq -c '.[0]'; }
            source {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh"))}}
            root="$SERVER2_ROOT/retirement/$C1008_OPERATION"; file="$root/receipt.json"
            {{mutation}}
            c1609_require_ready_preview
            """);
    }

    private static async Task<(int Exit, string Output)> BeginPhase(C1008HostFixture fixture)
    {
        return await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            C1008_FIXTURE_ROOT={{VolumeRetirementFixture.Quote(fixture.Root)}}; export C1008_FIXTURE_ROOT
            SERVER2_ROOT="$C1008_FIXTURE_ROOT/server"
            C1008_OPERATION={{VolumeRetirementFixture.Operation}}
            C1008_PROJECT=antiphon-runner-temp
            C1008_RETIRED_AT=2026-10-03T09:30:00Z
            C1008_TARGETS=(antiphon-runner-temp_work antiphon-runner-temp_runner-tmp antiphon-runner-temp_dind-data antiphon-runner-temp_runner-state)
            CASE_DIR="$C1008_FIXTURE_ROOT/evidence/retire-temp-runner"
            docker() { bash {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/fixtures/c1008-fake-docker.sh"))}} "$@"; }
            sudo() { [ "$1" = -n ] && shift; "$@"; }
            c1008_volume() { docker volume inspect "$1" | jq -c '.[0]'; }
            source {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh"))}}
            c1609_phase_begin
            """);
    }

    [Test]
    [Arguments(0)]
    [Arguments(11500)]
    public async Task C2783_Ready_reports_binding_exchange_and_publication_time(int extraHeads)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var f = await VolumeRetirementPublicationFixture.Create(preview: true);
        var proof = await f.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        var packed = Path.Combine(f.Root, "fleet");
        await File.WriteAllLinesAsync(packed, Enumerable.Range(0, extraHeads).Select(i => $"{f.A} refs/heads/task-{i:D5}"));
        var run = await f.Preview(proof, beforeControl: () =>
        {
            if (extraHeads > 0) File.Move(packed, Path.Combine(f.Bare, "packed-refs"));
            return Task.CompletedTask;
        });
        run.Exit.ShouldBe(0, VolumeRetirementFixture.Truncate(run.Output));
        Console.WriteLine($"C2783 extraHeads={extraHeads} load={File.ReadAllText("/proc/loadavg").Split(' ')[0]} live=" +
            File.ReadAllText(Path.Combine(f.Root, "live-controls.jsonl")));
        var log = Path.Combine(f.Root, "evidence/retire-temp-runner/c1609-window.log");
        File.Exists(log).ShouldBeTrue("the host must report successful window steps too");
        var times = await File.ReadAllLinesAsync(log);
        foreach (var line in times) Console.WriteLine(line);
        times.Select(l => l.Split(' ')[2]).ShouldBe(["step=bindings", "step=exchange", "step=control", "step=ready-published"]);
        foreach (var line in times) line.ShouldMatch(@"^C1609_WINDOW nonce=[0-9a-f]{32} step=[a-z-]+ ms=[0-9]+ elapsed=[0-9]+ load=[0-9.]+$");
    }
}
