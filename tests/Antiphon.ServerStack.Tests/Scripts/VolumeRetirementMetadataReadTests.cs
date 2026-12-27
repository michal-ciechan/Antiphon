using System.Security.Cryptography;
using System.Text;
using Antiphon.TestSupport;
using Antiphon.Tests.Application;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

// CARD-2778. The inventory in scripts/c1008-content-audit.sh must keep today's refusal and roster
// bytes, including a name that sha256sum would escape, and must refuse a file that becomes a
// symlink after its type was read and before the digest is opened. A file or its parent directory
// removed before the first stat, or before the digest, is refused. A repository path that itself
// contains a backslash, newline or carriage return stays on the per-file read. A short or
// non-hex digest list is refused.
[NativeLinuxOnly(NativeLinuxReason)]
[Timeout(120_000)]
[Category("Unit")]
public sealed class VolumeRetirementMetadataReadTests
{
    internal const string NativeLinuxReason =
        "Linux-only by construction: git metadata inventory proofs require native Linux (bash, GNU stat, sha256sum and POSIX links). The case remains required on Linux.";

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Metadata_records_empty_unusual_and_raced_files_as_today()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        await Expect("empty", 0, Pair("HEAD", ""));
        await Expect("unreadable", 2);
        await Expect("hardlink", 2);
        await Expect("odd", 0,
            Pair("HEAD", "h\n"),
            Pair("refs/heads/-lead", "d\n"),
            Pair("refs/heads/a\nb", "n\n"),
            Pair("refs/heads/a\\b", "b\n"),
            Pair("refs/heads/ok", "o\n"));
        await Expect("change", 0, Pair("HEAD", "h\n"), Pair("refs/heads/main", "after\n"));
        await Expect("gone", 0, Pair("HEAD", "h\n"), Pair("refs/heads/keep", "k\n"));
        await Expect("link-find", 2, Pair("HEAD", "h\n"));
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Metadata_refuses_a_link_that_appears_before_the_digest_open()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var run = await Run("link-stat");
        run.Status.ShouldBe(2, run.Text);
        run.Pairs.ShouldBe(Array.Empty<(string Path, string Hash)>(), run.Text);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Metadata_refuses_a_file_or_parent_deleted_before_stat_or_digest()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        await Expect("drop-stat", 2);
        await Expect("drop-hash", 2);
        await Expect("drop-dir-stat", 2);
        await Expect("drop-dir-hash", 2);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Metadata_reads_a_special_repository_path_one_file_at_a_time()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        foreach (var mode in new[] { "path-bs", "path-nl", "path-cr" })
        {
            var run = await Run(mode);
            run.Status.ShouldBe(0, mode + "\n" + run.Text);
            run.Value("sha-batch").ShouldBe(0, mode + "\n" + run.Text);
            run.Value("sha-stdin").ShouldBe(1, mode + "\n" + run.Text);
            run.Pairs.ShouldBe(new[] { Pair("HEAD", "h\n") }, mode + "\n" + run.Text);
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Metadata_refuses_when_the_digest_count_does_not_match()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var run = await Run("digest-count");
        run.Status.ShouldBe(2, run.Text);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Metadata_refuses_a_digest_that_is_not_64_hex_characters()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var run = await Run("digest-format");
        run.Status.ShouldBe(2, run.Text);
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Metadata_reads_ordinary_names_in_one_batch()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var run = await Run("batch");
        run.Status.ShouldBe(0, run.Text);
        run.Value("sha-stdin").ShouldBe(1, run.Text);
        run.Value("sha-one").ShouldBe(1, run.Text);
        run.Value("sha-batch").ShouldBe(2, run.Text);
        run.Value("stat-single").ShouldBe(1, run.Text);
        run.Value("stat-batch").ShouldBe(4, run.Text);
        run.Pairs.ShouldBe(new[]
        {
            Pair("HEAD", "h\n"),
            Pair("refs/heads/-lead", "d\n"),
            Pair("refs/heads/a", "a\n"),
            Pair("refs/heads/b", "b\n"),
            Pair("refs/heads/my file", "m\n"),
        }, run.Text);
    }

    private static (string Path, string Hash) Pair(string path, string content) => (path, Sha(content));

    private static string Sha(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static async Task Expect(string mode, int status, params (string Path, string Hash)[] pairs)
    {
        var run = await Run(mode);
        run.Status.ShouldBe(status, run.Text);
        run.Pairs.ShouldBe(pairs, run.Text);
    }

    private static async Task<InventoryRun> Run(string mode)
    {
        var script = Path.Combine(Path.GetTempPath(), "c2778-" + Guid.NewGuid().ToString("n") + ".sh");
        await File.WriteAllTextAsync(script, Driver);
        try
        {
            var audit = Path.Combine(DelegateScriptRunner.RepoRoot, "scripts", "c1008-content-audit.sh");
            var run = await C994ScriptProcess.Run("bash", script, audit, mode);
            run.Exit.ShouldBe(0, run.Output);
            return InventoryRun.Parse(run.Output);
        }
        finally
        {
            File.Delete(script);
        }
    }

    private sealed record InventoryRun(int Status, IReadOnlyDictionary<string, int> Counts, (string Path, string Hash)[] Pairs, string Text)
    {
        public int Value(string name) => Counts[name];

        public static InventoryRun Parse(string text)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var roster = "";
            foreach (var line in text.Split('\n'))
            {
                var cut = line.IndexOf('=');
                if (cut <= 0)
                    continue;
                var key = line[..cut];
                var value = line[(cut + 1)..].TrimEnd('\r');
                if (key == "roster-b64")
                    roster = value;
                else if (key is "status" or "sha-stdin" or "sha-one" or "sha-batch" or "stat-single" or "stat-batch"
                    && int.TryParse(value, out var number))
                    counts[key] = number;
            }
            counts.ContainsKey("status").ShouldBeTrue(text);
            var bytes = roster.Length == 0 ? Array.Empty<byte>() : Convert.FromBase64String(roster);
            var parts = new List<string>();
            var start = 0;
            for (var i = 0; i <= bytes.Length; i++)
            {
                if (i != bytes.Length && bytes[i] != 0)
                    continue;
                parts.Add(Encoding.UTF8.GetString(bytes, start, i - start));
                start = i + 1;
            }
            if (parts.Count > 0 && parts[^1].Length == 0)
                parts.RemoveAt(parts.Count - 1);
            (parts.Count % 2).ShouldBe(0, text);
            var pairs = new (string Path, string Hash)[parts.Count / 2];
            for (var i = 0; i < pairs.Length; i++)
                pairs[i] = (parts[i * 2], parts[i * 2 + 1]);
            return new InventoryRun(counts["status"], counts, pairs, text);
        }
    }

    private const string Driver = """
        #!/bin/bash
        set -euo pipefail
        audit=$1
        mode=$2
        root=$(mktemp -d)
        trap 'chmod -R u+rwx "$root" 2>/dev/null || true; rm -rf "$root"' EXIT
        top=$root/git
        case "$mode" in
            path-nl) top=$root/$'repo\nname' ;;
            path-cr) top=$root/$'repo\rname' ;;
            path-bs) top=$root/$'repo\\name' ;;
        esac
        scratch=$root/scratch
        mkdir -p "$top/refs/heads" "$top/logs" "$scratch" "$root/bin" "$root/outside"
        printf 'via-link\n' > "$root/outside/target"
        cat > "$root/bin/sha256sum" << 'EOF'
        #!/bin/bash
        printf '%s\n' "$#" >> "$C2778_SHA_LOG"
        if [ "${C2778_SHA_MODE:-}" = short ] && [ "$#" -gt 1 ]; then
            for arg in "$@"; do
                [ "$arg" = -- ] && continue
                /usr/bin/sha256sum -- "$arg" | cut -d' ' -f1
                exit 0
            done
            exit 0
        fi
        if [ "${C2778_SHA_MODE:-}" = bad ] && [ "$#" -gt 1 ]; then
            for arg in "$@"; do
                [ "$arg" = -- ] && continue
                printf 'not-a-digest\n'
            done
            exit 0
        fi
        if [ "${C2778_DROP_MODE:-}" = hash ] && [ "$#" -gt 1 ]; then
            if [ "$C2778_DROP_KIND" = dir ]; then
                rm -rf -- "$C2778_DROP_PATH"
            else
                rm -f -- "$C2778_DROP_PATH"
            fi
            unset C2778_DROP_MODE
        fi
        if [ -n "${C2778_STAT_VICTIM:-}" ] && [ ! -L "$C2778_STAT_VICTIM" ]; then
            hit=0
            if [ "$#" -eq 0 ]; then
                hit=1
            else
                for arg in "$@"; do
                    if [ "$arg" = "$C2778_STAT_VICTIM" ]; then
                        hit=1
                        break
                    fi
                done
            fi
            if [ "$hit" = 1 ]; then
                rm -f -- "$C2778_STAT_VICTIM"
                ln -s "$C2778_LINK_TARGET" "$C2778_STAT_VICTIM"
            fi
        fi
        exec /usr/bin/sha256sum "$@"
        EOF
        cat > "$root/bin/stat" << 'EOF'
        #!/bin/bash
        kind=other
        if [ "${1-}" = "-c" ]; then kind=single
        elif [ "${1-}" = "--printf" ]; then kind=batch
        fi
        printf '%s\n' "$kind" >> "$C2778_STAT_LOG"
        if [ "${C2778_DROP_MODE:-}" = stat ] && [ "${1-}" = "--printf" ]; then
            if [ "$C2778_DROP_KIND" = dir ]; then
                rm -rf -- "$C2778_DROP_PATH"
            else
                rm -f -- "$C2778_DROP_PATH"
            fi
            unset C2778_DROP_MODE
        fi
        exec /usr/bin/stat "$@"
        EOF
        cat > "$root/bin/find" << 'EOF'
        #!/bin/bash
        set +e
        /usr/bin/find "$@"
        rc=$?
        set -e
        if [ "$rc" -eq 0 ] && [ -n "${C2778_FIND_DIR:-}" ]; then
            for arg in "$@"; do
                if [ "$arg" = "$C2778_FIND_DIR" ]; then
                    case "${C2778_FIND_MODE:-}" in
                        change) printf 'after\n' > "$C2778_FIND_VICTIM" ;;
                        gone) rm -f -- "$C2778_FIND_VICTIM" ;;
                        link)
                            rm -f -- "$C2778_FIND_VICTIM"
                            ln -s "$C2778_LINK_TARGET" "$C2778_FIND_VICTIM"
                            ;;
                    esac
                    break
                fi
            done
        fi
        exit "$rc"
        EOF
        chmod 755 "$root/bin/sha256sum" "$root/bin/stat" "$root/bin/find"
        export PATH="$root/bin:$PATH"
        export C2778_SHA_LOG=$root/sha.log
        export C2778_STAT_LOG=$root/stat.log
        export C2778_LINK_TARGET=$root/outside/target
        : > "$C2778_SHA_LOG"
        : > "$C2778_STAT_LOG"
        case "$mode" in
            empty) : > "$top/HEAD" ;;
            unreadable)
                printf 'secret\n' > "$top/HEAD"
                chmod 000 "$top/HEAD"
                ;;
            hardlink)
                printf 'h\n' > "$top/HEAD"
                ln "$top/HEAD" "$top/refs/heads/alias"
                ;;
            odd)
                printf 'h\n' > "$top/HEAD"
                printf 'd\n' > "$top/refs/heads/-lead"
                printf 'n\n' > "$top/refs/heads/a"$'\n'"b"
                printf 'b\n' > "$top/refs/heads/"$'a\\b'
                printf 'o\n' > "$top/refs/heads/ok"
                ;;
            change)
                printf 'h\n' > "$top/HEAD"
                printf 'before\n' > "$top/refs/heads/main"
                export C2778_FIND_DIR=$top/refs
                export C2778_FIND_VICTIM=$top/refs/heads/main
                export C2778_FIND_MODE=change
                ;;
            gone)
                printf 'h\n' > "$top/HEAD"
                printf 'k\n' > "$top/refs/heads/keep"
                printf 'd\n' > "$top/refs/heads/drop"
                export C2778_FIND_DIR=$top/refs
                export C2778_FIND_VICTIM=$top/refs/heads/drop
                export C2778_FIND_MODE=gone
                ;;
            link-find)
                printf 'h\n' > "$top/HEAD"
                printf 'm\n' > "$top/refs/heads/main"
                export C2778_FIND_DIR=$top/refs
                export C2778_FIND_VICTIM=$top/refs/heads/main
                export C2778_FIND_MODE=link
                ;;
            link-stat)
                printf 'h\n' > "$top/HEAD"
                printf 'o\n' > "$top/refs/heads/ok"
                export C2778_STAT_VICTIM=$top/HEAD
                ;;
            batch)
                printf 'h\n' > "$top/HEAD"
                printf 'a\n' > "$top/refs/heads/a"
                printf 'b\n' > "$top/refs/heads/b"
                printf 'm\n' > "$top/refs/heads/my file"
                printf 'd\n' > "$top/refs/heads/-lead"
                ;;
            drop-stat|drop-hash)
                printf 'd\n' > "$top/refs/heads/drop"
                export C2778_DROP_KIND=file
                export C2778_DROP_PATH=$top/refs/heads/drop
                export C2778_DROP_MODE=${mode#drop-}
                ;;
            drop-dir-stat|drop-dir-hash)
                mkdir -p "$top/refs/heads/d"
                printf 'v\n' > "$top/refs/heads/d/v"
                printf 'w\n' > "$top/refs/heads/d/w"
                export C2778_DROP_KIND=dir
                export C2778_DROP_PATH=$top/refs/heads/d
                export C2778_DROP_MODE=${mode#drop-dir-}
                ;;
            path-nl|path-cr|path-bs)
                printf 'h\n' > "$top/HEAD"
                ;;
            digest-count)
                printf 'h\n' > "$top/HEAD"
                printf 'a\n' > "$top/refs/heads/a"
                export C2778_SHA_MODE=short
                ;;
            digest-format)
                printf 'h\n' > "$top/HEAD"
                printf 'a\n' > "$top/refs/heads/a"
                export C2778_SHA_MODE=bad
                ;;
            *) printf 'unknown mode %s\n' "$mode" >&2; exit 64 ;;
        esac
        digest() { printf 'common'; }
        # shellcheck disable=SC1090
        source "$audit"
        status=0
        c1609_inventory_git_state || status=$?
        sha_stdin=0
        sha_one=0
        sha_batch=0
        while IFS= read -r argc; do
            if [ "$argc" = 0 ]; then sha_stdin=$((sha_stdin + 1))
            elif [ "$argc" = 1 ]; then sha_one=$((sha_one + 1))
            else sha_batch=$((sha_batch + 1))
            fi
        done < "$C2778_SHA_LOG"
        stat_single=0
        stat_batch=0
        while IFS= read -r kind; do
            if [ "$kind" = single ]; then stat_single=$((stat_single + 1))
            elif [ "$kind" = batch ]; then stat_batch=$((stat_batch + 1))
            fi
        done < "$C2778_STAT_LOG"
        printf 'status=%s\n' "$status"
        printf 'sha-stdin=%s\n' "$sha_stdin"
        printf 'sha-one=%s\n' "$sha_one"
        printf 'sha-batch=%s\n' "$sha_batch"
        printf 'stat-single=%s\n' "$stat_single"
        printf 'stat-batch=%s\n' "$stat_batch"
        printf 'roster-b64=%s\n' "$(base64 -w0 "$scratch/c1609-local-metadata")"
        """;
}
