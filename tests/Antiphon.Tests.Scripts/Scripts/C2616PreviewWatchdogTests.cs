using Antiphon.Tests.Application;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.RemoteScriptContractSupport;

namespace Antiphon.Tests.Scripts;

[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class C2616PreviewWatchdogTests
{
    private const string Owned = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Test]
    public void Preview_timer_ends_with_its_watchdog()
    {
        var remote = File.ReadAllText(Path.Combine(DelegateScriptRunner.RepoRoot, "scripts", "c590-remote.sh"))
            .Replace("\r\n", "\n");
        var functions = remote[remote.IndexOf("c1008_resolve_audit_cap() {", StringComparison.Ordinal)
            ..remote.IndexOf("c1008_git_program() {", StringComparison.Ordinal)] +
            remote[remote.IndexOf("c1008_preview_release() {", StringComparison.Ordinal)
            ..remote.IndexOf("c1008_audit_checked() {", StringComparison.Ordinal)];

        string[] Run(string cases)
        {
            var result = LinuxShellResult("set -uo pipefail\n" + functions + Harness + "\nrun " + cases + "\n");
            result.Exit.ShouldBe(0, cases + "\n" + result.Output);
            return result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        var cut = Run("cut");
        cut.ShouldContain("cut orphan=0", "orphan-after-watch");
        cut.ShouldContain("cut status=2");
        cut.ShouldContain("cut watch=73");

        var actions = Run("eof expiry error");
        string[] WatchActions(string name) => actions.Where(x => x.StartsWith(name + " watchdog ", StringComparison.Ordinal))
            .Select(x => x.Split(' ')[2]).ToArray();
        WatchActions("eof").Length.ShouldBe(0, "eof-actions");
        WatchActions("expiry").ShouldBe(new[] { Owned }, "expiry-actions");
        WatchActions("error").ShouldBeEmpty();
        actions.ShouldContain("expiry bound=--signal=KILL,10s");
        actions.ShouldContain("expiry status=2");
        actions.ShouldContain("error status=2");
        actions.ShouldContain("eof read=1");

        var finish = Run("normal again inventory signal");
        foreach (var name in new[] { "normal", "again", "inventory" })
        {
            finish.ShouldContain($"{name} status=0");
            finish.ShouldContain($"{name} output=repositories=1");
            finish.ShouldContain($"{name} read=1");
            finish.ShouldContain($"{name} cleared");
        }
        finish.ShouldContain("signal status=143");
        finish.ShouldContain("signal term");
        finish.ShouldContain("signal read=1");
        finish.ShouldNotContain(x => x.Contains(" watchdog ", StringComparison.Ordinal));

        var failures = Run("exit client removal join");
        failures.ShouldContain("exit status=77");
        failures.ShouldContain("exit read=1");
        foreach (var name in new[] { "client", "removal", "join" })
            failures.ShouldContain($"{name} status=2");
        failures.ShouldNotContain(x => x.Contains(" watchdog ", StringComparison.Ordinal));
        Run("mismatch").ShouldContain("mismatch status=2");
    }

    // The owner has an independent read end of life. Only the timer writes it. Even the
    // old grandchild must exit before we return a result, including on the expected red.
    private const string Harness = """
        root="$(mktemp -d)" || exit 90
        trap 'rm -rf -- "$root"' EXIT
        cd "$root" || exit 90
        mkfifo cid ready cut client rescue done life || exit 90
        exec 3<>cid 4<>ready 5<>cut 6<>client 7<>rescue 8>lock 9<>done
        exec 15<>life 16<life
        exec 15>&-
        CASE_DIR=$PWD WROTE=1 C1008_PROJECT=temp TEMP_PROJECT=temp C1008_AUDIT_TIMEOUT_SECONDS=5
        printf -v owned '%064d' 0
        owned=${owned//0/a}
        foreign=${owned//a/b}
        printf '%s\n' "$foreign" > foreign
        C1008_OPERATION=c1008${owned:0:32}
        C1008_RECORD='{"image":"sha256:'"$owned"'"}'

        note() { printf '%s %s\n' "$scenario" "$*" >> "$log"; }
        bad() { note "invalid $*"; exit 90; }
        c1008_volume() { echo '{}'; }
        c1008_forward_host_proof() { return 0; }
        c1008_git_program() { echo program; }
        c1609_phase_helper() {
            [[ $1 == "c1008-preview-${2/:/-}" && $2 =~ ^c1008[0-9a-f]{32}:[0-9a-f]{16}$ ]] || bad registration
            echo "$2" > label
            note register
        }
        c1609_phase_helpers_joined() {
            note join
            [[ $scenario != join && ! -s present ]]
        }
        timeout() {
            if [[ $4 == run ]]; then
                [[ $1 == --kill-after=10s && $2 == 5s ]] || bad client-bound
                note client
            else
                note "bound=$1,$2"
            fi
            shift 2
            "$@"
        }
        docker() {
            case $1 in
                image) echo "sha256:$owned" ;;
                run)
                    [[ " $* " == *" --label io.antiphon.preview-audit=$(<label) "* ]] || bad label
                    while [[ $# -gt 0 && $1 != --cidfile ]]; do shift; done
                    echo "$owned" > "$2"
                    echo running > present
                    echo ready >&3
                    builtin read -r -t 4 <&6 || bad client-gate
                    echo repositories=1
                    if [[ $scenario == client ]]; then return 124; fi ;;
                inspect)
                    [[ $2 == "$owned" && -s present ]] || return 1
                    local actual=$(<label)
                    if [[ $scenario == mismatch ]]; then actual=foreign; fi
                    printf '[{"Config":{"Labels":{"io.antiphon.preview-audit":"%s"}},"State":{"Running":true}}]' "$actual" ;;
                kill|rm)
                    local id=${!#}
                    [[ $id == "$owned" && $scenario != mismatch ]] || bad foreign-action
                    if [[ $BASHPID != "$owner" ]]; then
                        [[ $1 == kill && $BASHPID == "$(<watch)" ]] || bad actor
                        note "watchdog $id"
                    else
                        note "$1 $id"
                        if [[ $1 == rm && $scenario != removal ]]; then : > present; fi
                    fi ;;
                *) bad docker ;;
            esac
        }
        kill() {
            case $1 in
                -0) return 0 ;;
                -TERM) [[ $2 == "$c1008_preview_run_pid" ]] || bad term
                       note term; echo stop >&6 ;;
                *) [[ $scenario == cut && $1 == "$(<watch)" ]] || bad signal ;;
            esac
        }

        # Publish the start ticks and parent at the cap boundary, after descriptor isolation.
        timer_ready() {
            local -a stat
            builtin read -ra stat < "/proc/$BASHPID/stat" || bad stat
            [[ ! -e /proc/$BASHPID/fd/8 && /proc/$BASHPID/fd/1 -ef /dev/null &&
                /proc/$BASHPID/fd/2 -ef /dev/null ]] || bad inherited-fd
            exec 14>life
            printf '%s %s %s\n' "$BASHPID" "${stat[21]}" "${stat[3]}" >ready
        }
        sleep() {
            if [[ $1 == 0.2 ]]; then
                builtin read -r -t 2 <&3 || bad cid
            else
                [[ $1 == "$C1008_AUDIT_TIMEOUT_SECONDS" ]] || bad sleep
                timer_ready
                builtin read -r -t 4 <>rescue || bad timer-rescue
            fi
        }
        read() {
            if [[ " $* " != *" -t $C1008_AUDIT_TIMEOUT_SECONDS "* ]]; then builtin read "$@"; return; fi
            timer_ready
            case $scenario in
                cut) builtin read -r -t 2 <>cut || bad cut; exit 73 ;;
                expiry|error)
                    builtin read -r -t 2 <>cut || bad inject
                    if [[ $scenario == expiry ]]; then return 142; else return 2; fi ;;
            esac
            local rc=0
            builtin read "$@" || rc=$?
            note "read=$rc"
            if [[ $scenario == eof ]]; then echo done >done; fi
            return "$rc"
        }
        live_timer() {
            local -a stat
            builtin read -ra stat 2>/dev/null < "/proc/$timer/stat" &&
                [[ ${stat[21]} == "$ticks" && ${stat[2]} != Z && /proc/$timer/cwd -ef "$PWD" ]]
        }
        wait() {
            local launched=$! rc=0
            if [[ $BASHPID != "$owner" ]]; then
                # Simulate watchdog loss without its TERM trap while waiting on the old timer.
                [[ $scenario == cut ]] || bad child-wait
                builtin read -r -t 2 <>cut || bad child-cut
                exit 73
            fi
            if [[ $1 == "$c1008_preview_run_pid" && ! -s watch ]]; then
                [[ $launched == "$c1008_preview_watch_pid" && $launched != "$1" ]] || bad launch
                echo "$launched" >watch
                builtin read -r -t 2 timer ticks parent <&4 || bad readiness
                [[ $timer == "$launched" || $parent == "$launched" ]] && live_timer || bad identity
                echo "$timer $ticks" > identity
                case $scenario in
                    cut|expiry|error) echo cut >&5 ;;
                    eof) exec {c1008_preview_watch_fd}>&-
                         builtin read -r -t 2 <&9 || bad eof ;;
                    signal) c1008_preview_on_signal ;;
                esac
                echo finish >&6
            fi
            builtin wait "$1" || rc=$?
            if [[ $1 == "$(<watch)" ]]; then
                note "watch=$rc"
                if [[ $scenario == cut ]]; then
                    local orphan=0
                    if live_timer; then orphan=1; fi
                    note "orphan=$orphan"
                fi
            else
                note "client-exit=$rc"
                if [[ $scenario == exit ]]; then exit 77; fi
            fi
            return "$rc"
        }
        audit() {
            owner=$BASHPID
            local status=0
            c1008_audit_readonly "$@" || status=$?
            if [[ -z ${c1008_preview_watch_pid:-} && -z ${c1008_preview_watch_fd:-} &&
                -z ${c1008_preview_owned_id:-} && -z ${c1008_preview_run_pid:-} &&
                -z ${C1008_WATCH_PID:-} && -z ${C1008_WATCH[0]:-} && -z ${C1008_WATCH[1]:-} ]]; then
                note cleared
            fi
            return "$status"
        }
        exercise() {
            local scenario log status output timer ticks eof
            for scenario in "$@"; do
                log="$PWD/$scenario.log"
                : > watch; : > identity; : > present
                status=0
                case $scenario in
                    exit|signal) ( audit ) >out || status=$? ;;
                    inventory) output="$(audit inventory)" || status=$?; printf '%s' "$output" >out ;;
                    *) audit >out || status=$? ;;
                esac
                note "status=$status"
                note "output=$(<out)"
                if [[ $scenario == cut ]]; then echo rescue >&7; fi
                eof=0
                builtin read -r -t 2 <&16 || eof=$?
                [[ $eof == 1 ]] || bad lifetime
                builtin read -r timer ticks <identity || bad missing-identity
                local deadline=$((SECONDS + 2))
                while live_timer; do (( SECONDS < deadline )) || bad survivor; done
                [[ $(<foreign) == "$foreign" ]] || bad foreign
                [[ $scenario != mismatch && $scenario != removal || -s present ]] || bad lost-helper
                cat "$log"
                awk -v mode="$scenario" '
                    $2=="invalid" { exit 1 }
                    $2=="register" { r++ } $2=="client" { c++ } $2~/^client-exit=/ { e++ }
                    $2~/^watch=/ { w++ } $2=="rm" { d++ } $2=="join" { j++ }
                    END { if (r!=1 || c!=1 || e!=1 || w!=1 || d!=(mode=="mismatch"?0:1) || j>1 ||
                        (mode~/^(normal|again|inventory|signal|client|join|mismatch)$/ && j!=1)) exit 1 }
                ' "$log" || return 90
            done
        }
        run() {
            ( exercise "$@" ) || { cat ./*.log; exit 90; }
        }
        """;
}
