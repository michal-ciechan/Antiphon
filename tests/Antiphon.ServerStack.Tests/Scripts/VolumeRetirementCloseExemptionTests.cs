using System.Diagnostics;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// Close must skip the same receipt-less never-Ready previews the clearable
// check already skips, and must still refuse a preview that published Ready,
// still has a live owner, or already has a close appendix.
[Timeout(120_000)]
[Category("Unit")]
[NativeLinuxOnly("Close exemption runs the Linux retirement shell, /proc start ticks, and a fake ssh")]
public sealed class VolumeRetirementCloseExemptionTests
{
    private const string Shell = """
        set -euo pipefail
        umask 077
        root="$(mktemp -d)"
        root="$(readlink -e -- "$root")"
        trap 'rm -rf -- "$root"' EXIT
        export SERVER2_ROOT="$root/server"
        export C1008_OPERATION=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
        export C1008_PROJECT=antiphon-runner-temp
        export C1609_CLOSE_TOOLING_DIGEST=0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef
        # shellcheck disable=SC1090
        source "$RETIREMENT"
        c1008_volume() { printf 'null\n'; }
        docker() {
            case "$1" in
                info) printf 'fixture-daemon\n' ;;
                ps) ;;
                *) return 1 ;;
            esac
        }
        targets='["antiphon-runner-temp_dind-data","antiphon-runner-temp_runner-state","antiphon-runner-temp_runner-tmp","antiphon-runner-temp_work"]'
        op="$SERVER2_ROOT/retirement/$C1008_OPERATION"
        mkdir -p -- "$op"
        base="$(jq -cn --arg op "$C1008_OPERATION" --argjson targets "$targets" '{
          schema:2,policyVersion:1,operationId:$op,project:"antiphon-runner-temp",mode:"scripted",
          daemon:"fixture-daemon",image:("sha256:"+("a"*64)),inventoryDigest:("b"*64),
          phaseNonce:("a"*32),readyAt:"2026-10-31T00:00:00Z",retiredAt:"2026-10-30T00:00:00Z",
          targets:$targets,fingerprints:($targets|map({key:.,value:null})|from_entries)}')"
        jq -ncS --argjson base "$base" '$base+{state:"Ready",consumed:false}' \
            > "$op/preview-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.json"
        jq -ncS --argjson base "$base" --argjson targets "$targets" '
          $base+{state:"PartialRefused",consumed:true,owner:null,
            intents:($targets[0:3]|map({intent:"remove",name:.,result:"removed"})),
            effects:($targets[0:3]|map({name:.,result:"removed"}))}' > "$op/receipt.json"
        jq -ncS --arg op "$C1008_OPERATION" '{
          schema:1,active:false,children:[],complete:true,daemon:"fixture-daemon",
          nonce:("c"*32),operationId:$op,owner:{pid:99999999,startTicks:"0"},readyPublished:true}' \
            > "$op/lifecycle.json"
        receipt_before="$(sha256sum "$op/receipt.json" | cut -d" " -f1)"
        write_sibling() {
            local id="$1" published="$2" live="$3" pending="$4"
            local dir="$SERVER2_ROOT/retirement/$id" pid=99999999 ticks=0
            mkdir -p -- "$dir"
            if [ "$live" = 1 ]; then
                pid=$$
                ticks="$(awk '{ sub(/^.*\) /, ""); print $20 }' "/proc/$$/stat")"
            fi
            jq -ncS --arg op "$id" --argjson pid "$pid" --arg ticks "$ticks" --argjson published "$published" '{
              schema:1,active:false,children:[],complete:true,daemon:"fixture-daemon",
              nonce:("d"*32),operationId:$op,owner:{pid:$pid,startTicks:$ticks},readyPublished:$published}' \
                > "$dir/lifecycle.json"
            if [ "$pending" = 1 ]; then printf '{}\n' > "$dir/close-pending.json"; fi
            sha256sum "$dir/lifecycle.json" | cut -d" " -f1 > "$dir/lifecycle.sha"
        }
        write_sibling c1008bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb false 0 0
        case "$MODE" in
            exempt) write_sibling c1008cccccccccccccccccccccccccccccccc false 0 0 ;;
            ready) write_sibling c1008cccccccccccccccccccccccccccccccc true 0 0 ;;
            live) write_sibling c1008cccccccccccccccccccccccccccccccc false 1 0 ;;
            pending) write_sibling c1008cccccccccccccccccccccccccccccccc false 0 1 ;;
            *) printf 'bad mode\n' >&2; exit 9 ;;
        esac
        printf 'SETUP_OK=1\n'
        expected="$(sha256sum "$op/receipt.json" | cut -d" " -f1)"
        reason64="$(printf '%s' 'volumes already absent' | base64 -w0)"
        set +e
        c1609_close_host "$expected" operator operator-token "$reason64"
        code=$?
        set -e
        printf 'CLOSE_EXIT=%s\n' "$code"
        if [ -f "$op/closure.json" ]; then
            after="$(sha256sum "$op/receipt.json" | cut -d' ' -f1)"
            jq -er --arg before "$receipt_before" --arg after "$after" '
              ([.reconciliations[]|select(.result=="removed-observed")]|length) as $removed |
              ([.reconciliations[]|select(.result=="unattributed-absence")]|length) as $absent |
              select($before==$after) | "REMOVED_OBSERVED=\($removed)\nUNATTRIBUTED=\($absent)"' "$op/closure.json"
        else
            printf 'CLOSURE=absent\n'
        fi
        stable=1
        for id in c1008bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb c1008cccccccccccccccccccccccccccccccc; do
            dir="$SERVER2_ROOT/retirement/$id"
            [ "$(sha256sum "$dir/lifecycle.json" | cut -d" " -f1)" = "$(cat "$dir/lifecycle.sha")" ] || stable=0
            [ ! -e "$dir/receipt.json" ] && [ ! -L "$dir/receipt.json" ] || stable=0
            [ ! -e "$dir/closure.json" ] && [ ! -L "$dir/closure.json" ] || stable=0
            if [ "$MODE" = pending ] && [ "$id" = c1008cccccccccccccccccccccccccccccccc ]; then
                [ -f "$dir/close-pending.json" ] && [ ! -L "$dir/close-pending.json" ] || stable=0
            else
                [ ! -e "$dir/close-pending.json" ] && [ ! -L "$dir/close-pending.json" ] || stable=0
            fi
        done
        printf 'SIBLINGS_UNTOUCHED=%s\n' "$stable"
        """;

    private const string ClearableShell = """
        set -euo pipefail
        umask 077
        root="$(mktemp -d)"
        root="$(readlink -e -- "$root")"
        trap 'rm -rf -- "$root"' EXIT
        export SERVER2_ROOT="$root/server"
        C1609_RETIREMENT_FILE="$RETIREMENT"
        source <(sed -n '/^c1008_volume() {$/,/^}$/p; /^c1609_load_retirement() {$/,/^}$/p; /^c1609_temp_retirement_clearable() {$/,/^}$/p' "$REMOTE")
        docker() {
            case "$*" in
                'volume ls -q') ;;
                'volume inspect antiphon-runner-temp_'*) printf 'no such volume\n' >&2; return 1 ;;
                *) return 2 ;;
            esac
        }

        id=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
        if [ "$MODE" = bad-name ]; then id=unexpected-directory; fi
        op="$SERVER2_ROOT/retirement/$id"
        mkdir -p -- "$op"
        pid=$$
        ticks="$(awk '{sub(/^.*\) /, ""); print $20}' "/proc/$$/stat")"
        if [ "$MODE" != live ]; then ticks="$((ticks + 1))"; fi
        published=false
        if [ "$MODE" = ready ]; then published=true; fi
        jq -ncS --arg op "$id" --argjson pid "$pid" --arg ticks "$ticks" --argjson published "$published" '{
          schema:1,active:false,children:[],complete:true,daemon:"fixture-daemon",
          nonce:("a"*32),operationId:$op,owner:{pid:$pid,startTicks:$ticks},readyPublished:$published}' \
          > "$op/lifecycle.json"
        case "$MODE" in
            pending) printf '{}\n' > "$op/close-pending.json" ;;
            symlink)
                mv -- "$op/lifecycle.json" "$root/lifecycle.json"
                ln -s -- "$root/lifecycle.json" "$op/lifecycle.json" ;;
        esac
        [[ ! -e "$op/receipt.json" && ! -L "$op/receipt.json" ]]
        declare -F c1008_volume c1609_load_retirement c1609_temp_retirement_clearable >/dev/null
        printf 'RECEIPT_ABSENT=1\n'
        code=0
        c1609_temp_retirement_clearable || code=$?
        printf 'CLEARABLE_EXIT=%s REASON=%s\n' "$code" "${c1609_clear_reason:-}"
        """;

    // The reader is replaced after the retirement script is sourced. A disappeared
    // process is the first presence check succeeding and the read then failing.
    private const string OwnerLookShell = """
        set -euo pipefail
        umask 077
        root="$(mktemp -d)"
        root="$(readlink -e -- "$root")"
        trap 'rm -rf -- "$root"' EXIT
        export SERVER2_ROOT="$root/server"
        # shellcheck disable=SC1090
        source "$RETIREMENT"
        c1609_retirement_loaded=1
        present_calls=0
        read_calls=0
        c1609_proc_present() {
            present_calls=$((present_calls + 1))
            case "$MODE" in
                gone) [ "$present_calls" -eq 1 ]; return ;;
                live|read-error) return 0 ;;
                *) return 1 ;;
            esac
        }
        c1609_proc_read_start_ticks() {
            read_calls=$((read_calls + 1))
            case "$MODE" in
                live) printf '%s\n' 42; return 0 ;;
                *) return 1 ;;
            esac
        }
        # shellcheck disable=SC1090
        source <(sed -n '/^c1008_volume() {$/,/^}$/p; /^c1609_load_retirement() {$/,/^}$/p; /^c1609_temp_retirement_clearable() {$/,/^}$/p' "$REMOTE")
        c1008_volume() { printf 'null\n'; }
        id=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa
        op="$SERVER2_ROOT/retirement/$id"
        mkdir -p -- "$op"
        case "$MODE" in
            damaged)
                printf 'SECRET_JOURNAL_BODY\n' > "$op/lifecycle.json"
                ;;
            custody)
                jq -ncS --arg op "$id" '{
                  schema:1,active:false,children:[],complete:true,daemon:"fixture-daemon",
                  nonce:("a"*32),operationId:$op,owner:{pid:99999999,startTicks:"0"},readyPublished:false}' \
                  > "$op/lifecycle.json"
                chmod 0777 -- "$op"
                ;;
            *)
                jq -ncS --arg op "$id" '{
                  schema:1,active:false,children:[],complete:true,daemon:"fixture-daemon",
                  nonce:("a"*32),operationId:$op,owner:{pid:99999999,startTicks:"42"},readyPublished:false}' \
                  > "$op/lifecycle.json"
                ;;
        esac
        code=0
        c1609_temp_retirement_clearable || code=$?
        printf 'CLEARABLE_EXIT=%s REASON=%s PRESENT=%s READS=%s\n' "$code" "${c1609_clear_reason:-}" "$present_calls" "$read_calls"
        """;

    [Test]
    [Arguments("exempt", 0, null)]
    [Arguments("live", 1, "TempRetirementOwnerActive")]
    [Arguments("ready", 1, "TempRetirementJournalUnknown")]
    [Arguments("pending", 1, "TempRetirementJournalUnknown")]
    [Arguments("symlink", 1, "TempRetirementJournalUnknown")]
    [Arguments("bad-name", 1, "TempRetirementJournalUnknown")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Deploy_clearable_checks_receiptless_previews(string mode, int exit, string? refusal)
    {
        var run = await Run(ClearableShell, mode);
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain("RECEIPT_ABSENT=1");
        run.Output.ShouldContain($"CLEARABLE_EXIT={exit} ");
        if (refusal is not null)
            run.Output.ShouldContain($"REASON={refusal}");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Clearable_accepts_an_owner_that_disappears_between_the_proc_checks()
    {
        var run = await Run(OwnerLookShell, "gone");
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain("CLEARABLE_EXIT=0 ");
        run.Output.ShouldContain("PRESENT=");
        var present = PresentCalls(run.Output);
        present.ShouldBeGreaterThanOrEqualTo(2, run.Output);
        run.Output.ShouldNotContain("retirement-refusal ");
        run.Output.ShouldNotContain("SECRET_JOURNAL_BODY");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Clearable_refuses_a_living_owner_by_folder_and_condition()
    {
        var run = await Run(OwnerLookShell, "live");
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain("CLEARABLE_EXIT=1 ");
        run.Output.ShouldContain("REASON=TempRetirementOwnerActive");
        run.Output.ShouldContain("retirement-refusal folder=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa condition=TempRetirementOwnerActive");
        run.Output.ShouldNotContain("SECRET_JOURNAL_BODY");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Clearable_names_a_damaged_lifecycle()
    {
        var run = await Run(OwnerLookShell, "damaged");
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain("CLEARABLE_EXIT=1 ");
        run.Output.ShouldContain("retirement-refusal folder=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa condition=lifecycle-invalid");
        run.Output.ShouldNotContain("SECRET_JOURNAL_BODY");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Clearable_names_a_folder_with_the_wrong_owner()
    {
        var run = await Run(OwnerLookShell, "custody");
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain("CLEARABLE_EXIT=1 ");
        run.Output.ShouldContain("retirement-refusal folder=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa condition=journal-custody");
        run.Output.ShouldNotContain("SECRET_JOURNAL_BODY");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Clearable_refuses_when_the_proc_read_fails_and_the_process_remains()
    {
        var run = await Run(OwnerLookShell, "read-error");
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain("CLEARABLE_EXIT=1 ");
        run.Output.ShouldContain("retirement-refusal folder=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa condition=proc-read");
        run.Output.ShouldNotContain("SECRET_JOURNAL_BODY");
    }

    private static int PresentCalls(string output)
    {
        var marker = "PRESENT=";
        var at = output.LastIndexOf(marker, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, output);
        var tail = output[(at + marker.Length)..];
        var end = tail.IndexOf(' ');
        end.ShouldBeGreaterThan(0, output);
        return int.Parse(tail[..end], System.Globalization.CultureInfo.InvariantCulture);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Close_exempts_receiptless_never_ready_previews()
    {
        var run = await Run(Shell, "exempt");
        run.Exit.ShouldBe(0, run.Output);
        var output = run.Output;
        output.ShouldContain("SETUP_OK=1");
        output.ShouldContain("CLOSE_EXIT=0");
        output.ShouldContain("REMOVED_OBSERVED=3");
        output.ShouldContain("UNATTRIBUTED=1");
        output.ShouldContain("SIBLINGS_UNTOUCHED=1");
        output.ShouldNotContain("CLOSURE=absent");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Close_refuses_receiptless_preview_that_published_ready()
    {
        var run = await Run(Shell, "ready");
        run.Exit.ShouldBe(0, run.Output);
        var output = run.Output;
        output.ShouldContain("SETUP_OK=1");
        output.ShouldContain("CLOSE_EXIT=2");
        output.ShouldContain("CLOSURE=absent");
        output.ShouldContain("SIBLINGS_UNTOUCHED=1");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Close_refuses_receiptless_preview_with_live_owner()
    {
        var run = await Run(Shell, "live");
        run.Exit.ShouldBe(0, run.Output);
        var output = run.Output;
        output.ShouldContain("SETUP_OK=1");
        output.ShouldContain("CLOSE_EXIT=2");
        output.ShouldContain("CLOSURE=absent");
        output.ShouldContain("SIBLINGS_UNTOUCHED=1");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Close_refuses_receiptless_preview_with_close_pending()
    {
        var run = await Run(Shell, "pending");
        run.Exit.ShouldBe(0, run.Output);
        var output = run.Output;
        output.ShouldContain("SETUP_OK=1");
        output.ShouldContain("CLOSE_EXIT=2");
        output.ShouldContain("CLOSURE=absent");
        output.ShouldContain("SIBLINGS_UNTOUCHED=1");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Close_wrapper_surfaces_remote_refusal_token()
    {
        var daemon = await Transport([], ["TempRetirementCloseRefused: Daemon"], 2);
        daemon.Exit.ShouldBe(2, daemon.Output);
        daemon.Output.ShouldContain("TempRetirementCloseRefused: Daemon");
        daemon.Output.ShouldNotContain("JournalUnknown");

        var retained = await Transport([], ["TempRetirementCloseRefused: TempVolumesRetained antiphon-runner-temp_work"], 2);
        retained.Exit.ShouldBe(2, retained.Output);
        retained.Output.ShouldContain("TempRetirementCloseRefused: TempVolumesRetained antiphon-runner-temp_work");

        var empty = await Transport([], [], 2);
        empty.Exit.ShouldBe(2, empty.Output);
        empty.Output.ShouldContain("TempRetirementCloseRefused: JournalUnknown");

        var secret = await Transport([], ["TempRetirementCloseRefused: password=hunter2"], 2);
        secret.Exit.ShouldBe(2, secret.Output);
        secret.Output.ShouldContain("TempRetirementCloseRefused: JournalUnknown");
        secret.Output.ShouldNotContain("hunter2");

        var closed = await Transport(["TempRetirementClosed operation=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa idempotent=false"], [], 0);
        closed.Exit.ShouldBe(0, closed.Output);
        closed.Output.ShouldContain("TempRetirementClosed operation=c1008aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa idempotent=false");
    }

    [Test]
    [Arguments("password x")]
    [Arguments("Daemon password-x")]
    [Arguments("TempVolumesRetained password-x")]
    [Arguments("TempVolumesRetained antiphon-runner-temp_work password-x")]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Close_wrapper_redacts_unrecognized_remote_refusals(string reason)
    {
        var run = await Transport([], ["TempRetirementCloseRefused: " + reason], 2);
        run.Exit.ShouldBe(2, run.Output);
        run.Output.Trim().ShouldBe("TempRetirementCloseRefused: JournalUnknown");
    }

    private static async Task<(int Exit, string Output)> Run(string script, string mode)
    {
        var psi = new ProcessStartInfo("bash")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(script);
        psi.Environment["RETIREMENT"] = Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh");
        psi.Environment["REMOTE"] = Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c590-remote.sh");
        psi.Environment["MODE"] = mode;
        return await Wait(psi, TimeSpan.FromSeconds(60));
    }

    // Unit 67: Invoke-Server2Bash is RetireRunnerVolumes.Server2Bash (scripts/retire-runner-volumes.ps1 before, dot-sourced in pwsh with
    // a bash ssh shim on PATH); the shim's answer is now a RetireRunnerVolumesWorld rule. The host's answer is printed, a refusal is its
    // TempRetirementCloseRefused line and exit 2.
    private static Task<(int Exit, string Output)> Transport(string[] stdout, string[] stderr, int exit)
    {
        using var world = new RetireRunnerVolumesWorld();
        world.Rules.Add(new System.Text.Json.Nodes.JsonObject
        {
            ["name"] = "ssh", ["stdout"] = new System.Text.Json.Nodes.JsonArray(stdout.Select(l => (System.Text.Json.Nodes.JsonNode)l).ToArray()),
            ["stderr"] = new System.Text.Json.Nodes.JsonArray(stderr.Select(l => (System.Text.Json.Nodes.JsonNode)l).ToArray()), ["exit"] = exit,
        });
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            output.WriteLine(Antiphon.Nightly.RetireRunnerVolumes.Server2Bash(world, error, "printf hi", 15000));
            return Task.FromResult((0, output.ToString() + error));
        }
        catch (Antiphon.Nightly.C590Exit e)
        {
            return Task.FromResult((e.Code, output.ToString() + error));
        }
    }

    private static async Task<(int Exit, string Output)> Wait(ProcessStartInfo psi, TimeSpan budget)
    {
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("child did not start");
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(budget);
        try
        {
            await proc.WaitForExitAsync(deadline.Token);
        }
        catch
        {
            if (!proc.HasExited)
            {
                proc.Kill(true);
                await proc.WaitForExitAsync();
            }
            throw;
        }
        return (proc.ExitCode, await stdout + await stderr);
    }
}
