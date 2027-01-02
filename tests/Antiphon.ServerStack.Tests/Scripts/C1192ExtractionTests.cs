using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.RemoteScriptContractSupport;

namespace Antiphon.Tests.Scripts;

// CARD-2942. The fixture used to copy each extracted line through Bash. These checks keep that
// copy as the oracle for the pinned source, and refuse the external root the copy used to rewrite.
[Category("Unit")]
[Timeout(180_000)]
public sealed class C1192ExtractionTests
{
    // The line copy that used to run on every fixture start. It rewrites one external root assignment.
    private const string LegacyCopy = """
        awk '/^(c849_[a-z_]+|case_runner_cache_inventory)\(\) \{/ { active=1 } active { print } active && /^}$/ { active=0 }' "$1" \
            | while IFS= read -r line || [ -n "$line" ]; do
                case "$line" in
                    *'SERVER2_ROOT="/tmp/c849-fixture-$RUN"'*)
                        printf '%s\n' '    SERVER2_ROOT="${C1192_FIXTURE_TREE:?}"'
                        ;;
                    *) printf '%s\n' "$line" ;;
                esac
            done > "$2"
        """;

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Pinned_source_matches_the_line_copy_byte_for_byte(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = LinuxShell($$"""
            set -euo pipefail
            remote="$repo/scripts/c590-remote.sh"
            work=$(mktemp -d)
            trap 'rm -rf "$work"' EXIT
            bash -c {{BashQuote(LegacyCopy)}} bash "$remote" "$work/legacy"
            bash "$repo/scripts/fixtures/c1192-workspace-contract.sh" extract "$remote" "$work/new"
            if cmp -s "$work/legacy" "$work/new"; then printf 'bytes=equal\n'; else printf 'bytes=differ\n'; fi
            lf=1
            for f in "$work/legacy" "$work/new"; do
                [ -s "$f" ] || lf=0
                last=$(tail -c 1 "$f"; printf x)
                case "$last" in
                    *$'\n'x) ;;
                    *) lf=0 ;;
                esac
            done
            printf 'lf=%s\n' "$lf"
            names() { awk '/^(c849_[a-z_]+|case_runner_cache_inventory)\(\) \{/ { sub(/\(\) \{/, ""); print }' "$1"; }
            names "$work/legacy" > "$work/legacy.names"
            names "$work/new" > "$work/new.names"
            if cmp -s "$work/legacy.names" "$work/new.names"; then printf 'roster=equal\n'; else printf 'roster=differ\n'; fi
            printf 'functions=%s\n' "$(awk 'END { print NR }' "$work/new.names")"
            if grep -F -q 'SERVER2_ROOT="/tmp/c849-fixture-$RUN"' "$work/new"; then printf 'external=present\n'; else printf 'external=absent\n'; fi
            printf 'legacy_sha=%s\n' "$(sha256sum "$work/legacy" | awk '{ print $1 }')"
            printf 'new_sha=%s\n' "$(sha256sum "$work/new" | awk '{ print $1 }')"
            """, "repo");

        Fact(output, "bytes").ShouldBe("equal", output);
        Fact(output, "lf").ShouldBe("1", output);
        Fact(output, "roster").ShouldBe("equal", output);
        int.Parse(Fact(output, "functions"), System.Globalization.CultureInfo.InvariantCulture).ShouldBeGreaterThan(0, output);
        Fact(output, "external").ShouldBe("absent", output);
        Fact(output, "legacy_sha").ShouldBe(Fact(output, "new_sha"), output);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Dropped_function_is_absent_from_the_roster(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = LinuxShell("""
            set -euo pipefail
            remote="$repo/scripts/c590-remote.sh"
            fixture="$repo/scripts/fixtures/c1192-workspace-contract.sh"
            work=$(mktemp -d)
            trap 'rm -rf "$work"' EXIT
            bash "$fixture" extract "$remote" "$work/full"
            dropped=$(awk '/^(c849_[a-z_]+|case_runner_cache_inventory)\(\) \{/ { sub(/\(\) \{/, ""); print; exit }' "$remote")
            awk -v name="$dropped" '
                BEGIN { state = 0 }
                state == 0 && $0 == name "() {" { state = 1; next }
                state == 1 && $0 == "}" { state = 2; next }
                state == 1 { next }
                { print }
            ' "$remote" > "$work/cut-source"
            bash "$fixture" extract "$work/cut-source" "$work/cut"
            if cmp -s "$work/full" "$work/cut"; then printf 'cut_bytes=equal\n'; else printf 'cut_bytes=differ\n'; fi
            names() { awk '/^(c849_[a-z_]+|case_runner_cache_inventory)\(\) \{/ { sub(/\(\) \{/, ""); print }' "$1"; }
            names "$work/full" > "$work/full.names"
            names "$work/cut" > "$work/cut.names"
            printf 'dropped=%s\n' "$dropped"
            if grep -Fxq "$dropped" "$work/cut.names"; then printf 'cut_missing=0\n'; else printf 'cut_missing=1\n'; fi
            grep -Fxv "$dropped" "$work/full.names" > "$work/full.rest"
            if cmp -s "$work/full.rest" "$work/cut.names"; then printf 'cut_rest=equal\n'; else printf 'cut_rest=differ\n'; fi
            """, "repo");

        Fact(output, "dropped").ShouldNotBeNullOrWhiteSpace(output);
        Fact(output, "cut_bytes").ShouldBe("differ", output);
        Fact(output, "cut_missing").ShouldBe("1", output);
        Fact(output, "cut_rest").ShouldBe("equal", output);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void External_root_assignment_is_refused(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = LinuxShell($$"""
            set -euo pipefail
            remote="$repo/scripts/c590-remote.sh"
            fixture="$repo/scripts/fixtures/c1192-workspace-contract.sh"
            work=$(mktemp -d)
            trap 'rm -rf "$work"' EXIT
            awk '
                BEGIN { done = 0 }
                done == 0 && /^(c849_[a-z_]+|case_runner_cache_inventory)\(\) \{/ {
                    print
                    print "    SERVER2_ROOT=\"/tmp/c849-fixture-" "$" "RUN\""
                    done = 1
                    next
                }
                { print }
            ' "$remote" > "$work/injected"
            set +e
            bash "$fixture" extract "$work/injected" "$work/injected.out" > "$work/injected.log" 2>&1
            status=$?
            set -e
            if [ "$status" -ne 0 ]; then printf 'real_status=refused\n'; else printf 'real_status=accepted\n'; fi
            if grep -F -q 'C1192_FAIL external-root' "$work/injected.log"; then printf 'real_token=external-root\n'; else printf 'real_token=missing\n'; fi
            if [ -e "$work/injected.out" ]; then printf 'real_dest=present\n'; else printf 'real_dest=absent\n'; fi
            printf '%s\n' 'c849_sample() {' '    SERVER2_ROOT="/tmp/c849-fixture-$RUN"' '    :' '}' > "$work/tiny"
            bash -c {{BashQuote(LegacyCopy)}} bash "$work/tiny" "$work/tiny.legacy"
            if grep -F -q 'SERVER2_ROOT="/tmp/c849-fixture-$RUN"' "$work/tiny.legacy"; then printf 'tiny_legacy_external=present\n'; else printf 'tiny_legacy_external=absent\n'; fi
            if grep -F -q 'SERVER2_ROOT="${C1192_FIXTURE_TREE:?}"' "$work/tiny.legacy"; then printf 'tiny_legacy_rewritten=present\n'; else printf 'tiny_legacy_rewritten=absent\n'; fi
            set +e
            # A failed grep must never let the assignment through to source.
            (
                grep() { return 2; }
                export -f grep
                bash "$fixture" extract "$work/tiny" "$work/tiny.out"
            ) > "$work/tiny.log" 2>&1
            status=$?
            set -e
            if [ "$status" -ne 0 ]; then printf 'tiny_new_status=refused\n'; else printf 'tiny_new_status=accepted\n'; fi
            if [ -e "$work/tiny.out" ]; then printf 'tiny_dest=present\n'; else printf 'tiny_dest=absent\n'; fi
            """, "repo");

        Fact(output, "real_status").ShouldBe("refused", output);
        Fact(output, "real_token").ShouldBe("external-root", output);
        Fact(output, "real_dest").ShouldBe("absent", output);
        Fact(output, "tiny_legacy_external").ShouldBe("absent", output);
        Fact(output, "tiny_legacy_rewritten").ShouldBe("present", output);
        Fact(output, "tiny_new_status").ShouldBe("refused", output);
        Fact(output, "tiny_dest").ShouldBe("absent", output);
    }

    private static string BashQuote(string script)
    {
        return "'" + script.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    private static string Fact(string output, string key)
    {
        var prefix = key + "=";
        string? found = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            if (found is not null)
                throw new InvalidOperationException("duplicate " + key);
            found = line[prefix.Length..];
        }

        if (found is null)
            throw new InvalidOperationException("missing " + key + Environment.NewLine + output);
        return found;
    }
}
