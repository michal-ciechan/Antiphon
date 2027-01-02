using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Nightly;
using Antiphon.TestSupport;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.TestHelpers.RemoteScriptContractSupport;

namespace Antiphon.Tests.Scripts;

// Each case owns its paths, locks, child environment and file-backed Docker
// state. No ports, live containers, PTYs or checkout writes. Keep a separate
// TUnit limiter for this class, within the Linux build slot's CPU allowance.
public sealed class VolumeRetirementContentLimit : TUnit.Core.Interfaces.IParallelLimit
{
    public int Limit { get; } = OperatingSystem.IsLinux()
        ? Math.Clamp(int.TryParse(Environment.GetEnvironmentVariable("ANTIPHON_BUILD_SLOT_MAXCPUCOUNT"), out var cpus)
            ? cpus : Environment.ProcessorCount / 4, 1, 6)
        : 1;
}

[NativeLinuxOnly(NativeLinuxReason)]
[Timeout(600_000)]
[Category("Unit")]
[ParallelLimiter<VolumeRetirementContentLimit>]
[ClassDataSource<VolumeRetirementContentSeed>(Shared = SharedType.PerClass)]
public sealed class VolumeRetirementContentTests(VolumeRetirementContentSeed repositories)
{
    internal const string NativeLinuxReason = WindowsUnitSkipRoster.VolumeRetirementNativeLinuxReason;
    private const string NestedScratchPath = "claude-1654/-work-worktrees-ws-01/finished-task/scratchpad/cp11-wt";

    [Test]
    public async Task C2953_Bash_classifies_the_same_proof_rows_without_disclosing_lines()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var dir = new TemporaryDirectory("c2953-");
        var examples = C1609PublicationRaceTests.Advertisements().ToArray();
        var hash = new string('a', 64);
        var name = new string('b', 64);
        var bundle = C1609HostProof.Sha256("graph");
        for (var i = 0; i < examples.Length; i++)
        {
            var file = Path.Combine(Directory.CreateDirectory(Path.Combine(dir.Path, i.ToString())).FullName, name);
            var text = examples[i].Text;
            File.WriteAllText(file + ".bundle", "graph");
            File.WriteAllText(file, $"c1008-host-proof 2\noperation op\norigin {hash}\nrepo outer\ncreated 123\n" +
                $"nonce {hash[..32]}\ninventory {hash}\nbundle {bundle}\nadvertisement {C1609HostProof.Sha256(text)}\n" +
                $"count {text.Count(c => c == '\n')}\ncompleted 123\n{text}");
        }

        // Bind the surrounding inventory once. Run the production parser and salvage check in Bash.
        var result = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            export LC_ALL=C
            source scripts/c1008-content-audit.sh
            source <(sed -n '/^c1609_is_origin_salvage_ref() {$/,/^}$/p' scripts/c590-remote.sh)
            scratch={{VolumeRetirementFixture.Quote(dir.Path)}} audit_repo=outer top=. C1609_CONTENT_V2=1
            C1008_OPERATION=op C1008_OPERATION_STARTED=123 C1609_PROOF_NONCE={{hash[..32]}} C1609_PROOF_INVENTORY={{hash}}
            proof_repo() { echo outer; }
            c1008_rel_safe() { :; }
            path_of() { path_out=fixture; }
            c1008_scrub_origin() { c1008_scrubbed=fixture; }
            c1008_sha256() { echo {{hash}}; }
            c1008_proof_name() { echo {{name}}; }
            date() { echo 123; }
            fail() { echo "$1$2"; exit 2; }
            for ((i=0; i<{{examples.Length}}; i++)); do
                C1008_HOST_PROOF="$scratch/$i"
                (c1609_apply_host_proof && echo pass) || [ "$?" = 2 ]
            done
            """);
        result.Exit.ShouldBe(0, result.Output);
        result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).ShouldBe(
            examples.Select(e => e.Verdict == "pass" ? "pass" : "128 reason=" + e.Verdict));
    }

    // CARD-2771. Inventory must name the hidden store itself, even where a
    // later check would independently refuse the enclosing admin directory.
    [Test]
    [Arguments("hooks", false)]
    [Arguments("info", false)]
    [Arguments("rr-cache/a/b/store", false)]
    [Arguments("hooks/packed.git", false)]
    [Arguments("modules/x/hooks", false)]
    [Arguments("objects/backup/.git", false)]
    [Arguments("hooks/split", false)]
    [Arguments("worktrees/slot/hooks", false)]
    [Arguments("hooks", true)]
    public async Task Work_admin_refuses_an_unpublished_store(string location, bool main)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "repos/outer", origin);
        var q = VolumeRetirementFixture.Quote;
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            cd {{q(outer)}}
            store=.git/{{location}}
            case "$store" in
                .git/modules/*) git -c protocol.file.allow=always submodule add -q {{q(origin)}} x ;;
                .git/worktrees/*) git worktree add -q --detach ../slot ;;
            esac
            mkdir -p "$store"
            cp -a .git/HEAD {{q(origin)}}/objects .git/refs .git/config "$store/"
            oid=$(git --git-dir="$store" commit-tree HEAD^{tree} -p HEAD -m private)
            git --git-dir="$store" update-ref HEAD "$oid"
            case "$store" in
                */packed.git)
                    git --git-dir="$store" config core.bare true
                    git --git-dir="$store" pack-refs --all --prune
                    test -s "$store/packed-refs" && test ! -f "$store/refs/heads/main" || exit 1 ;;
                */split)
                    mkdir .git/hooks/common
                    mv "$store/objects" "$store/refs" "$store/config" .git/hooks/common/
                    printf '../common\n' > "$store/commondir" ;;
            esac
            test "$(git --git-dir="$store" rev-parse HEAD)" = "$oid"
            if git --git-dir={{q(origin)}} cat-file -e "$oid^{commit}" 2>/dev/null; then exit 1; fi
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        var run = await fixture.Audit(new(0, "", "", ""), inventory: true,
            beforeInventoryClock: main ? "unset C1609_CONTENT_V2" : null);
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain($"audit check=git-dir-shape status=0 repo=repos/outer/.git/{location}", customMessage: run.Output);
        run.Output.ShouldContain("RecycleGitAuditUnknown");
        run.Output.ShouldNotContain("C1008_PRIVATE_ORIGIN");
        File.Exists(Path.Combine(outer, ".git", location, "HEAD")).ShouldBeTrue();
    }

    [Test]
    public async Task Work_admin_inventory_accepts_git_metadata_and_runner_slots()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "repos/outer", origin);
        var q = VolumeRetirementFixture.Quote;
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            cd {{q(outer)}}
            git worktree add -q --detach ../ws-01
            git -c protocol.file.allow=always submodule add -q {{q(origin)}} x
            mkdir -p .git/rr-cache/id .git/sequencer .git/lfs/objects/ab .git/antiphon/slots/ws-01
            echo preimage > .git/rr-cache/id/preimage
            echo leftover > .git/sequencer/todo
            echo data > .git/lfs/objects/ab/object
            echo slot > .git/antiphon/slots/ws-01/HEAD
            echo sample > .git/hooks/pre-commit
            echo 1 > .git/gc.pid
            echo {{q(origin)}}/objects > .git/objects/info/alternates
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        var run = await fixture.Audit(new(0, "", "", ""), inventory: true);
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain("C1008_PRIVATE_ORIGIN repo=repos/outer ");
        run.Output.ShouldContain("C1008_PRIVATE_ORIGIN repo=repos/outer/x ");
        run.Output.ShouldNotContain("RecycleGitAuditUnknown");
        File.Exists(Path.Combine(outer, ".git", "modules", "x", "HEAD")).ShouldBeTrue();
    }

    // CARD-2794. Find still refuses when it cannot read a directory. The
    // diagnosis names the first unreadable directory and how many there are.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Unreadable_directory_names_the_first_folder_and_the_count(bool main)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "repos/outer", origin);
        var hidden = Path.Combine(outer, "unreadable-a");
        var secret = Path.Combine(outer, "my-token-abc");
        var q = VolumeRetirementFixture.Quote;
        try
        {
            var setup = await VolumeRetirementFixture.Bash($"""
                set -euo pipefail
                mkdir -p -- {q(hidden)} {q(secret)}
                chmod 000 -- {q(hidden)} {q(secret)}
                """);
            setup.Exit.ShouldBe(0, setup.Output);
            var run = await fixture.Audit(new(0, "", "", ""), inventory: true,
                beforeInventoryClock: main ? "unset C1609_CONTENT_V2" : null);
            run.Exit.ShouldBe(2, run.Output);
            var audit = run.Output.Split('\n').First(line => line.StartsWith("audit check=find-repositories ", StringComparison.Ordinal));
            var named = audit is "audit check=find-repositories status=1 repo=repos/outer/unreadable-a reason=unreadable-2"
                or "audit check=find-repositories status=1 repo=repos/outer/REDACTED reason=unreadable-2";
            named.ShouldBeTrue(run.Output);
            run.Output.ShouldContain("RecycleGitAuditUnknown");
            RollingPs.TestC1008SafeAuditDiagnosis("RecycleGitAuditUnknown " + audit).ShouldBeTrue(audit);
        }
        finally
        {
            if (Directory.Exists(hidden) || Directory.Exists(secret))
            {
                var restored = await VolumeRetirementFixture.Bash($"""
                    set -euo pipefail
                    chmod 755 -- {q(hidden)} {q(secret)}
                    """);
                restored.Exit.ShouldBe(0, restored.Output);
            }
        }
    }

    // CARD-2801. A bare store whose HEAD is a symlink is a repository on the
    // work volume. Temp already refuses that link. A private commit must not
    // pass either volume.
    [Test]
    [Arguments("work")]
    [Arguments("tmp")]
    public async Task Symlink_head_bare_store_with_a_private_commit_is_found(string volume)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        var onTmp = volume == "tmp";
        var store = onTmp
            ? Path.Combine(VolumeRetirementFixture.TmpMount(host), "linked")
            : Path.Combine(VolumeRetirementFixture.WorkMount(host), "repos", "linked");
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "repos/outer", origin);
        var q = VolumeRetirementFixture.Quote;
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git clone -q --bare {{q(origin)}} {{q(store)}}
            git --git-dir={{q(store)}} remote set-url origin {{q(VolumeRetirementFixture.OriginUrl)}}
            rm -f -- {{q(Path.Combine(store, "HEAD"))}}
            ln -s refs/heads/main {{q(Path.Combine(store, "HEAD"))}}
            test -L {{q(Path.Combine(store, "HEAD"))}}
            oid=$(git --git-dir={{q(store)}} -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree 'HEAD^{tree}' -m private)
            git --git-dir={{q(store)}} update-ref HEAD "$oid"
            test "$(git --git-dir={{q(store)}} rev-parse --is-bare-repository)" = true
            if git --git-dir={{q(origin)}} cat-file -e "$oid^{commit}" 2>/dev/null; then exit 1; fi
            """);
        planted.Exit.ShouldBe(0, planted.Output);
        await fixture.Git(outer, "remote", "set-url", "origin", VolumeRetirementFixture.OriginUrl);
        var proof = await fixture.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        if (onTmp)
        {
            var run = await fixture.Preview(proof);
            run.Exit.ShouldBe(2, run.Output);
            run.Output.ShouldContain("audit check=git-dir-layout status=0 repo=/tmp/linked/HEAD", customMessage: run.Output);
            run.Output.ShouldContain("RecycleGitAuditUnknown");
            run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        }
        else
        {
            var run = await fixture.Audit(proof);
            run.Exit.ShouldBe(2, run.Output);
            run.Output.ShouldContain("repo=repos/linked", customMessage: run.Output);
            run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        }
    }

    // CARD-2801. HEAD plus commondir inside a checkout's .git/hooks is a store
    // on the temp volume too. Work already refuses that shape.
    [Test]
    public async Task Tmp_checkout_refuses_a_split_store_under_git_hooks()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        var tmp = Path.Combine(VolumeRetirementFixture.TmpMount(host), "checkout");
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "./tmp/checkout", origin);
        Directory.Move(outer, tmp);
        await fixture.Git(tmp, "remote", "set-url", "origin", VolumeRetirementFixture.OriginUrl);
        var donor = Path.Combine(host.Root, "donor");
        var q = VolumeRetirementFixture.Quote;
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git init -q -b main {{q(donor)}}
            git -C {{q(donor)}} config user.name Someone
            git -C {{q(donor)}} config user.email someone@example.invalid
            printf 'private\n' > {{q(Path.Combine(donor, "private.txt"))}}
            git -C {{q(donor)}} add private.txt
            git -C {{q(donor)}} -c commit.gpgsign=false commit -qm private
            git_dir={{q(Path.Combine(tmp, ".git"))}}
            mkdir -p -- "$git_dir/hooks/store" "$git_dir/hooks/real"
            cp -a -- {{q(Path.Combine(donor, ".git", "objects"))}} "$git_dir/hooks/real/objects"
            cp -a -- {{q(Path.Combine(donor, ".git", "refs"))}} "$git_dir/hooks/real/refs"
            cp -a -- {{q(Path.Combine(donor, ".git", "config"))}} "$git_dir/hooks/real/config"
            cp -a -- {{q(Path.Combine(donor, ".git", "HEAD"))}} "$git_dir/hooks/store/HEAD"
            printf '../real\n' > "$git_dir/hooks/store/commondir"
            test ! -L "$git_dir/hooks/store/HEAD"
            test -f "$git_dir/hooks/store/HEAD"
            oid=$(git --git-dir="$git_dir/hooks/store" rev-parse HEAD)
            if git --git-dir="$git_dir" cat-file -e "$oid^{commit}" 2>/dev/null; then exit 1; fi
            """);
        planted.Exit.ShouldBe(0, planted.Output);
        var proof = await fixture.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        var run = await fixture.Preview(proof);
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain("audit check=git-dir-shape status=0 repo=/tmp/checkout/.git/hooks/store", customMessage: run.Output);
        run.Output.ShouldContain("RecycleGitAuditUnknown");
        run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
    }

    // CARD-2794. A private store under refs/ or logs/refs/ of a selector-evidence
    // repository is another store. Both audit versions refuse it.
    [Test]
    [Arguments("refs/x", false)]
    [Arguments("logs/refs/x", false)]
    [Arguments("refs/x", true)]
    [Arguments("logs/refs/x", true)]
    public async Task Selector_evidence_store_under_refs_or_logs_refuses(string location, bool main)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        var nested = Path.Combine(outer, ".antiphon", "selector-evidence", "f");
        var donor = Path.Combine(host.Root, "donor");
        var store = Path.Combine(nested, ".git", location);
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "repos/outer", origin);
        var q = VolumeRetirementFixture.Quote;
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git init -q -b main {{q(nested)}}
            git -C {{q(nested)}} -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false commit --allow-empty -qm fixture
            git init -q -b main {{q(donor)}}
            git -C {{q(donor)}} config user.name Fixture
            git -C {{q(donor)}} config user.email fixture@example.invalid
            printf 'private\n' > {{q(Path.Combine(donor, "private.txt"))}}
            git -C {{q(donor)}} add private.txt
            git -C {{q(donor)}} -c commit.gpgsign=false commit -qm private
            mkdir -p -- {{q(store)}}
            cp -a -- {{q(Path.Combine(donor, ".git", "HEAD"))}} {{q(Path.Combine(donor, ".git", "objects"))}} {{q(Path.Combine(donor, ".git", "refs"))}} {{q(Path.Combine(donor, ".git", "config"))}} {{q(store)}}/
            oid=$(git --git-dir={{q(store)}} commit-tree 'HEAD^{tree}' -p HEAD -m private)
            git --git-dir={{q(store)}} update-ref HEAD "$oid"
            test -d {{q(Path.Combine(store, "objects"))}}
            test -f {{q(Path.Combine(store, "HEAD"))}}
            if git --git-dir={{q(origin)}} cat-file -e "$oid^{commit}" 2>/dev/null; then exit 1; fi
            if git -C {{q(outer)}} cat-file -e "$oid^{commit}" 2>/dev/null; then exit 1; fi
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        var run = await fixture.Audit(new(0, "", "", ""), inventory: true,
            beforeInventoryClock: main ? "unset C1609_CONTENT_V2" : null);
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain(
            $"audit check=git-dir-shape status=0 repo=repos/outer/.antiphon/selector-evidence/f/.git/{location} reason=layout",
            customMessage: run.Output);
        run.Output.ShouldContain("RecycleGitAuditUnknown");
    }

    // CARD-2801. Main's search for HEAD inside a registered tmp checkout must
    // see a symlink. An ignored bare store there refuses git-dir-shape.
    [Test]
    public async Task V1_tmp_checkout_refuses_a_linked_head_in_an_ignored_store()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        var tmp = VolumeRetirementFixture.TmpMount(host);
        var checkout = Path.Combine(tmp, "w");
        var store = Path.Combine(checkout, ".antiphon", "linked");
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "repos/outer", origin);
        var q = VolumeRetirementFixture.Quote;
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            canon=$(readlink -e -- {{q(tmp)}})
            test "$canon" = {{q(tmp)}}
            git -C {{q(outer)}} worktree add -q --detach {{q(checkout)}}
            test "$(tr -d '\n' < {{q(Path.Combine(outer, ".git", "worktrees", "w", "gitdir"))}})" = {{q(checkout + "/.git")}}
            git clone -q --bare {{q(origin)}} {{q(store)}}
            rm -f -- {{q(Path.Combine(store, "HEAD"))}}
            ln -s refs/heads/main {{q(Path.Combine(store, "HEAD"))}}
            oid=$(git --git-dir={{q(store)}} -c user.name=Fixture -c user.email=fixture@example.invalid commit-tree 'HEAD^{tree}' -m private)
            git --git-dir={{q(store)}} update-ref HEAD "$oid"
            test -L {{q(Path.Combine(store, "HEAD"))}}
            test "$(git --git-dir={{q(store)}} rev-parse --is-bare-repository)" = true
            if git --git-dir={{q(origin)}} cat-file -e "$oid^{commit}" 2>/dev/null; then exit 1; fi
            """);
        planted.Exit.ShouldBe(0, planted.Output);
        var run = await fixture.Audit(new(0, "", "", ""), beforeInventoryClock:
            "unset C1609_CONTENT_V2\nrunner_tmp=" + q(tmp) + "\nC1008_TMP_MOUNT=\"$runner_tmp\"");
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain("audit check=git-dir-shape status=0 repo=/tmp/w/.antiphon/linked", customMessage: run.Output);
        run.Output.ShouldContain("RecycleGitAuditUnknown");
        run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
    }

    // CARD-2794. Parentheses hide a token from the component check. The
    // diagnosis still prints REDACTED after the safe-character reduction.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Unreadable_parenthesized_token_directory_is_redacted(bool main)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "repos/outer", origin);
        var hidden = Path.Combine(outer, "(ghp_abcdef)");
        var q = VolumeRetirementFixture.Quote;
        try
        {
            var setup = await VolumeRetirementFixture.Bash($"""
                set -euo pipefail
                mkdir -p -- {q(hidden)}
                chmod 000 -- {q(hidden)}
                """);
            setup.Exit.ShouldBe(0, setup.Output);
            var run = await fixture.Audit(new(0, "", "", ""), inventory: true,
                beforeInventoryClock: main ? "unset C1609_CONTENT_V2" : null);
            run.Exit.ShouldBe(2, run.Output);
            run.Output.ShouldContain("audit check=find-repositories status=1 repo=repos/outer/REDACTED reason=unreadable-1", customMessage: run.Output);
            run.Output.ShouldNotContain("ghp_");
            run.Output.ShouldContain("RecycleGitAuditUnknown");
        }
        finally
        {
            if (Directory.Exists(hidden))
            {
                var restored = await VolumeRetirementFixture.Bash($"""
                    set -euo pipefail
                    chmod 755 -- {q(hidden)}
                    """);
                restored.Exit.ShouldBe(0, restored.Output);
            }
        }
    }

    [Test]
    public async Task Tmp_orphan_with_uncommitted_content_refuses_retirement()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (repo, scratch) = await SeedNestedScratch(host, "dirty");
        Directory.Move(Path.Combine(repo, ".git", "worktrees", "cp11-wt"), Path.Combine(host.Root, "removed-admin"));
        File.Exists(Path.Combine(scratch, ".git")).ShouldBeTrue();
        var run = await VolumeRetirementFixture.Preview(host);
        run.Exit.ShouldBe(2, run.Output);
        run.Output.ShouldContain("RecycleGitAuditUnknown");
        run.Output.ShouldContain("repo=/tmp/" + NestedScratchPath);
        run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        host.Removed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("published")]
    [Arguments("unpublished")]
    [Arguments("bare")]
    [Arguments("absent-work")]
    public async Task Tmp_repository_needs_its_own_publication_proof(string shape)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (bare, outer) = await repositories.CopyInto(host);
        var tmp = Path.Combine(VolumeRetirementFixture.TmpMount(host), "standalone");
        const string relative = "./tmp/standalone";
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, relative, bare);
        Directory.Move(outer, tmp);
        if (shape == "bare")
        {
            var copy = Path.Combine(host.Root, "checkout");
            Directory.Move(tmp, copy);
            await fixture.Git(host.Root, "clone", "-q", "--bare", copy, tmp);
        }
        if (shape == "absent-work") host.Docker["volumes"]!.AsObject().Remove("antiphon-runner-temp_work");
        await fixture.Git(tmp, "remote", "set-url", "origin", VolumeRetirementFixture.OriginUrl);
        if (shape == "unpublished") await fixture.Git(tmp, "commit", "--allow-empty", "-qm", "private");
        var head = await fixture.Git(tmp, "rev-parse", "HEAD");
        var proof = await fixture.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        var run = await fixture.Preview(proof);
        if (shape == "unpublished")
        {
            run.Exit.ShouldBe(2, run.Output);
            run.Output.ShouldContain("RecycleUnpublishedWork");
            run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        }
        else
        {
            run.Exit.ShouldBe(0, run.Output);
            run.Output.ShouldContain($"C1609_PROVED_OBJECT repo={relative} object={head} type=commit");
            run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        }
        run.Output.ShouldContain($"C1008_PRIVATE_ORIGIN repo={relative} origin={VolumeRetirementFixture.OriginUrl} ");
        host.Removed.ShouldBeEmpty();
    }

    // CARD-2764 D-1. consider_gitdir does not open these admin directories, and a
    // HEAD under the registered bare repository was treated as its own pseudoref.
    // D-1b: HEAD plus commondir is that store too, except exactly <bare>/worktrees/<id>.
    [Test]
    public async Task Tmp_published_bare_repository_refuses_a_hidden_store()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var (origin, outer) = await repositories.CopyInto(host);
        var tmp = Path.Combine(VolumeRetirementFixture.TmpMount(host), "b");
        const string relative = "./tmp/b";
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, relative, origin);
        var copy = Path.Combine(host.Root, "checkout");
        Directory.Move(outer, copy);
        await fixture.Git(host.Root, "clone", "-q", "--bare", copy, tmp);
        await fixture.Git(tmp, "remote", "set-url", "origin", VolumeRetirementFixture.OriginUrl);
        var head = await fixture.Git(tmp, "rev-parse", "HEAD");
        var donor = Path.Combine(host.Root, "donor");
        var q = VolumeRetirementFixture.Quote;
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git init -q -b main {{q(donor)}}
            git -C {{q(donor)}} config user.name Someone
            git -C {{q(donor)}} config user.email someone@example.invalid
            printf 'private\n' > {{q(Path.Combine(donor, "private.txt"))}}
            git -C {{q(donor)}} add private.txt
            git -C {{q(donor)}} -c commit.gpgsign=false commit -qm private
            """);
        planted.Exit.ShouldBe(0, planted.Output);
        var proof = await fixture.WriteProof();
        proof.Exit.ShouldBe(0, proof.Output);
        var clean = await fixture.Preview(proof);
        clean.Exit.ShouldBe(0, clean.Output);
        clean.Output.ShouldContain($"C1609_PROVED_OBJECT repo={relative} object={head} type=commit");
        clean.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        host.Removed.ShouldBeEmpty();

        foreach (var folder in new[] { "hooks", "objects", "branches", "rr-cache", "antiphon" })
        {
            var store = Path.Combine(tmp, folder, "store");
            var moved = await VolumeRetirementFixture.Bash($$"""
                set -euo pipefail
                b={{q(tmp)}}
                for name in hooks objects branches rr-cache antiphon; do rm -rf -- "$b/$name/store"; done
                mkdir -p -- "$b/{{folder}}"
                cp -a -- {{q(Path.Combine(donor, ".git"))}} {{q(store)}}
                bare=$(git config --file {{q(Path.Combine(store, "config"))}} --bool core.bare 2>/dev/null || true)
                test "$bare" != true
                oid=$(git --git-dir={{q(store)}} rev-parse HEAD)
                if git --git-dir={{q(tmp)}} cat-file -e "$oid^{commit}" 2>/dev/null; then
                    printf 'hidden commit is already published\n'
                    exit 1
                fi
                """);
            moved.Exit.ShouldBe(0, folder + "; " + moved.Output);
            var run = await fixture.Preview(proof);
            run.Exit.ShouldBe(2, folder + "; " + run.Output);
            run.Output.ShouldContain("audit check=git-dir-shape status=0 repo=/tmp/b/" + folder + "/store", customMessage: run.Output);
            run.Output.ShouldContain("RecycleGitAuditUnknown");
            run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
            host.Removed.ShouldBeEmpty();
        }

        var lone = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            b={{q(tmp)}}
            for name in hooks objects branches rr-cache antiphon; do rm -rf -- "$b/$name/store"; done
            printf 'ref: refs/heads/main\n' > "$b/hooks/HEAD"
            """);
        lone.Exit.ShouldBe(0, lone.Output);
        var headOnly = await fixture.Preview(proof);
        headOnly.Exit.ShouldBe(0, headOnly.Output);
        headOnly.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        headOnly.Output.ShouldNotContain("check=git-dir-shape");
        host.Removed.ShouldBeEmpty();

        var wt = Path.Combine(VolumeRetirementFixture.TmpMount(host), "wt");
        var registered = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            b={{q(tmp)}}
            wt={{q(wt)}}
            rm -f -- "$b/hooks/HEAD"
            rm -rf -- "$wt" "$b/worktrees"
            git --git-dir="$b" worktree add -q --detach "$wt" main
            test -d "$b/worktrees/wt"
            test -f "$b/worktrees/wt/commondir"
            # The helper bind-mounts this volume at /runner-tmp and keeps its own
            # /tmp empty. The forward record stays the runner path. The back
            # pointer has to be the helper path so readlink -e matches the admin.
            printf '%s\n' '/tmp/wt/.git' > "$b/worktrees/wt/gitdir"
            printf '%s\n' 'gitdir: /runner-tmp/b/worktrees/wt' > "$wt/.git"
            test "$(git --git-dir="$b/worktrees/wt" rev-parse HEAD)" = "$(git --git-dir="$b" rev-parse HEAD)"
            """);
        registered.Exit.ShouldBe(0, registered.Output);
        var registeredRun = await fixture.Preview(proof);
        registeredRun.Exit.ShouldBe(0, registeredRun.Output);
        registeredRun.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        registeredRun.Output.ShouldNotContain("check=git-dir-shape");
        host.Removed.ShouldBeEmpty();

        var movedAdmin = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            b={{q(tmp)}}
            wt={{q(wt)}}
            git --git-dir="$b/worktrees/wt" --work-tree="$wt" -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false commit --allow-empty -qm 'hidden worktree'
            oid=$(git --git-dir="$b/worktrees/wt" rev-parse HEAD)
            main=$(git --git-dir="$b" rev-parse refs/heads/main)
            test "$oid" != "$main"
            if git --git-dir="$b" merge-base --is-ancestor "$oid" "$main"; then
                printf 'hidden worktree commit is already published\n'
                exit 1
            fi
            rm -rf -- "$wt"
            mkdir -p -- "$b/hooks"
            mv -- "$b/worktrees/wt" "$b/hooks/adm"
            printf '%s\n' "$b" > "$b/hooks/adm/commondir"
            test "$(git --git-dir="$b/hooks/adm" rev-parse HEAD)" = "$oid"
            printf '%s\n' '/tmp/b' > "$b/hooks/adm/commondir"
            """);
        movedAdmin.Exit.ShouldBe(0, movedAdmin.Output);
        var movedRun = await fixture.Preview(proof);
        movedRun.Exit.ShouldBe(2, movedRun.Output);
        movedRun.Output.ShouldContain("audit check=git-dir-shape status=0 repo=/tmp/b/hooks/adm", customMessage: movedRun.Output);
        movedRun.Output.ShouldContain("RecycleGitAuditUnknown");
        movedRun.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        host.Removed.ShouldBeEmpty();

        var split = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            b={{q(tmp)}}
            rm -rf -- "$b/hooks/adm" "$b/hooks/store" "$b/hooks/real" "$b/worktrees"
            mkdir -p -- "$b/hooks/store" "$b/hooks/real"
            cp -a -- {{q(Path.Combine(donor, ".git", "objects"))}} "$b/hooks/real/objects"
            cp -a -- {{q(Path.Combine(donor, ".git", "refs"))}} "$b/hooks/real/refs"
            cp -a -- {{q(Path.Combine(donor, ".git", "config"))}} "$b/hooks/real/config"
            test ! -e "$b/hooks/real/HEAD"
            cp -a -- {{q(Path.Combine(donor, ".git", "HEAD"))}} "$b/hooks/store/HEAD"
            cp -a -- {{q(Path.Combine(donor, ".git", "index"))}} "$b/hooks/store/index"
            # A symlink under the bare repository is already git-dir-layout.
            # A regular commondir file is the shape that still reaches Ready.
            printf '../real\n' > "$b/hooks/store/commondir"
            oid=$(git --git-dir="$b/hooks/store" rev-parse HEAD)
            if git --git-dir="$b" cat-file -e "$oid^{commit}" 2>/dev/null; then
                printf 'split store commit is already in the bare repository\n'
                exit 1
            fi
            """);
        split.Exit.ShouldBe(0, split.Output);
        var splitRun = await fixture.Preview(proof);
        splitRun.Exit.ShouldBe(2, splitRun.Output);
        splitRun.Output.ShouldContain("audit check=git-dir-shape status=0 repo=/tmp/b/hooks/store", customMessage: splitRun.Output);
        splitRun.Output.ShouldContain("RecycleGitAuditUnknown");
        splitRun.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        host.Removed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("exact")]
    [Arguments("dirty")]
    [Arguments("foreign")]
    [Arguments("elsewhere")]
    [Arguments("symlink")]
    public async Task Tmp_fixture_waiver_requires_location_and_local_proof(string shape)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        var root = VolumeRetirementFixture.TmpMount(host);
        var prefix = shape == "elsewhere" ? "other/c1545-projects-" : "c1545-projects-";
        var relative = prefix + Guid.NewGuid().ToString("N") + "/repository with spaces";
        var repo = Path.Combine(root, relative);
        var seed = await SeedFixtureRepo(repo, shape == "foreign" ? "Someone" : "Fixture", "fixture@example.invalid", 1);
        seed.Exit.ShouldBe(0, seed.Output);
        if (shape == "dirty") await File.WriteAllTextAsync(Path.Combine(repo, "untracked"), "retain");
        if (shape == "symlink")
        {
            var target = Path.Combine(host.Root, "outside");
            Directory.Move(Path.Combine(repo, ".git"), target);
            Directory.CreateSymbolicLink(Path.Combine(repo, ".git"), target);
        }
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, "unused", "");
        var run = await fixture.Audit(new(0, "", "", ""), beforeInventoryClock:
            $"runner_tmp={VolumeRetirementFixture.Quote(root)}\nC1008_TMP_MOUNT=\"$runner_tmp\"");
        if (shape == "exact")
        {
            run.Exit.ShouldBe(0, run.Output);
            run.Output.ShouldContain("disposable-fixture classifier=v1 path=/tmp/" + relative + " commit=");
        }
        else
        {
            run.Exit.ShouldNotBe(0, run.Output);
            run.Output.ShouldContain(shape switch
            {
                "dirty" => "RecycleWorktreeDirty",
                "foreign" => "reason=author",
                "elsewhere" => "reason=no-remote-unclassified",
                "symlink" => "check=dot-git",
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            }, customMessage: run.Output);
            run.Output.ShouldNotContain("disposable-fixture classifier=v1");
        }
    }

    [Test]
    [Arguments("audit-helper-missing", "missing-executable:audit-helper-missing")]
    [Arguments("SENTINEL_PASSWORD", "redacted")]
    public async Task Nested_scratch_status_failure_reports_safe_stderr(string program, string expected)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await SeedNestedScratch(fixture);
        var bin = Directory.CreateDirectory(Path.Combine(fixture.Root, "preview-bin")).FullName;
        await FixtureExecutable.WriteAsync(Path.Combine(bin, "git"), $$"""
            #!/bin/bash
            case " $* " in
                *"/scratchpad/cp11-wt status "*) ;;
                *) export PATH="${PATH#*:}"; exec git "$@" ;;
            esac
            printf '%s\n' 'sh: 1: {{program}}: not found' >&2
            printf '%s\n' 'fatal: https://fixture-user:SENTINEL_PASSWORD@fixture.invalid/' >&2
            printf '%4096s\n' 'SENTINEL_TAIL' >&2
            exit 127
            """ + "\n");

        var run = await VolumeRetirementFixture.Preview(fixture);
        var diagnosis = Diagnosis(run.Output);
        run.Exit.ShouldBe(2, run.Output);
        diagnosis.ShouldBe($"RecycleGitAuditUnknown audit check=worktree-status status=127 repo=/tmp/{NestedScratchPath} stderr={expected}", run.Output);
        run.Output.ShouldNotContain("SENTINEL_PASSWORD");
        run.Output.ShouldNotContain("SENTINEL_TAIL");
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("fsmonitor")]
    [Arguments("filter")]
    public async Task Nested_scratch_audit_does_not_execute_repository_commands(string vector)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (repo, scratch) = await SeedNestedScratch(fixture);
        var marker = Path.Combine(fixture.Root, "repository-program-ran");
        var program = Path.Combine(fixture.Root, "repository-program");
        await FixtureExecutable.WriteAsync(program, "#!/bin/bash\nprintf invoked >> " +
            VolumeRetirementFixture.Quote(marker) + "\ncat\n");
        var q = VolumeRetirementFixture.Quote;
        var setupScript = vector == "fsmonitor"
            ? $"git -C {q(repo)} config core.fsmonitor {q(program)}"
            : $"""
              git -C {q(repo)} config filter.witness.clean {q(program)}
              git -C {q(repo)} config filter.witness.required true
              mkdir -p {q(Path.Combine(repo, ".git", "info"))}
              printf 'readme.txt filter=witness\n' > {q(Path.Combine(repo, ".git", "info", "attributes"))}
              touch -m -t 200001010000 {q(Path.Combine(scratch, "readme.txt"))}
              """;
        var setup = await VolumeRetirementFixture.Bash("set -e\n" + setupScript);
        setup.Exit.ShouldBe(0, setup.Output);

        var run = await VolumeRetirementFixture.Preview(fixture);
        File.Exists(marker).ShouldBeFalse("repository-configured " + vector + " ran in the audit; " + run.Output);
        run.Exit.ShouldBe(0, run.Output);
        run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("published", "Ready")]
    [Arguments("dirty", "RecycleWorktreeDirty")]
    [Arguments("unpublished", "RecycleUnpublishedWork")]
    [Arguments("reflog", "RecycleUnpublishedWork")]
    public async Task Nested_scratch_requires_clean_content_and_published_recovery_tips(string vector, string expected)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await SeedNestedScratch(fixture, vector);
        var run = await VolumeRetirementFixture.Preview(fixture);
        if (vector == "published")
        {
            run.Exit.ShouldBe(0, run.Output);
            run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        }
        else
        {
            run.Exit.ShouldBe(2, run.Output);
            run.Output.ShouldContain("DIAGNOSIS=" + expected);
            run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
            if (vector == "dirty") run.Output.ShouldContain("repo=/tmp/" + NestedScratchPath);
        }
        fixture.Removed.ShouldBeEmpty();
    }

    private async Task<(string Repo, string Scratch)> SeedNestedScratch(C1008HostFixture fixture, string vector = "published")
    {
        var (_, repo) = await repositories.CopyInto(fixture);
        var mount = VolumeRetirementFixture.TmpMount(fixture);
        var scratch = Path.Combine(mount, NestedScratchPath);
        var q = VolumeRetirementFixture.Quote;
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git -C {{q(repo)}} worktree add -q --detach {{q(scratch)}}
            case {{q(vector)}} in
                dirty) printf 'dirty\n' >> {{q(Path.Combine(scratch, "readme.txt"))}} ;;
                unpublished|reflog)
                    git -C {{q(scratch)}} commit --allow-empty -qm 'unpublished scratch'
                    if [ {{q(vector)}} = reflog ]; then
                        git -C {{q(scratch)}} checkout -q --detach HEAD^
                    else
                        # Leave this commit reachable only through the detached HEAD.
                        rm -f -- {{q(Path.Combine(repo, ".git", "worktrees", "cp11-wt", "logs", "HEAD"))}}
                    fi ;;
            esac
            printf '%s\n' {{q("/tmp/" + NestedScratchPath + "/.git")}} > {{q(Path.Combine(repo, ".git", "worktrees", "cp11-wt", "gitdir"))}}
            printf '%s\n' 'gitdir: /work/repos/outer/.git/worktrees/cp11-wt' > {{q(Path.Combine(scratch, ".git"))}}
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        return (repo, scratch);
    }

    [Test]
    [Arguments("ignored", "Ready")]
    [Arguments("linked", "Ready")]
    [Arguments("outside", "RecycleGitAuditUnknown")]
    [Arguments("remote", "RecycleGitAuditUnknown")]
    [Arguments("named-remote", "RecycleGitAuditUnknown")]
    [Arguments("not-ignored", "RecycleGitAuditUnknown")]
    [Arguments("dirty", "RecycleWorktreeDirty")]
    [Arguments("unpublished", "RecycleUnpublishedWork")]
    public async Task Selector_fixture_requires_ignored_scratch_no_remote_and_safe_parent(string vector, string expected)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        if (vector == "linked")
        {
            var linked = Path.Combine(VolumeRetirementFixture.WorkMount(fixture), "worktrees", "task-selector");
            var link = await VolumeRetirementFixture.Bash("git -C " + VolumeRetirementFixture.Quote(outer) +
                " worktree add -q --detach " + VolumeRetirementFixture.Quote(linked) + " HEAD");
            link.Exit.ShouldBe(0, link.Output);
            // The helper reads the volume at /work, like the real runner. Rewrite
            // only this fixture's pointers before entering its private namespace.
            var pointer = Path.Combine(linked, ".git");
            var value = await File.ReadAllTextAsync(pointer);
            var admin = value["gitdir: ".Length..].Trim();
            var work = VolumeRetirementFixture.WorkMount(fixture);
            await File.WriteAllTextAsync(pointer, value.Replace(work, "/work", StringComparison.Ordinal));
            var backPointer = Path.Combine(admin, "gitdir");
            await File.WriteAllTextAsync(backPointer, (await File.ReadAllTextAsync(backPointer)).Replace(work, "/work", StringComparison.Ordinal));
            outer = linked;
        }
        var nested = Path.Combine(outer, vector == "outside" ? "other-scratch" : ".antiphon/selector-evidence/x/fixtures/y");
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git init -q -b main {{VolumeRetirementFixture.Quote(nested)}}
            git -C {{VolumeRetirementFixture.Quote(nested)}} -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false commit --allow-empty -qm fixture
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        if (vector == "remote" || vector == "named-remote")
        {
            var remote = await VolumeRetirementFixture.Bash("git -C " + VolumeRetirementFixture.Quote(nested) +
                " remote add " + (vector == "remote" ? "origin" : "backup") + " " +
                VolumeRetirementFixture.Quote(Path.Combine(fixture.Root, "absent-origin.git")));
            remote.Exit.ShouldBe(0, remote.Output);
        }
        if (vector == "dirty") await File.AppendAllTextAsync(Path.Combine(outer, "readme.txt"), "dirty\n");
        if (vector == "unpublished" || vector == "not-ignored")
        {
            if (vector == "not-ignored") await File.WriteAllTextAsync(Path.Combine(outer, ".gitignore"), "");
            var change = await VolumeRetirementFixture.Bash("git -C " + VolumeRetirementFixture.Quote(outer) +
                " -c commit.gpgsign=false commit -qam change --allow-empty" +
                (vector == "not-ignored" ? " && git -C " + VolumeRetirementFixture.Quote(outer) + " push -q origin HEAD" : ""));
            change.Exit.ShouldBe(0, change.Output);
        }
        var preview = await VolumeRetirementFixture.Preview(fixture);
        var text = preview.Output + await VolumeRetirementFixture.AuditText(fixture);
        fixture.Removed.ShouldBeEmpty();
        if (expected == "Ready")
        {
            preview.Exit.ShouldBe(0, text);
            text.ShouldContain(VolumeRetirementFixture.ReadyMarker);
            text.ShouldContain("disposable-fixture classifier=selector-evidence-v1");
        }
        else
        {
            preview.Exit.ShouldBe(2, text);
            text.ShouldContain(expected);
            text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Selector_fixture_with_indirect_git_directory_requires_publication_proof(bool symlink)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        const string relative = ".antiphon/selector-evidence/x/fixtures/y";
        var nested = Path.Combine(outer, relative);
        var quoted = VolumeRetirementFixture.Quote(nested);
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git init -q -b main {{quoted}}
            git -C {{quoted}} -c user.name=Fixture -c user.email=fixture@example.invalid -c commit.gpgsign=false commit --allow-empty -qm fixture
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        var dotGit = Path.Combine(nested, ".git");
        const string admin = ".fixture-admin";
        var adminPath = Path.Combine(nested, admin);
        Directory.Move(dotGit, adminPath);
        // Keep the common directory within the fixture so its audit path identifies the
        // nested checkout. Exclude the directory from the checkout's status.
        var info = Directory.CreateDirectory(Path.Combine(adminPath, "info"));
        await File.AppendAllTextAsync(Path.Combine(info.FullName, "exclude"), "\n/.fixture-admin/\n");
        if (symlink)
            Directory.CreateSymbolicLink(dotGit, admin);
        else
            await File.WriteAllTextAsync(dotGit, $"gitdir: {admin}\n");

        var preview = await VolumeRetirementFixture.Preview(fixture);
        var output = preview.Output + await VolumeRetirementFixture.AuditText(fixture);
        preview.Exit.ShouldBe(2, output);
        output.ShouldContain("RecycleGitAuditUnknown");
        output.ShouldContain("repo=repos/outer/" + relative);
        output.ShouldNotContain("disposable-fixture classifier=selector-evidence-v1");
        output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Selector_fixture_cannot_use_disposable_seed_parent_as_publication_proof()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        var seed = Path.Combine(outer, ".antiphon/test-output/card-1605/template");
        var template = await SeedTemplate(seed, "exact");
        template.Exit.ShouldBe(0, template.Output);
        var nested = Path.Combine(seed, ".antiphon/selector-evidence/x/fixtures/y");
        var setup = await VolumeRetirementFixture.Bash("git init -q " + VolumeRetirementFixture.Quote(nested));
        setup.Exit.ShouldBe(0, setup.Output);
        var preview = await VolumeRetirementFixture.Preview(fixture);
        var text = preview.Output + await VolumeRetirementFixture.AuditText(fixture);
        preview.Exit.ShouldBe(2, text);
        text.ShouldContain("RecycleGitAuditUnknown");
        text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Current_tooling_and_missing_history_do_not_block()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var probe = "\n" + VolumeRetirementFixture.ShellProbe;
        using var missingHistory = new C1008HostFixture(main: false);
        var unpinned = await missingHistory.Run("retire-temp-runner", probe, dryRun: true);
        unpinned.Exit.ShouldBe(0, "c1609-c1: unpinned preview reaches the current entry; " + unpinned.Output);
        unpinned.Output.ShouldContain("C1609_TOOLING protocol=2 policy=1");
        unpinned.Output.ShouldContain("auditPending=false");
        unpinned.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        missingHistory.Removed.ShouldBeEmpty();

        using var missingStack = new C1008HostFixture(main: false);
        await File.WriteAllTextAsync(Path.Combine(missingStack.Root, "temp.env"), "");
        var stack = await missingStack.Run("retire-temp-runner", probe, dryRun: true);
        stack.Exit.ShouldBe(0, "c1609-c1: an empty temp.env is not the content gate; " + stack.Output);
        stack.Output.ShouldNotContain("TempStackMissing");
        stack.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        missingStack.Removed.ShouldBeEmpty();

        using var conflicting = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.RetainPreviewImage(conflicting);
        var seedPath = Path.Combine(conflicting.Root, "server", "temp-container-retirement",
            VolumeRetirementFixture.AppliedCleanup + ".json");
        var seed = JsonNode.Parse(await File.ReadAllTextAsync(seedPath))!.AsObject();
        ReplaceReceipt(conflicting, seed, "c99400000000000000000000000000000011",
            "f84228f2bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "sha256:" + new string('4', 64));
        ReplaceReceipt(conflicting, seed, "c99400000000000000000000000000000012",
            "dddddddddddddddddddddddddddddddddddddddd", "sha256:" + new string('e', 64), append: true);
        var conflict = await conflicting.Run("retire-temp-runner", probe, dryRun: true);
        conflict.Exit.ShouldBe(0, "c1609-c1: conflicting old images warn and still prove content; " + conflict.Output);
        conflict.Output.ShouldContain("C1609_TOOLING protocol=2 policy=1");
        conflict.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        conflicting.Removed.ShouldBeEmpty();

        using var missingRuntime = new C1008HostFixture(main: false);
        missingRuntime.Docker["fault"] = "image-inspect-error";
        var runtime = await missingRuntime.Run("retire-temp-runner");
        runtime.Exit.ShouldBe(2, "c1609-c1: a missing current image refuses; " + runtime.Output);
        missingRuntime.Removed.ShouldBeEmpty();
        runtime.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);

        // A current compatible runtime can differ from every creating build.
        // The helper must use that descriptor, never the old receipt or -Sha.
        using var current = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.RetainPreviewImage(current);
        var currentImage = "sha256:" + new string('e', 64);
        var descriptor = Path.Combine(current.Root, "server", "audit-current.json");
        await File.WriteAllTextAsync(descriptor,
            "{\"image\":\"" + currentImage + "\",\"policyVersion\":1,\"protocol\":2,\"schema\":1}");
        var selected = await current.Run("retire-temp-runner", probe, dryRun: true);
        selected.Exit.ShouldBe(0, "c1609 current compatible tooling; " + selected.Output);
        selected.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        var helper = current.Trace.Where(a => a.Length > 0 && a[0] == "run").Last();
        helper[Array.IndexOf(helper, "-c") - 1].ShouldBe(currentImage,
            "current descriptor, independent of historical cleanup image and caller SHA");
        current.Removed.ShouldBeEmpty();

        foreach (var fault in new[] { "missing", "duplicate", "policy", "writable", "symlink" })
        {
            using var invalid = new C1008HostFixture(main: false);
            var path = Path.Combine(invalid.Root, "server", "audit-current.json");
            if (fault == "missing") File.Delete(path);
            if (fault == "duplicate") await File.WriteAllTextAsync(path,
                "{\"image\":\"" + currentImage + "\",\"policyVersion\":0,\"policyVersion\":1,\"protocol\":2,\"schema\":1}");
            if (fault == "policy") await File.WriteAllTextAsync(path,
                "{\"image\":\"" + currentImage + "\",\"policyVersion\":99,\"protocol\":2,\"schema\":1}");
            if (fault == "writable") File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherWrite);
            if (fault == "symlink")
            {
                File.Move(path, path + ".real");
                File.CreateSymbolicLink(path, path + ".real");
            }
            var refusedRuntime = await invalid.Run("retire-temp-runner", probe, dryRun: true);
            refusedRuntime.Exit.ShouldBe(2, "c1609 current runtime must refuse " + fault + "; " + refusedRuntime.Output);
            refusedRuntime.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
            invalid.Removed.ShouldBeEmpty();
            invalid.Trace.Any(a => a.Length > 0 && a[0] == "run").ShouldBeFalse("invalid current runtime starts no helper");
        }

        var admitted =
            unpinned.Output.Contains(VolumeRetirementFixture.ReadyMarker, StringComparison.Ordinal) &&
            stack.Output.Contains(VolumeRetirementFixture.ReadyMarker, StringComparison.Ordinal) &&
            conflict.Output.Contains(VolumeRetirementFixture.ReadyMarker, StringComparison.Ordinal);
        admitted.ShouldBeTrue(
            "missing or conflicting history must admit a current Ready proof; base kept the old binding. " +
            "unpinned=" + VolumeRetirementFixture.Truncate(unpinned.Output) +
            " stack=" + VolumeRetirementFixture.Truncate(stack.Output) +
            " conflict=" + VolumeRetirementFixture.Truncate(conflict.Output));
    }

    [Test]
    public async Task State_credentials_refuse_before_removal()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var credential = Path.Combine(VolumeRetirementFixture.StateMount(fixture), "auth.json");
        await File.WriteAllTextAsync(credential, "{\"kind\":\"process-marker\"}\n");
        var run = await fixture.Run("retire-temp-runner");
        var state = "antiphon-runner-temp_runner-state";
        var removed = fixture.Removed.Contains(state);
        var refused = run.Exit != 0 && !removed &&
            run.Output.Contains("reason=state-credential", StringComparison.Ordinal);
        refused.ShouldBeTrue(
            "state credentials must refuse with zero removes; the work-only audit permitted removal. " +
            "exit=" + run.Exit + " removed=[" + string.Join(",", fixture.Removed) + "] out=" +
            VolumeRetirementFixture.Truncate(run.Output));

        using var unreadable = new C1008HostFixture(main: false);
        var mount = VolumeRetirementFixture.StateMount(unreadable);
        var previous = File.GetUnixFileMode(mount);
        try
        {
            File.SetUnixFileMode(mount, UnixFileMode.None);
            var blocked = await unreadable.Run("retire-temp-runner");
            blocked.Exit.ShouldBe(2, "an unreadable state mount refuses; " + VolumeRetirementFixture.Truncate(blocked.Output));
            blocked.Output.ShouldContain("reason=state-unreadable");
            blocked.Output.ShouldNotContain("reason=state-credential");
            unreadable.Removed.ShouldBeEmpty();
        }
        finally
        {
            File.SetUnixFileMode(mount, previous);
        }

        using var elevation = new C1008HostFixture(main: false);
        // Evidence setup still uses sudo -n install. Refuse only the mount probe.
        var denied = await elevation.Run("retire-temp-runner", """
            sudo() {
                if [ "$1" = -n ] && [ "$2" = true ]; then return 1; fi
                [ "$1" = -n ] && shift
                if [ "$1" = install ]; then mkdir -p "${@: -1}"
                elif [ "$1" = df ]; then printf 'Filesystem 1024-blocks Used Available Capacity Mounted on\nfixture 99999999 1 25000000 1%% /fixture\n'
                else "$@"; fi
            }
            """);
        denied.Exit.ShouldBe(2, "a sudo refusal is fail-closed; " + VolumeRetirementFixture.Truncate(denied.Output));
        denied.Output.ShouldContain("reason=state-elevation-unavailable");
        denied.Output.ShouldNotContain("reason=state-credential");
        elevation.Removed.ShouldBeEmpty();
    }

    // Claude Code's per-process UDS messaging key: claude/sessions/<pid>.<sha256 of the
    // socket path>.key, a 0600 JSON peer token that dies with its pid. Only that exact
    // shape in the state volume is disposable; every other credential name refuses.
    private static readonly string SessionHash = string.Concat(Enumerable.Repeat("0123456789abcdef", 4));

    [Test]
    public async Task Claude_session_keys_are_disposable_state_bound_into_the_inventory()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var state = VolumeRetirementFixture.StateMount(fixture);
        var sessions = Path.Combine(state, "claude", "sessions");
        var key = Path.Combine(sessions, "4151." + SessionHash + ".key");
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            mkdir -p -- {{VolumeRetirementFixture.Quote(sessions)}}
            head -c 111 /dev/zero | tr '\0' x > {{VolumeRetirementFixture.Quote(key)}}
            head -c 256 /dev/zero | tr '\0' y > {{VolumeRetirementFixture.Quote(Path.Combine(sessions, "1." + SessionHash + ".key"))}}
            head -c 7 /dev/zero | tr '\0' z > {{VolumeRetirementFixture.Quote(Path.Combine(sessions, "1234567890." + SessionHash + ".key"))}}
            """);
        planted.Exit.ShouldBe(0, "c1609-r4: plant session keys; " + planted.Output);
        var ok = await VolumeRetirementFixture.Preview(fixture);
        var okText = ok.Output + await VolumeRetirementFixture.AuditText(fixture);
        ok.Exit.ShouldBe(0, "c1609-r4: exact Claude session keys are disposable state; " + VolumeRetirementFixture.Truncate(okText));
        okText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        okText.ShouldContain("disposable-fixture classifier=claude-session-key-v1 path=claude/sessions/4151." + SessionHash + ".key size=111");
        okText.ShouldContain("disposable-fixture classifier=claude-session-key-v1 path=claude/sessions/1." + SessionHash + ".key size=256");
        okText.ShouldContain("disposable-fixture classifier=claude-session-key-v1 path=claude/sessions/1234567890." + SessionHash + ".key size=7");
        okText.ShouldNotContain("reason=state-credential");
        fixture.Removed.ShouldBeEmpty();

        var upper = string.Concat(Enumerable.Repeat("0123456789ABCDEF", 4));
        var variants = new (string Kind, string Path)[]
        {
            ("size", Path.Combine("claude", "sessions", "2." + SessionHash + ".key")),
            ("file", Path.Combine("claude", "sessions", "2." + upper + ".key")),
            ("file", Path.Combine("claude", "sessions", "2." + SessionHash[..63] + ".key")),
            ("file", Path.Combine("claude", "sessions", "2." + SessionHash + "0.key")),
            ("file", Path.Combine("claude", "sessions", "2." + SessionHash + ".key\n.key")),
            ("file", Path.Combine("claude", "sessions", "\n2." + SessionHash + ".key")),
            ("file", Path.Combine("claude", "sessions", "0." + SessionHash + ".key")),
            ("file", Path.Combine("claude", "sessions", "12345678901." + SessionHash + ".key")),
            ("file", Path.Combine("claude", "sessions", "x." + SessionHash + ".key")),
            ("file", Path.Combine("claude", "sessions", "nested", "2." + SessionHash + ".key")),
            ("file", Path.Combine("claude-1654", "sessions", "2." + SessionHash + ".key")),
            ("file", Path.Combine("sessions", "2." + SessionHash + ".key")),
            ("file", Path.Combine("other", "claude", "sessions", "2." + SessionHash + ".key")),
            ("file", Path.Combine("claude", "2." + SessionHash + ".key")),
            ("file", Path.Combine("claude", "tls.key")),
            ("file", Path.Combine("claude", "sessions", "2." + SessionHash + ".pem")),
            ("file", Path.Combine("claude", "sessions", "auth.json")),
            ("file", Path.Combine("claude", "auth.json")),
            ("file", Path.Combine("claude", ".credentials.json")),
            ("symlink", Path.Combine("claude", "sessions", "2." + SessionHash + ".key")),
            ("dir", Path.Combine("claude", "sessions", "2." + SessionHash + ".key")),
            ("hardlink", Path.Combine("claude", "sessions", "2." + SessionHash + ".key")),
        };
        await CheckMetadataRefusals(VolumeRetirementFixture.StateMount, "state-credential",
            variants.Select(v => v.Kind + " at " + v.Path.Replace("\n", "\\n")).ToArray(), async (i, root) =>
        {
            var (kind, relative) = variants[i];
            var path = Path.Combine(root, relative);
            var target = Path.Combine(root, "variant", "target");
            Directory.CreateDirectory(Path.Combine(root, "claude", "sessions"));
            await File.WriteAllTextAsync(Path.Combine(root, "claude", "sessions", "4151." + SessionHash + ".key"), new string('x', 111));
            var shaped = await VolumeRetirementFixture.Bash($$"""
                set -euo pipefail
                mkdir -p -- {{VolumeRetirementFixture.Quote(Path.GetDirectoryName(path)!)}} {{VolumeRetirementFixture.Quote(Path.GetDirectoryName(target)!)}}
                case {{kind}} in
                    file) printf x > {{VolumeRetirementFixture.Quote(path)}} ;;
                    size) head -c 257 /dev/zero | tr '\0' x > {{VolumeRetirementFixture.Quote(path)}} ;;
                    symlink) printf x > {{VolumeRetirementFixture.Quote(target)}}; ln -s ../../variant/target {{VolumeRetirementFixture.Quote(path)}} ;;
                    dir) mkdir -p -- {{VolumeRetirementFixture.Quote(path)}} ;;
                    hardlink) printf x > {{VolumeRetirementFixture.Quote(target)}}; ln {{VolumeRetirementFixture.Quote(target)}} {{VolumeRetirementFixture.Quote(path)}} ;;
                esac
                """);
            shaped.Exit.ShouldBe(0, "c1609-r4: plant " + kind + " at " + relative + "; " + shaped.Output);
        });

        // The accepted shape is bound into the preview inventory: the same set applies,
        // a session key added after the Ready preview invalidates it with zero removes.
        using var applied = new C1008HostFixture(main: false);
        var appliedKey = Path.Combine(VolumeRetirementFixture.StateMount(applied), "claude", "sessions", "4151." + SessionHash + ".key");
        Directory.CreateDirectory(Path.GetDirectoryName(appliedKey)!);
        await File.WriteAllTextAsync(appliedKey, new string('x', 111));
        await VolumeRetirementFixture.ReadyPreview(applied);
        var deleted = await applied.Run("retire-temp-runner");
        deleted.Exit.ShouldBe(0, "c1609-r4: the previewed session-key set applies; " + VolumeRetirementFixture.Truncate(deleted.Output));
        applied.Removed.ShouldContain("antiphon-runner-temp_runner-state");

        using var drifted = new C1008HostFixture(main: false);
        var driftSessions = Path.Combine(VolumeRetirementFixture.StateMount(drifted), "claude", "sessions");
        Directory.CreateDirectory(driftSessions);
        await File.WriteAllTextAsync(Path.Combine(driftSessions, "4151." + SessionHash + ".key"), new string('x', 111));
        await VolumeRetirementFixture.ReadyPreview(drifted);
        await File.WriteAllTextAsync(Path.Combine(driftSessions, "4152." + SessionHash + ".key"), new string('x', 111));
        var stale = await drifted.Run("retire-temp-runner");
        stale.Exit.ShouldBe(2, "c1609-r4: a changed session-key set invalidates the Ready preview; " + VolumeRetirementFixture.Truncate(stale.Output));
        stale.Output.ShouldContain("reason=preview-required");
        drifted.Removed.ShouldBeEmpty();
    }

    private static readonly string InnerVolume = string.Concat(Enumerable.Repeat("ded26e61", 8));

    // An inner dockerd's own data-root bookkeeping. Accepted only with no inner user
    // data: containers/ empty, volumes/ holding docker's files and empty anonymous
    // volumes, engine-id a 36-byte file. Everything else stays dind-unknown.
    [Test]
    public async Task Pristine_inner_docker_layout_is_disposable_and_bound_into_the_inventory()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var dind = VolumeRetirementFixture.DindMount(fixture);
        await PlantPristineDind(dind);
        var ok = await VolumeRetirementFixture.Preview(fixture);
        var okText = ok.Output + await VolumeRetirementFixture.AuditText(fixture);
        ok.Exit.ShouldBe(0, "c1609-r4: a pristine inner docker layout is disposable; " + VolumeRetirementFixture.Truncate(okText));
        okText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        okText.ShouldContain("disposable-fixture classifier=dind-engine-id-v1 path=engine-id size=36");
        okText.ShouldContain("disposable-fixture classifier=dind-containers-empty-v1 path=containers");
        okText.ShouldContain("disposable-fixture classifier=dind-volumes-v1 path=volumes/metadata.db type=f");
        okText.ShouldContain("disposable-fixture classifier=dind-volumes-v1 path=volumes/backingFsBlockDev type=f");
        okText.ShouldContain("disposable-fixture classifier=dind-volumes-v1 path=volumes/" + InnerVolume + " type=d");
        okText.ShouldContain("disposable-fixture classifier=dind-volumes-v1 path=volumes/" + InnerVolume + "/_data type=d");
        okText.ShouldNotContain("reason=dind-unknown");
        fixture.Removed.ShouldBeEmpty();

        var upper = InnerVolume.ToUpperInvariant();
        var variants = new (string Name, string Script)[]
        {
            ("engine-id-35", "printf '%035d' 0 > engine-id"),
            ("engine-id-37", "printf '%037d' 0 > engine-id"),
            ("engine-id-symlink", "mv engine-id tmp/real-id && ln -s tmp/real-id engine-id"),
            ("engine-id-dir", "rm -f engine-id && mkdir engine-id"),
            ("containers-entry", "mkdir containers/" + InnerVolume),
            ("containers-file", "printf x > containers/config.v2.json"),
            ("containers-symlink", "rmdir containers && ln -s tmp containers"),
            ("containers-file-type", "rmdir containers && printf x > containers"),
            ("volume-data", "printf 'row\\n' > volumes/" + InnerVolume + "/_data/PG_VERSION"),
            ("volume-data-dir", "mkdir volumes/" + InnerVolume + "/_data/base"),
            ("volume-opts", "printf '{}' > volumes/" + InnerVolume + "/opts.json"),
            ("volume-data-symlink", "rmdir volumes/" + InnerVolume + "/_data && ln -s /tmp volumes/" + InnerVolume + "/_data"),
            ("volume-data-file", "rmdir volumes/" + InnerVolume + "/_data && printf x > volumes/" + InnerVolume + "/_data"),
            ("volume-upper", "mkdir -p volumes/" + upper + "/_data"),
            ("volume-short", "mkdir -p volumes/" + InnerVolume[..63] + "/_data"),
            ("volume-named", "mkdir -p volumes/pgdata/_data"),
            ("volume-newline", "mkdir -p \"volumes/" + InnerVolume + "\n\"/_data"),
            ("volume-symlink", "ln -s " + InnerVolume + " volumes/" + InnerVolume[..63] + "f"),
            ("volume-file", "printf x > volumes/" + InnerVolume[..63] + "f"),
            ("volume-other-file", "printf x > volumes/notes.txt"),
            ("backing-data", "printf x > volumes/backingFsBlockDev"),
            ("backing-symlink", "rm -f volumes/backingFsBlockDev && ln -s metadata.db volumes/backingFsBlockDev"),
            ("metadata-symlink", "mv volumes/metadata.db tmp/real.db && ln -s ../tmp/real.db volumes/metadata.db"),
            ("metadata-dir", "rm -f volumes/metadata.db && mkdir volumes/metadata.db"),
            ("volumes-symlink", "mv volumes tmp/real-volumes && ln -s tmp/real-volumes volumes"),
        };
        await CheckMetadataRefusals(VolumeRetirementFixture.DindMount, "dind-unknown",
            variants.Select(v => v.Name).ToArray(), async (i, root) =>
        {
            var (name, script) = variants[i];
            await PlantPristineDind(root);
            var changed = await VolumeRetirementFixture.Bash("set -euo pipefail\ncd " + VolumeRetirementFixture.Quote(root) + "\n" + script);
            changed.Exit.ShouldBe(0, "c1609-r4: plant " + name + "; " + changed.Output);
        });

        // A second anonymous volume after the Ready preview changes the bound inventory.
        using var drifted = new C1008HostFixture(main: false);
        var driftRoot = VolumeRetirementFixture.DindMount(drifted);
        await PlantPristineDind(driftRoot);
        await VolumeRetirementFixture.ReadyPreview(drifted);
        Directory.CreateDirectory(Path.Combine(driftRoot, "volumes", string.Concat(Enumerable.Repeat("abcdef01", 8)), "_data"));
        var stale = await drifted.Run("retire-temp-runner");
        stale.Exit.ShouldBe(2, "c1609-r4: a changed inner volume set invalidates the Ready preview; " + VolumeRetirementFixture.Truncate(stale.Output));
        stale.Output.ShouldContain("reason=preview-required");
        drifted.Removed.ShouldBeEmpty();
    }

    // State and dind stop at the first bad entry. Share only the unchanged work/tmp
    // audit. Each input gets the real metadata scan and refusal branch in a fresh
    // subshell, with its own output and exit. The last runs in the preview itself.
    private static async Task CheckMetadataRefusals(Func<C1008HostFixture, string> mountPath,
        string reason, string[] labels, Func<int, string, Task> plant)
    {
        using var host = new C1008HostFixture(main: false);
        var mount = mountPath(host);
        string Case(int i) => Path.Combine(host.Root, $"case-{i}");
        for (var i = 0; i < labels.Length; i++)
        {
            var input = Directory.CreateDirectory(Path.Combine(Case(i), "input")).FullName;
            File.Copy(Path.Combine(mount, "sentinel"), Path.Combine(input, "sentinel"));
            await plant(i, input);
        }

        string Batch(string source)
        {
            var start = source.IndexOf("            meta=0\n", StringComparison.Ordinal);
            var end = source.IndexOf("            pending=false\n", start, StringComparison.Ordinal);
            return source.Insert(start, $$"""
                sample_mount={{VolumeRetirementFixture.Quote(mount)}}
                mv -- "$sample_mount" "$ROOT/original"
                for ((i=0; i<{{labels.Length}}; i++)); do
                    sample="$ROOT/case-$i"
                    mv -- "$sample/input" "$sample_mount"
                    if ((i == {{labels.Length - 1}})); then break; fi
                    cp -- "$CASE_DIR/preview-audit.out" "$sample/"
                    sample_exit=0
                    (
                        CASE_DIR="$sample"
                        {{source[start..end]}}
                    ) > "$sample/output" 2>&1 || sample_exit=$?
                    printf '%s' "$sample_exit" > "$sample/exit"
                    mv -- "$sample_mount" "$sample/input"
                done
                """ + "\n");
        }

        var run = await host.Run("retire-temp-runner", dryRun: true, sourceTransform: Batch);
        run.Exit.ShouldBe(2, labels[^1] + "; " + run.Output);
        for (var i = 0; i < labels.Length; i++)
        {
            var last = i == labels.Length - 1;
            var output = last ? run.Output : await File.ReadAllTextAsync(Path.Combine(Case(i), "output"));
            var audit = last ? await VolumeRetirementFixture.AuditText(host) : await File.ReadAllTextAsync(Path.Combine(Case(i), "preview-audit.out"));
            var detail = labels[i] + "; " + VolumeRetirementFixture.Truncate(output);
            if (!last) (await File.ReadAllTextAsync(Path.Combine(Case(i), "exit"))).ShouldBe("2", detail);
            Diagnosis(output).ShouldBe("RecycleGitAuditUnknown reason=" + reason, detail);
            (output + audit).ShouldNotContain(VolumeRetirementFixture.ReadyMarker, customMessage: detail);
        }
        host.Removed.ShouldBeEmpty();
    }

    private static async Task PlantPristineDind(string root)
    {
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            cd {{VolumeRetirementFixture.Quote(root)}}
            mkdir -p containers overlay2 image buildkit network plugins runtimes swarm tmp volumes/{{InnerVolume}}/_data
            printf '6f1c2d3e-0000-4000-8000-0123456789ab' > engine-id
            : > volumes/backingFsBlockDev
            head -c 32768 /dev/zero > volumes/metadata.db
            """);
        planted.Exit.ShouldBe(0, "c1609-r4: plant pristine dind; " + planted.Output);
    }

    [Test]
    public async Task Private_origin_advanced_head_uses_real_host_proof()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        // A refusal still has to drain its producer. An early diagnostic reader
        // must not turn a large, classified audit failure into SIGPIPE/exit 1.
        foreach (var hostCase in new[] { "retire-temp-runner", "retire-temp-inventory" })
        {
            using var diagnostic = new C1008HostFixture(main: false);
            var refused = await diagnostic.Run(hostCase, """
                c1008_audit_readonly() {
                    printf 'audit check=stream-fault status=2 repo=.\n'
                    printf '%1048576s\n' '' | tr ' ' x
                    return 2
                }
                """, dryRun: hostCase == "retire-temp-runner");
            refused.Exit.ShouldBe(2, "H7 large audit refusal is typed, not a broken pipe; " + refused.Output);
            refused.Output.ShouldContain("RecycleGitAuditUnknown audit check=stream-fault status=2 repo=.");
            refused.Output.ShouldNotContain("UnhandledExit");
            refused.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
            diagnostic.Removed.ShouldBeEmpty();
        }
        var root = Path.Combine("/var/tmp", "c1008-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        using var fixture = new C1008HostFixture(main: false, root);
        var seeded = await VolumeRetirementFixture.SeedAdvancedOrigin(fixture);
        await File.WriteAllTextAsync(Path.Combine(root, "helper-auth-128"), "1\n");
        await VolumeRetirementFixture.RetainPreviewImage(fixture);
        var bound = "C1008_CLEANUP_OPERATION=" + VolumeRetirementFixture.PreviewCleanup;

        var probe = "\n" + VolumeRetirementFixture.ShellProbe;
        var inventory = await fixture.Run("retire-temp-inventory",
            "C1008_CLEANUP_OPERATION=" + VolumeRetirementFixture.AppliedCleanup + probe);
        inventory.Exit.ShouldBe(0, "c1609-h7: inventory lists the private origin; " + inventory.Output);
        inventory.Output.ShouldContain("C1008_PRIVATE_ORIGIN repo=repos/school-revision origin=" + VolumeRetirementFixture.OriginUrl);
        var helperTrace = Path.Combine(root, "helper-git-trace");
        File.Exists(helperTrace).ShouldBeFalse("c1609-h7: offline inventory never invokes a remote from the helper");

        var denyEvidence = Path.Combine(root, "deny-evidence");
        var denied = await VolumeRetirementFixture.InvokeHostProof(
            denyEvidence, Path.Combine(root, "evidence", "retire-temp-inventory"), seeded.Bare,
            Path.Combine(root, "deny-remote"), deny: true);
        denied.Exit.ShouldBe(2, "c1609-h7: a host read of 128 refuses; " + denied.Output);
        var deniedReceipt = Path.Combine(denyEvidence, "c590-result.json");
        var deniedText = denied.Output + (File.Exists(deniedReceipt) ? await File.ReadAllTextAsync(deniedReceipt) : "");
        deniedText.ShouldContain("host-ls-remote", Case.Sensitive,
            "c1609-h7: the real writer names the host 128; " + VolumeRetirementFixture.Truncate(deniedText));
        var deniedPreview = await fixture.Run("retire-temp-runner", bound + probe, dryRun: true);
        deniedPreview.Exit.ShouldBe(2, "c1609-h7: no host proof refuses; " + deniedPreview.Output);
        deniedPreview.Output.ShouldContain("RecycleGitAuditUnknown");
        deniedPreview.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);

        var evidence = Path.Combine(root, "host-evidence");
        var proved = await VolumeRetirementFixture.InvokeHostProof(
            evidence, Path.Combine(root, "evidence", "retire-temp-inventory"), seeded.Bare,
            Path.Combine(root, "remote-root"), deny: false);
        proved.Exit.ShouldBe(0, "c1609-h7: the real host writer reads B; " +
            VolumeRetirementFixture.Truncate(proved.Output));
        proved.Output.ShouldContain("export C1008_HOST_PROOF=");
        var proofText = string.Join('\n', Directory.EnumerateFiles(evidence, "*", SearchOption.AllDirectories).Select(File.ReadAllText));
        proofText.ShouldContain(seeded.B + "\trefs/heads/main");
        (await File.ReadAllTextAsync(Path.Combine(evidence, "host-git-trace"))).ShouldContain("ls-remote");
        (await File.ReadAllTextAsync(Path.Combine(evidence, "host-git-trace"))).ShouldContain("fetch");
        var localProofDir = Directory.EnumerateDirectories(evidence).Single(path => Path.GetFileName(path).StartsWith("c1008-proof-", StringComparison.Ordinal));
        var proofDir = Path.Combine(root,"remote-root","home","mc","antiphon-c590",Path.GetFileName(localProofDir));
        var proofFile = Directory.GetFiles(proofDir).Single(path => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), "^[0-9a-f]{64}$"));
        var headers = File.ReadAllLines(proofFile);
        headers[0].ShouldBe("c1008-host-proof 2", "H7 actual bridge produces current v2 authority");
        var v2Bindings = "\nexport C1609_PROOF_NONCE=" + headers[5]["nonce ".Length..] +
            "\nexport C1609_PROOF_INVENTORY=" + headers[6]["inventory ".Length..] + "\n";

        File.Delete(Path.Combine(root, "helper-auth-128"));
        var child = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "git -C " + VolumeRetirementFixture.Quote(seeded.Repo) + " commit -q --allow-empty -m unpublished\n");
        child.Exit.ShouldBe(0, "c1609-h7: unpublished child; " + child.Output);
        var unpublished = await fixture.Run("retire-temp-runner", bound + "\nexport C1008_HOST_PROOF=" +
            VolumeRetirementFixture.Quote(proofDir) + "\nexport C1008_OPERATION_STARTED=1700000000\n" + v2Bindings + probe, dryRun: true);
        unpublished.Exit.ShouldBe(2, "c1609-h7: an unpublished child refuses; " + unpublished.Output);
        unpublished.Output.ShouldContain("RecycleUnpublishedWork", Case.Sensitive, "H7 explicit host graph must classify the unpublished child; " + unpublished.Output);
        unpublished.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        var restore = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "git -C " + VolumeRetirementFixture.Quote(seeded.Repo) + " reset -q --hard " + VolumeRetirementFixture.Quote(seeded.A) + "\n" +
            "if [ -d " + VolumeRetirementFixture.Quote(Path.Combine(seeded.Repo, ".git", "logs")) + " ]; then find " +
            VolumeRetirementFixture.Quote(Path.Combine(seeded.Repo, ".git", "logs")) + " -type f -delete; fi\n" +
            "rm -f -- " + VolumeRetirementFixture.Quote(Path.Combine(seeded.Repo, ".git", "ORIG_HEAD")) + "\n" +
            "git -C " + VolumeRetirementFixture.Quote(seeded.Repo) + " remote set-url origin " + VolumeRetirementFixture.Quote(VolumeRetirementFixture.OriginUrl) + "\n");
        restore.Exit.ShouldBe(0, "c1609-h7: restore A; " + restore.Output);
        await File.WriteAllTextAsync(Path.Combine(root, "helper-auth-128"), "1\n");
        if (File.Exists(helperTrace)) File.Delete(helperTrace);

        var uncoordinated = await fixture.Run("retire-temp-runner",
            bound + "\nexport C1008_HOST_PROOF=" + VolumeRetirementFixture.Quote(proofDir) +
            "\nexport C1008_OPERATION_STARTED=1700000000\n" + v2Bindings + probe, dryRun: true);
        uncoordinated.Exit.ShouldBe(2, "H7 a sealed proof alone cannot authorize Ready; " + uncoordinated.Output);
        uncoordinated.Output.ShouldContain("RecycleGitAuditUnknown");
        uncoordinated.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        var live = VolumeRetirementPublicationFixture.Attach(fixture, "repos/school-revision", seeded.Bare);
        var preview = await live.Preview(new VolumeRetirementPublicationFixture.Proof(0, proved.Output, proofDir, proofFile), bound + probe);
        File.Exists(helperTrace).ShouldBeFalse("c1609-h7: admission consumes host ancestry without a helper remote lookup");
        fixture.Removed.ShouldBeEmpty();
        var admitted = preview.Exit == 0 &&
            preview.Output.Contains(VolumeRetirementFixture.ReadyMarker, StringComparison.Ordinal);
        admitted.ShouldBeTrue(
            "host ancestry of A from advertised B must admit a Ready preview with zero removes; " +
            "base refused origin-present. exit=" + preview.Exit + " out=" +
            VolumeRetirementFixture.Truncate(preview.Output));
        var unchanged = await VolumeRetirementFixture.Bash(
            "git -C " + VolumeRetirementFixture.Quote(seeded.Repo) + " cat-file -e " +
            VolumeRetirementFixture.Quote(seeded.B + "^{commit}") + " 2>/dev/null");
        unchanged.Exit.ShouldNotBe(0, "H7 host bundle must not populate the target volume with B");
        var originalProof = await File.ReadAllTextAsync(proofFile);
        var originalBundle = await File.ReadAllBytesAsync(proofFile+".bundle");
        var readyFile = Path.Combine(root,"server/retirement",VolumeRetirementFixture.Operation,"receipt.json");
        var readyBytes = await File.ReadAllBytesAsync(readyFile);
        foreach (var vector in new[] {"nonce","inventory","coverage","expired","future","duplicate","bundle"})
        {
            var changed = File.ReadAllLines(proofFile);
            var binding = v2Bindings;
            switch(vector)
            {
                case "nonce": changed[5]="nonce "+new string('0',32); break;
                case "inventory": changed[6]="inventory "+new string('0',64); break;
                case "coverage":
                    changed[6]="inventory "+new string('0',64);
                    binding+="export C1609_PROOF_INVENTORY="+new string('0',64)+"\n";
                    break;
                case "expired":
                    changed[4]="created "+DateTimeOffset.UtcNow.AddSeconds(-1000).ToUnixTimeSeconds();
                    changed[10]="completed "+DateTimeOffset.UtcNow.AddSeconds(-901).ToUnixTimeSeconds(); break;
                case "future":
                    changed[4]="created "+DateTimeOffset.UtcNow.AddSeconds(121).ToUnixTimeSeconds();
                    changed[10]="completed "+DateTimeOffset.UtcNow.AddSeconds(122).ToUnixTimeSeconds(); break;
                case "duplicate": changed=changed.Concat(new[]{changed[11]}).ToArray(); break;
                case "bundle":
                    var damaged=originalBundle.ToArray(); damaged[^1]^=1;
                    await File.WriteAllBytesAsync(proofFile+".bundle",damaged);
                    changed[7]="bundle "+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(damaged)).ToLowerInvariant();
                    break;
            }
            await File.WriteAllTextAsync(proofFile,string.Join('\n',changed)+"\n");
            var rejected = await fixture.Run("retire-temp-runner",bound+"\nexport C1008_HOST_PROOF="+
                VolumeRetirementFixture.Quote(proofDir)+"\nexport C1008_OPERATION_STARTED=1700000000\n"+binding+probe,dryRun:true);
            rejected.Exit.ShouldBe(2,"H7 v2 "+vector+" must refuse: "+rejected.Output);
            rejected.Output.ShouldContain("RecycleGitAuditUnknown");
            rejected.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
            (await File.ReadAllBytesAsync(readyFile)).ShouldBe(readyBytes,"H7 refused proof cannot replace or consume Ready");
            fixture.Removed.ShouldBeEmpty();
            await File.WriteAllTextAsync(proofFile,originalProof);
            await File.WriteAllBytesAsync(proofFile+".bundle",originalBundle);
        }
    }

    [Test]
    public async Task Every_ref_recovery_tip_and_tag_object_requires_publication()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        var planted = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " checkout -q -b private\n" +
            "printf 'secret\\n' > " + VolumeRetirementFixture.Quote(outer) + "/secret.txt\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " add secret.txt\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " -c commit.gpgsign=false commit -qm private\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " checkout -q main\n");
        planted.Exit.ShouldBe(0, "c1609-c3: private branch; " + planted.Output);
        var refused = await VolumeRetirementFixture.Preview(fixture);
        var refusedText = refused.Output + await VolumeRetirementFixture.AuditText(fixture);
        refused.Exit.ShouldBe(2, "c1609-c3: private branch; " + VolumeRetirementFixture.Truncate(refusedText));
        refusedText.ShouldContain("RecycleUnpublishedWork");
        refusedText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        var restore = await VolumeRetirementFixture.Bash(
            "git -C " + VolumeRetirementFixture.Quote(outer) + " branch -D private");
        restore.Exit.ShouldBe(0, "c1609-c3: drop private; " + restore.Output);
        var tagged = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) +
            " -c user.name=Fixture -c user.email=fixture@example.invalid tag -a public-peeled -m 'tag body stays local'\n");
        tagged.Exit.ShouldBe(0, "c1609-c3: annotated tag; " + tagged.Output);
        var tagRun = await VolumeRetirementFixture.Preview(fixture);
        var tagText = tagRun.Output + await VolumeRetirementFixture.AuditText(fixture);
        tagRun.Exit.ShouldBe(2, "c1609-c3: unadvertised tag object; " + VolumeRetirementFixture.Truncate(tagText));
        tagText.ShouldContain("RecycleUnpublishedWork");
        tagText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        var dropTag = await VolumeRetirementFixture.Bash(
            "git -C " + VolumeRetirementFixture.Quote(outer) + " tag -d public-peeled");
        dropTag.Exit.ShouldBe(0, "c1609-c3: drop tag; " + dropTag.Output);
        var reflogOnly = await VolumeRetirementFixture.Preview(fixture);
        var reflogText = reflogOnly.Output + await VolumeRetirementFixture.AuditText(fixture);
        reflogOnly.Exit.ShouldBe(2, "c1609-c3: HEAD reflog still names the private commit; " + VolumeRetirementFixture.Truncate(reflogText));
        reflogText.ShouldContain("RecycleUnpublishedWork");
        reflogText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        var expire = await VolumeRetirementFixture.Bash(
            "git -C " + VolumeRetirementFixture.Quote(outer) + " reflog expire --expire=now --all");
        expire.Exit.ShouldBe(0, "c1609-c3: expire reflog; " + expire.Output);
        var admitted = await VolumeRetirementFixture.Preview(fixture);
        var admittedText = admitted.Output + await VolumeRetirementFixture.AuditText(fixture);
        admitted.Exit.ShouldBe(0, "c1609-c3: published main; " + VolumeRetirementFixture.Truncate(admittedText));
        admittedText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Worktree_content_and_admin_closure_are_complete()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        await File.WriteAllTextAsync(Path.Combine(outer, "dirty.txt"), "dirty\n");
        var dirty = await VolumeRetirementFixture.Preview(fixture);
        var dirtyText = dirty.Output + await VolumeRetirementFixture.AuditText(fixture);
        dirty.Exit.ShouldBe(2, "c1609-c4: untracked; " + VolumeRetirementFixture.Truncate(dirtyText));
        dirtyText.ShouldContain("RecycleWorktreeDirty");
        dirtyText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        File.Delete(Path.Combine(outer, "dirty.txt"));

        var staged = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "printf 'staged\\n' > " + VolumeRetirementFixture.Quote(outer) + "/staged.txt\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " add staged.txt\n");
        staged.Exit.ShouldBe(0, "c1609-c4: stage; " + staged.Output);
        var stagedRun = await VolumeRetirementFixture.Preview(fixture);
        var stagedText = stagedRun.Output + await VolumeRetirementFixture.AuditText(fixture);
        stagedRun.Exit.ShouldBe(2, "c1609-c4: staged; " + VolumeRetirementFixture.Truncate(stagedText));
        stagedText.ShouldContain("RecycleWorktreeDirty");
        fixture.Removed.ShouldBeEmpty();
        var unstage = await VolumeRetirementFixture.Bash(
            "git -C " + VolumeRetirementFixture.Quote(outer) + " reset -q && rm -f -- " +
            VolumeRetirementFixture.Quote(Path.Combine(outer, "staged.txt")));
        unstage.Exit.ShouldBe(0, "c1609-c4: unstage; " + unstage.Output);

        var clean = await VolumeRetirementFixture.Preview(fixture);
        (clean.Output + await VolumeRetirementFixture.AuditText(fixture)).ShouldContain(VolumeRetirementFixture.ReadyMarker);
        clean.Exit.ShouldBe(0, "c1609-c4: clean control; " + clean.Output);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    [Arguments("checkout")]
    [Arguments("edited-content")]
    [Arguments("mixed-line-endings")]
    [Arguments("trailing-byte")]
    [Arguments("truncated")]
    [Arguments("empty")]
    [Arguments("extra-cr")]
    [Arguments("symlink")]
    [Arguments("directory")]
    [Arguments("unattributed-crlf")]
    [Arguments("other-declared-crlf")]
    [Arguments("common-info-attributes")]
    [Arguments("linked-info-attributes")]
    [Arguments("staged-attributes")]
    [Arguments("oversized-crlf")]
    public async Task Linked_worktree_requires_exact_content_for_explicit_crlf_checkout(string vector)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        var work = VolumeRetirementFixture.WorkMount(fixture);
        var linked = Path.Combine(work, "worktrees", "ws-crlf");
        var q = VolumeRetirementFixture.Quote;
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            cd {{q(outer)}}
            git config core.autocrlf false
            mkdir scripts
            printf 'scripts/antiphon.cmd text eol=crlf\n' > .gitattributes
            printf '@echo ok\nrem line\nrem eof' > scripts/antiphon.cmd
            printf 'plain\n' > plain.cmd
            if [ {{q(vector)}} = other-declared-crlf ]; then
                mkdir other
                printf 'other/antiphon.cmd text eol=crlf\n' >> .gitattributes
                printf '@echo other\n' > other/antiphon.cmd
                git add other/antiphon.cmd
                cmp other/antiphon.cmd <(git show :other/antiphon.cmd)
            fi
            if [ {{q(vector)}} = symlink ]; then
                printf '@echo ok\r\nrem line\r\nrem eof' > scripts/launcher-copy
                git add scripts/launcher-copy
            fi
            if [ {{q(vector)}} = oversized-crlf ]; then
                # An indexed blob exactly 16 MiB crosses the limit when Git adds one CR.
                { head -c 16777215 /dev/zero | tr '\000' x; printf '\n'; } > scripts/antiphon.cmd
            fi
            git add .gitattributes scripts/antiphon.cmd plain.cmd
            git commit -qm 'published line-ending fixtures'
            git push -q origin HEAD
            git worktree add -q --detach {{q(linked)}}
            # Keep the primary checkout's raw bytes equal to the blob so the
            # preview's result is attributable to the linked checkout.
            cmp scripts/antiphon.cmd <(git show HEAD:scripts/antiphon.cmd)
            cd {{q(linked)}}
            git ls-files --eol -- scripts/antiphon.cmd
            if [ {{q(vector)}} != oversized-crlf ]; then
                cmp scripts/antiphon.cmd <(printf '@echo ok\r\nrem line\r\nrem eof')
            fi
            test -z "$(git status --porcelain)"
            if [ {{q(vector)}} = other-declared-crlf ]; then
                cmp other/antiphon.cmd <(printf '@echo other\r\n')
                git ls-files --eol -- other/antiphon.cmd |
                    grep -Eq 'i/lf[[:space:]]+w/crlf[[:space:]]+attr/text eol=crlf[[:space:]]+other/antiphon\.cmd$'
            fi
            case {{q(vector)}} in
                edited-content)
                    printf '@echo no\r\nrem line\r\nrem eof' > scripts/antiphon.cmd
                    ;;
                mixed-line-endings)
                    printf '@echo ok\r\nrem line\nrem eof' > scripts/antiphon.cmd
                    ;;
                trailing-byte)
                    printf '!' >> scripts/antiphon.cmd
                    ;;
                truncated)
                    printf '@echo ok\r\nrem line\r\nrem eo' > scripts/antiphon.cmd
                    ;;
                empty)
                    : > scripts/antiphon.cmd
                    ;;
                extra-cr)
                    printf '@echo ok\r\r\nrem line\r\nrem eof' > scripts/antiphon.cmd
                    ;;
                symlink)
                    rm -- scripts/antiphon.cmd
                    ln -s launcher-copy scripts/antiphon.cmd
                    test -L scripts/antiphon.cmd
                    cmp scripts/antiphon.cmd <(printf '@echo ok\r\nrem line\r\nrem eof')
                    ;;
                directory)
                    rm -- scripts/antiphon.cmd
                    mkdir scripts/antiphon.cmd
                    ;;
                unattributed-crlf)
                    printf 'plain\r\n' > plain.cmd
                    git check-attr text eol -- plain.cmd
                    ;;
                common-info-attributes)
                    git check-attr --cached text eol -- plain.cmd
                    printf 'plain.cmd text eol=crlf\n' > "$(git rev-parse --path-format=absolute --git-common-dir)/info/attributes"
                    printf 'plain\r\n' > plain.cmd
                    git check-attr --cached text eol -- plain.cmd
                    ;;
                linked-info-attributes)
                    admin="$(git rev-parse --absolute-git-dir)"
                    mkdir "$admin/info"
                    printf 'plain.cmd text eol=crlf\n' > "$admin/info/attributes"
                    printf 'plain\r\n' > plain.cmd
                    ;;
                staged-attributes)
                    git check-attr --cached text eol -- plain.cmd
                    printf 'plain.cmd text eol=crlf\n' >> .gitattributes
                    git add .gitattributes
                    printf 'plain\r\n' > plain.cmd
                    git check-attr --cached text eol -- plain.cmd
                    ;;
                oversized-crlf)
                    test "$(git cat-file -s HEAD:scripts/antiphon.cmd)" = 16777216
                    test "$(stat -c %s scripts/antiphon.cmd)" = 16777217
                    git ls-files --eol -- scripts/antiphon.cmd |
                        grep -Eq 'i/lf[[:space:]]+w/crlf[[:space:]]+attr/text eol=crlf[[:space:]]+scripts/antiphon\.cmd$'
                    ;;
            esac
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        setup.Output.ShouldContain("w/crlf");
        setup.Output.ShouldContain("attr/text eol=crlf");
        if (vector is "unattributed-crlf" or "common-info-attributes" or "staged-attributes")
        {
            setup.Output.ShouldContain("plain.cmd: text: unspecified");
            setup.Output.ShouldContain("plain.cmd: eol: unspecified");
        }
        if (vector is "common-info-attributes" or "staged-attributes")
        {
            setup.Output.ShouldContain("plain.cmd: text: set");
            setup.Output.ShouldContain("plain.cmd: eol: crlf");
        }
        if (vector != "checkout")
        {
            // Simulate a clean stat-cache decision so only the linked checkout's
            // independent byte check can detect the edits. All other Git calls are real.
            var bin = Directory.CreateDirectory(Path.Combine(fixture.Root, "preview-bin")).FullName;
            await FixtureExecutable.WriteAsync(Path.Combine(bin, "git"), """
                #!/bin/bash
                case " $* " in
                    *"/worktrees/ws-crlf status "*) exit 0 ;;
                esac
                export PATH="${PATH#*:}"
                exec git "$@"
                """ + "\n");
        }

        // The preview mounts the fixture at /work. Translate the linked pointers
        // only after the real Git checkout and stat-cache witness are complete.
        var pointer = Path.Combine(linked, ".git");
        var adminPointer = Path.Combine(outer, ".git", "worktrees", "ws-crlf", "gitdir");
        foreach (var path in new[] { pointer, adminPointer })
        {
            var original = await File.ReadAllTextAsync(path);
            await File.WriteAllTextAsync(path, original.Replace(work, "/work", StringComparison.Ordinal));
        }

        var run = await VolumeRetirementFixture.Preview(fixture);
        fixture.Removed.ShouldBeEmpty();
        if (vector == "checkout")
        {
            run.Exit.ShouldBe(0, run.Output);
            run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        }
        else
        {
            run.Exit.ShouldBe(2, run.Output);
            Diagnosis(run.Output).ShouldBe("RecycleWorktreeDirty audit check=index-content status=0 repo=worktrees/ws-crlf", run.Output);
            run.Output.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        }
    }

    [Test]
    public async Task Evidence_names_and_filesystem_shapes_fail_closed()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        var evidence = Path.Combine(VolumeRetirementFixture.WorkMount(fixture), "test-evidence", "nested");
        Directory.CreateDirectory(evidence);
        await File.WriteAllTextAsync(Path.Combine(evidence, "HEAD"), "ref: refs/heads/main\n");
        var refused = await VolumeRetirementFixture.Preview(fixture);
        var text = refused.Output + await VolumeRetirementFixture.AuditText(fixture);
        refused.Exit.ShouldBe(2, "c1609-c5: evidence HEAD; " + VolumeRetirementFixture.Truncate(text));
        text.ShouldContain("reason=evidence-name");
        text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        File.Delete(Path.Combine(evidence, "HEAD"));
        await File.WriteAllTextAsync(Path.Combine(evidence, "notes.txt"), "harmless\n");
        var admitted = await VolumeRetirementFixture.Preview(fixture);
        var admittedText = admitted.Output + await VolumeRetirementFixture.AuditText(fixture);
        admitted.Exit.ShouldBe(0, "c1609-c5: harmless evidence; " + VolumeRetirementFixture.Truncate(admittedText));
        admittedText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        _ = outer;
    }

    [Test]
    public async Task All_target_roles_are_classified()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var clean = new C1008HostFixture(main: false);
        await repositories.CopyInto(clean);
        var ok = await VolumeRetirementFixture.Preview(clean);
        var okText = ok.Output + await VolumeRetirementFixture.AuditText(clean);
        ok.Exit.ShouldBe(0, "c1609-c6: recognized layout; " + VolumeRetirementFixture.Truncate(okText));
        okText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        clean.Removed.ShouldBeEmpty();

        using var dind = new C1008HostFixture(main: false);
        await repositories.CopyInto(dind);
        var store = Path.Combine(VolumeRetirementFixture.DindMount(dind), "custom-store");
        Directory.CreateDirectory(store);
        await File.WriteAllTextAsync(Path.Combine(store, "data"), "persistent\n");
        var bad = await VolumeRetirementFixture.Preview(dind);
        var badText = bad.Output + await VolumeRetirementFixture.AuditText(dind);
        bad.Exit.ShouldBe(2, "c1609-c6: unknown dind store; " + VolumeRetirementFixture.Truncate(badText));
        badText.ShouldContain("reason=dind-unknown");
        badText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        dind.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Read_failures_and_incomplete_inventory_refuse()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        await File.WriteAllTextAsync(Path.Combine(outer, ".git", "packed-refs"), "not a packed-refs file\n");
        var refused = await VolumeRetirementFixture.Preview(fixture);
        var text = refused.Output + await VolumeRetirementFixture.AuditText(fixture);
        refused.Exit.ShouldBe(2, "c1609-c7: truncated packed-refs; " + VolumeRetirementFixture.Truncate(text));
        text.ShouldContain("RecycleGitAuditUnknown");
        text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Audit_identity_and_namespace_are_stable()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await repositories.CopyInto(fixture);
        var run = await VolumeRetirementFixture.Preview(fixture);
        run.Exit.ShouldBe(0, "c1609-c8: preview; " + run.Output);
        var trace = string.Join('\n', fixture.Trace.Select(row => string.Join(' ', row)));
        trace.ShouldContain("--user");
        trace.ShouldContain("1654:1654");
        trace.ShouldContain("readonly");
        trace.ShouldContain("target=/work");
        trace.ShouldContain("--cap-drop");
        trace.ShouldContain("--network none");
        trace.ShouldContain("--read-only");
        trace.ShouldContain("target=/work,readonly,volume-nocopy");
        trace.ShouldContain("target=/tmp,readonly,volume-nocopy");
        trace.ShouldContain("TMPDIR=/audit-scratch");
        run.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task No_content_or_credentials_are_executed_or_exported()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        var hook = Path.Combine(outer, ".git", "hooks", "post-checkout");
        await FixtureExecutable.WriteAsync(hook, "#!/bin/sh\nprintf 'HOOK-SENTINEL-1609\\n' > " +
            VolumeRetirementFixture.Quote(Path.Combine(fixture.Root, "hook-ran")) + "\n");
        var run = await VolumeRetirementFixture.Preview(fixture);
        var text = run.Output + await VolumeRetirementFixture.AuditText(fixture);
        File.Exists(Path.Combine(fixture.Root, "hook-ran")).ShouldBeFalse("c1609-c9: a repository hook must not run");
        text.ShouldNotContain("HOOK-SENTINEL-1609");
        text.ShouldContain("reason=hook");
        text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Absent_work_does_not_skip_other_volumes()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        fixture.Docker["volumes"]!.AsObject().Remove("antiphon-runner-temp_work");
        await File.WriteAllTextAsync(Path.Combine(VolumeRetirementFixture.StateMount(fixture), "auth.json"), "{}\n");
        var refused = await VolumeRetirementFixture.Preview(fixture);
        var text = refused.Output + await VolumeRetirementFixture.AuditText(fixture);
        refused.Exit.ShouldBe(2, "c1609-c10: absent work still scans state; " + VolumeRetirementFixture.Truncate(text));
        text.ShouldContain("reason=state-credential");
        text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        fixture.Docker["volumes"]!.AsObject().ContainsKey("antiphon-runner-temp_work").ShouldBeFalse(
            "c1609-c10: inspecting an absent work volume must not create it");

        using var empty = new C1008HostFixture(main: false);
        foreach (var role in new[] { "work", "runner-tmp", "dind-data", "runner-state" })
            empty.Docker["volumes"]!.AsObject().Remove("antiphon-runner-temp_" + role);
        var noop = await VolumeRetirementFixture.Preview(empty);
        noop.Exit.ShouldBe(0, "c1609-c10: all absent is a no-op; " + noop.Output);
        noop.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        empty.Removed.ShouldBeEmpty();
        foreach (var role in new[] { "work", "runner-tmp", "dind-data", "runner-state" })
            empty.Docker["volumes"]!.AsObject().ContainsKey("antiphon-runner-temp_" + role).ShouldBeFalse();
    }

    [Test]
    public async Task Preview_lists_every_offender_without_effects()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture, "work-repo");
        var tmpRepo = Path.Combine(VolumeRetirementFixture.TmpMount(fixture), "scratch-repo");
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git -C {{VolumeRetirementFixture.Quote(outer)}} checkout -q -b retained
            printf 'unpublished-work\n' > {{VolumeRetirementFixture.Quote(outer)}}/kept.txt
            git -C {{VolumeRetirementFixture.Quote(outer)}} add kept.txt
            git -C {{VolumeRetirementFixture.Quote(outer)}} -c commit.gpgsign=false commit -qm unpublished-work
            work_oid=$(git -C {{VolumeRetirementFixture.Quote(outer)}} rev-parse HEAD)
            git -C {{VolumeRetirementFixture.Quote(outer)}} checkout -q main
            printf 'dirty-work\n' > {{VolumeRetirementFixture.Quote(outer)}}/dirty.txt
            git init -q -b main {{VolumeRetirementFixture.Quote(tmpRepo)}}
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} config user.name Fixture
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} config user.email fixture@example.invalid
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} config commit.gpgsign false
            printf 'tmp\n' > {{VolumeRetirementFixture.Quote(tmpRepo)}}/note.txt
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} add note.txt
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} -c commit.gpgsign=false commit -qm tmp-base
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} remote add origin {{VolumeRetirementFixture.Quote(Path.Combine(fixture.Root, "work-repo.git"))}}
            printf 'fetch-private\n' > {{VolumeRetirementFixture.Quote(tmpRepo)}}/private.txt
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} add private.txt
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} -c commit.gpgsign=false commit -qm fetch-private
            fetch_oid=$(git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} rev-parse HEAD)
            git -C {{VolumeRetirementFixture.Quote(tmpRepo)}} reset -q --hard HEAD~1
            printf '%s\t\tfetch of private\n' "$fetch_oid" > {{VolumeRetirementFixture.Quote(tmpRepo)}}/.git/FETCH_HEAD
            printf 'work=%s\nfetch=%s\n' "$work_oid" "$fetch_oid"
            """);
        planted.Exit.ShouldBe(0, "c1609-c11: plant offenders; " + planted.Output);
        var workOid = planted.Output.Split('\n').Single(line => line.StartsWith("work=", StringComparison.Ordinal))[5..];
        var fetchOid = planted.Output.Split('\n').Single(line => line.StartsWith("fetch=", StringComparison.Ordinal))[6..];
        var evidence = Path.Combine(VolumeRetirementFixture.WorkMount(fixture), "test-evidence");
        Directory.CreateDirectory(evidence);
        await File.WriteAllTextAsync(Path.Combine(evidence, "HEAD"), "ref: refs/heads/main\n");
        await File.WriteAllTextAsync(Path.Combine(VolumeRetirementFixture.StateMount(fixture), "auth.json"), "{}\n");
        var broken = Path.Combine(VolumeRetirementFixture.WorkMount(fixture), "repos", "broken");
        Directory.CreateDirectory(Path.Combine(broken, ".git"));
        await File.WriteAllTextAsync(Path.Combine(broken, ".git", "HEAD"), "not-a-ref\n");

        var run = await VolumeRetirementFixture.Preview(fixture);
        var text = run.Output + await VolumeRetirementFixture.AuditText(fixture);
        run.Exit.ShouldNotBe(0, "c1609-c11: findings refuse; " + VolumeRetirementFixture.Truncate(text));
        text.ShouldContain(workOid);
        text.ShouldContain(fetchOid);
        text.ShouldContain("\"kind\":\"reflog\"");
        text.ShouldContain("\"kind\":\"fetch-head\"");
        text.ShouldContain("\"kind\":\"dirty\"");
        text.ShouldContain("\"kind\":\"evidence\"");
        text.ShouldContain("\"kind\":\"state\"");
        text.ShouldContain("\"complete\":false");
        text.ShouldContain("repos/broken");
        text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    [Test]
    public async Task Fetch_head_requires_proven_objects_not_fresh_names()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (bare, outer) = await repositories.CopyInto(fixture);
        var published = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "oid=$(git -C " + VolumeRetirementFixture.Quote(outer) + " rev-parse HEAD)\n" +
            "blob=$(git -C " + VolumeRetirementFixture.Quote(outer) + " rev-parse HEAD:readme.txt)\n" +
            "printf '%s\\t\\tbranch main of published\\n%s\\tnot-for-merge\\tblob readme\\n' \"$oid\" \"$blob\" > " +
            VolumeRetirementFixture.Quote(Path.Combine(outer, ".git", "FETCH_HEAD")) + "\n" +
            "printf 'oid=%s\nblob=%s\n' \"$oid\" \"$blob\"\n");
        published.Exit.ShouldBe(0, "c1609-c12: published fetch head; " + published.Output);
        var oid = published.Output.Split('\n').Single(line => line.StartsWith("oid=", StringComparison.Ordinal))[4..];
        var blob = published.Output.Split('\n').Single(line => line.StartsWith("blob=", StringComparison.Ordinal))[5..];
        var ok = await VolumeRetirementFixture.Preview(fixture);
        var okText = ok.Output + await VolumeRetirementFixture.AuditText(fixture);
        ok.Exit.ShouldBe(0, "c1609-c12: published entries; " + VolumeRetirementFixture.Truncate(okText));
        okText.ShouldContain("published-fetch-head");
        okText.ShouldContain(oid);
        okText.ShouldContain(blob);
        okText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        var mixed = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git -C {{VolumeRetirementFixture.Quote(outer)}} checkout -q -b hidden
            printf 'hidden\n' > {{VolumeRetirementFixture.Quote(outer)}}/hidden.txt
            git -C {{VolumeRetirementFixture.Quote(outer)}} add hidden.txt
            git -C {{VolumeRetirementFixture.Quote(outer)}} -c commit.gpgsign=false commit -qm hidden
            hidden=$(git -C {{VolumeRetirementFixture.Quote(outer)}} rev-parse HEAD)
            git -C {{VolumeRetirementFixture.Quote(outer)}} checkout -q main
            git -C {{VolumeRetirementFixture.Quote(outer)}} branch -D hidden
            printf '%s\t\tbranch main of published\n%s\tnot-for-merge\thidden commit\n' {{VolumeRetirementFixture.Quote(oid)}} "$hidden" > {{VolumeRetirementFixture.Quote(Path.Combine(outer, ".git", "FETCH_HEAD"))}}
            printf 'hidden=%s\n' "$hidden"
            """);
        mixed.Exit.ShouldBe(0, "c1609-c12: mixed fetch head; " + mixed.Output);
        var hidden = mixed.Output.Split('\n').Single(line => line.StartsWith("hidden=", StringComparison.Ordinal))[7..];
        var mixedRun = await VolumeRetirementFixture.Preview(fixture);
        var mixedText = mixedRun.Output + await VolumeRetirementFixture.AuditText(fixture);
        mixedRun.Exit.ShouldBe(2, "c1609-c12: mixed entries; " + VolumeRetirementFixture.Truncate(mixedText));
        mixedText.ShouldContain(oid);
        mixedText.ShouldContain(hidden);
        mixedText.ShouldContain("published-fetch-head");
        mixedText.ShouldContain("unpublished");
        mixedText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        await CheckFetchHeadBatch(fixture.Root, outer, oid, hidden);

        var reset = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " reset -q --hard origin/main\n" +
            "rm -rf -- " + VolumeRetirementFixture.Quote(Path.Combine(outer, ".git", "logs")) + "\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " checkout -q main\n");
        reset.Exit.ShouldBe(0, "c1609-c12: reset; " + reset.Output);
        await File.WriteAllTextAsync(Path.Combine(outer, ".git", "FETCH_HEAD"), "not-an-object\t\tbad\n");
        var bad = await VolumeRetirementFixture.Preview(fixture);
        var badText = bad.Output + await VolumeRetirementFixture.AuditText(fixture);
        bad.Exit.ShouldBe(2, "c1609-c12: malformed; " + VolumeRetirementFixture.Truncate(badText));
        badText.ShouldContain("reason=fetch-head-malformed");
        badText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        _ = bare;
    }

    // Reuse the preview's real repository. Count only Git starts inside the
    // FETCH_HEAD reader, independently of setup and the later whole-repo audit.
    private static async Task CheckFetchHeadBatch(string root, string repo, string ancestor, string hidden)
    {
        var scratch = Directory.CreateDirectory(Path.Combine(root, "fetch-batch")).FullName;
        var q = VolumeRetirementFixture.Quote;
        var heads = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            cd {{q(repo)}}
            git commit-tree HEAD^{tree} -p HEAD -m descendant
            git commit-tree HEAD^{tree} -m independent
            """);
        heads.Exit.ShouldBe(0, heads.Output);
        var origins = heads.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        origins.Length.ShouldBe(2);
        await FixtureExecutable.WriteAsync(Path.Combine(scratch, "git"), """
            #!/bin/bash
            export PATH="${PATH#*:}"
            echo git >> starts
            case "$fault $*" in
                "die "*' rev-list '*) git "$@" | head -n 1; exit 17 ;;
                "short "*' rev-list '*|"types "*' cat-file '*) git "$@" | head -n 1; exit 0 ;;
                "bad "*' rev-list '*) echo invalid; exit 0 ;;
            esac
            exec git "$@"
            """ + "\n");

        var entries = Enumerable.Repeat(new[] { origins[1], hidden, ancestor, origins[0] }, 8).SelectMany(x => x).ToArray();
        var input = string.Concat(entries.Select(id => $"{id}\tnot-for-merge\tfixture\n"));
        // Exact pre-batch transcript and tip roster, including duplicate and
        // unpublished commits. Missing prints its oid and stops before the tail.
        var expected = string.Concat(entries.Select(id => id == hidden ? $"{id}\n" : $"{id}\npublished-fetch-head {id}\n"));
        var missing = new string('f', 40);
        var path = Path.Combine(scratch, "FETCH_HEAD");
        await File.WriteAllTextAsync(path, input + $"{missing}\t\tmissing\n{ancestor}\t\tlater\n");
        Task<(int Exit, string Output)> Read(string fault) => VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            source scripts/c1008-content-audit.sh
            cd {{q(scratch)}}
            scratch=$PWD top={{q(repo)}}/.git audit_repo=outer C1609_CONTENT_V2=1
            comparisons=({{origins[0]}} {{origins[1]}})
            cmp=(git --git-dir="$top")
            rel_repo() { printf '%s' "$1"; }
            fail() { echo RecycleGitAuditUnknown; exit 2; }
            export PATH="$PWD:$PATH" fault={{q(fault)}}
            : > tips
            : > starts
            c1609_consider_fetch_head FETCH_HEAD
            """);
        var absent = await Read("");
        absent.Exit.ShouldBe(2, absent.Output);
        absent.Output.ShouldBe(expected + $"{missing}\naudit check=content status=0 repo=outer reason=fetch-head-missing\nRecycleGitAuditUnknown\n");
        (await File.ReadAllTextAsync(Path.Combine(scratch, "tips"))).ShouldBe(string.Concat(entries.Select(id => id + "\n")));

        await File.WriteAllTextAsync(path, input);
        var normal = await Read("");
        normal.Exit.ShouldBe(0, normal.Output);
        normal.Output.ShouldBe(expected);
        var starts = await File.ReadAllLinesAsync(Path.Combine(scratch, "starts"));
        starts.Length.ShouldBeInRange(1, 2, "one local type batch and one publication walk for 32 entries");
        foreach (var fault in new[] { "die", "short", "types", "bad" })
        {
            var failed = await Read(fault);
            failed.Exit.ShouldBe(2, fault + " must refuse the audit");
            failed.Output.ShouldContain("RecycleGitAuditUnknown");
            failed.Output.ShouldNotContain("published-fetch-head");
        }
    }

    // Use the assembled offline scanner directly. Only the two mount paths are
    // mapped to the fixture. No host proof is supplied for a local repository.
    [Test]
    [Arguments("tmp-dirty")]
    [Arguments("missing-pointer")]
    [Arguments("clean-linked")]
    [Arguments("bare")]
    [Arguments("redirect")]
    [Arguments("stray")]
    [Arguments("hidden-bare")]
    [Arguments("nested")]
    [Arguments("sequencer")]
    [Arguments("missing-parent")]
    [Arguments("amended")]
    [Arguments("tag")]
    [Arguments("blob-tag")]
    [Arguments("mailmap")]
    [Arguments("pseudoref")]
    [Arguments("origin")]
    public async Task Test_output_preserves_local_work_and_routes_origins(string shape)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var host = new C1008HostFixture(main: false);
        const string relative = ".antiphon/test-output/card-2759/repo";
        const string origin = "https://fixture.invalid/card-2759/real.git";
        using var fixture = VolumeRetirementPublicationFixture.Attach(host, relative, "");
        var tmp = VolumeRetirementFixture.TmpMount(host);
        var q = VolumeRetirementFixture.Quote;
        var setup = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            tmp={{q(tmp)}}
            mkdir -p "$tmp"
            git init -q -b main {{q(fixture.Repo)}}
            cd {{q(fixture.Repo)}}
            git config user.name Fixture
            git config user.email fixture@example.invalid
            other() { git -c user.name=Someone -c user.email=someone@example.invalid "$@"; }
            echo seed > note
            git add note
            case {{q(shape)}} in
                missing-parent|mailmap) other commit -qm other ;;
                *) git commit -qm seed ;;
            esac
            case {{q(shape)}} in
                tmp-dirty)
                    git worktree add -q --detach "$tmp/wt"
                    echo unpublished > "$tmp/wt/new.txt" ;;
                missing-pointer)
                    git worktree add -q --detach {{q(fixture.Work)}}/wt
                    mv {{q(fixture.Work)}}/wt/.git "$tmp/pointer"
                    echo unpublished > {{q(fixture.Work)}}/wt/new.txt ;;
                clean-linked) git worktree add -q --detach "$tmp/wt" ;;
                bare) git config core.bare true; echo unpublished > new.txt ;;
                redirect)
                    mkdir "$tmp/clean"
                    cp note "$tmp/clean/"
                    git config core.worktree "$tmp/clean"
                    echo unpublished > new.txt
                    status=$(git status --porcelain)
                    test -z "$status" ;;
                stray) echo unpublished > .git/save ;;
                hidden-bare)
                    git clone -q --bare . .git/hooks/hidden.git
                    oid=$(other -C .git/hooks/hidden.git commit-tree HEAD^{tree} -m unpublished)
                    git -C .git/hooks/hidden.git update-ref HEAD "$oid" ;;
                nested)
                    echo nested/ >> .git/info/exclude
                    mkdir nested
                    cp -r .git note nested/ ;;
                sequencer) mkdir .git/sequencer ;;
                missing-parent)
                    oid=$(git rev-parse HEAD)
                    git commit --allow-empty -qm mid
                    git commit --allow-empty -qm tip
                    mv ".git/objects/${oid:0:2}/${oid:2}" "$tmp/missing" ;;
                amended) echo changed >> note; other commit -qam amended --amend ;;
                tag) other tag -a private -m unpublished ;;
                blob-tag) other tag -a private -m unpublished HEAD:note ;;
                mailmap)
                    echo 'Fixture <fixture@example.invalid> Someone <someone@example.invalid>' > "$tmp/mailmap"
                    git config mailmap.file "$tmp/mailmap" ;;
                pseudoref) other commit-tree HEAD^{tree} -m unpublished > .git/ORIG_HEAD ;;
                origin) git remote add origin {{q(origin)}} ;;
            esac
            """);
        setup.Exit.ShouldBe(0, setup.Output);
        var run = await fixture.Audit(new(0, "", "", ""), inventory: shape == "origin",
            beforeInventoryClock: $"runner_tmp={q(tmp)}\nC1008_TMP_MOUNT=\"$runner_tmp\"");
        if (shape == "origin")
        {
            run.Exit.ShouldBe(0, run.Output);
            run.Output.ShouldContain($"C1008_PRIVATE_ORIGIN repo={relative} origin={origin} ");
        }
        else
        {
            run.Exit.ShouldBe(2, run.Output);
            run.Output.ShouldMatch("Recycle(GitAuditUnknown|WorktreeDirty)");
            run.Output.ShouldContain(shape switch
            {
                "tmp-dirty" or "missing-pointer" => "RecycleWorktreeDirty",
                "clean-linked" => "reason=linked",
                "bare" => "check=bare-index",
                "redirect" => "check=core-worktree",
                "stray" => "check=gitdir-entry",
                "hidden-bare" or "nested" => "reason=layout",
                "sequencer" => "check=lock-sequencer",
                "missing-parent" => "check=rev-list-objects",
                "tag" or "blob-tag" => "reason=tip-type",
                "amended" or "mailmap" or "pseudoref" => "reason=author",
                _ => throw new ArgumentOutOfRangeException(nameof(shape))
            }, customMessage: run.Output);
        }
        run.Output.ShouldNotContain("disposable-fixture classifier=v1");
    }

    [Test]
    public async Task Only_exact_known_seed_fixtures_are_disposable()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        var template = Path.Combine(outer, ".antiphon", "test-output", "card-1605", "template");
        var exact = await SeedTemplate(template, "exact");
        exact.Exit.ShouldBe(0, "c1609-c13: exact seed; " + exact.Output);
        var ok = await VolumeRetirementFixture.Preview(fixture);
        var okText = ok.Output + await VolumeRetirementFixture.AuditText(fixture);
        ok.Exit.ShouldBe(0, "c1609-c13: exact seed is disposable; " + VolumeRetirementFixture.Truncate(okText));
        okText.ShouldContain("disposable-fixture classifier=v1");
        okText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        // Production retire-temp sets C1609_EXCHANGE, so inventory runs before the
        // full audit. A fixture repository must be classified there, not by ls-remote.
        var beforeExchange = InventoryFiles(fixture);
        var exchanged = await fixture.Run("retire-temp-runner", "export C1609_EXCHANGE=1\n", dryRun: true);
        var exchangeInventory = NewInventoryText(fixture, beforeExchange);
        exchangeInventory.ShouldContain("disposable-fixture classifier=v1");
        exchangeInventory.ShouldNotContain("check=ls-remote status=128");
        exchanged.Output.ShouldNotContain("check=ls-remote status=128");
        fixture.Removed.ShouldBeEmpty();

        var otherPath = Path.Combine(outer, ".antiphon", "test-output", "card-2759", "repo");
        var removedTemplate = await VolumeRetirementFixture.Bash(
            "rm -rf -- " + VolumeRetirementFixture.Quote(template) + "\n");
        removedTemplate.Exit.ShouldBe(0, "c1609-c13: remove template; " + removedTemplate.Output);
        var two = await SeedFixtureRepo(otherPath, "Fixture", "fixture@example.invalid", 2);
        two.Exit.ShouldBe(0, "c1609-c13: two fixture commits; " + two.Output);
        var twoRun = await VolumeRetirementFixture.Preview(fixture);
        var twoText = twoRun.Output + await VolumeRetirementFixture.AuditText(fixture);
        twoRun.Exit.ShouldBe(0, "c1609-c13: any fixture-authored repo under test-output; " + VolumeRetirementFixture.Truncate(twoText));
        twoText.ShouldContain("disposable-fixture classifier=v1");
        twoText.ShouldContain("card-2759/repo");
        twoText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        var someone = await SeedFixtureRepo(otherPath, "Someone", "someone@example.invalid", 1);
        someone.Exit.ShouldBe(0, "c1609-c13: other author; " + someone.Output);
        var beforeAuthor = InventoryFiles(fixture);
        var authorRun = await fixture.Run("retire-temp-runner", "export C1609_EXCHANGE=1\n", dryRun: true);
        var authorText = authorRun.Output + NewInventoryText(fixture, beforeAuthor);
        authorRun.Exit.ShouldBe(2, "c1609-c13: other author refuses; " + VolumeRetirementFixture.Truncate(authorText));
        authorText.ShouldContain("reason=author");
        authorText.ShouldContain("reason=inventory");
        authorText.ShouldNotContain("check=ls-remote status=128");
        authorText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        var wrongPath = Path.Combine(outer, "cases", "other", "main");
        var moved = await VolumeRetirementFixture.Bash(
            "rm -rf -- " + VolumeRetirementFixture.Quote(otherPath) + "\n");
        moved.Exit.ShouldBe(0, "c1609-c13: remove test-output repo; " + moved.Output);
        var offPath = await SeedTemplate(wrongPath, "exact");
        offPath.Exit.ShouldBe(0, "c1609-c13: off-path seed; " + offPath.Output);
        var off = await VolumeRetirementFixture.Preview(fixture);
        var offText = off.Output + await VolumeRetirementFixture.AuditText(fixture);
        off.Exit.ShouldBe(2, "c1609-c13: path is not disposable; " + VolumeRetirementFixture.Truncate(offText));
        offText.ShouldContain("reason=no-remote-unclassified");
        offText.ShouldNotContain("reason=author");
        offText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    // Claude Code keeps a bash-edit-diff snapshot Git directory per Bash call under
    // /tmp/claude-<uid>/bash-edit-diff/<n>-<n>-<hex16>: one synthetic parentless
    // "snapshot" commit on refs/heads/main, objects borrowed through alternates, no
    // logs, hooks or other refs. The same cache can leave just a regular HEAD.
    // Dirty scratch must block independently of the two disposable snapshots.
    [Test]
    public async Task Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (_, outer) = await repositories.CopyInto(fixture);
        var (_, seeded) = await repositories.CopyInto(fixture, "seeded");
        var tmp = VolumeRetirementFixture.TmpMount(fixture);
        var snapshots = Path.Combine(tmp, "claude-1654", "bash-edit-diff");
        var scratch = Path.Combine(tmp, "claude-1654", "-work-task", "scratchpad", "repository with spaces");
        var planted = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            {{SnapshotFunction}}
            snapshot {{VolumeRetirementFixture.Quote(Path.Combine(snapshots, "10132844646867334109-4770532842197759895-8745e6346e434d17"))}} exact
            snapshot {{VolumeRetirementFixture.Quote(Path.Combine(snapshots, "1041258303595891311-12499127780866753949-ef910dbe4c97b2e6"))}} exact
            mkdir -p {{VolumeRetirementFixture.Quote(Path.Combine(snapshots, "10132844646867334109-9543953992008861987-7382766fd60483a6"))}}
            git init -q -b main {{VolumeRetirementFixture.Quote(scratch)}}
            git -C {{VolumeRetirementFixture.Quote(scratch)}} config user.name Fixture
            git -C {{VolumeRetirementFixture.Quote(scratch)}} config user.email fixture@example.invalid
            printf 'tmp\n' > {{VolumeRetirementFixture.Quote(scratch)}}/note.txt
            git -C {{VolumeRetirementFixture.Quote(scratch)}} add note.txt
            git -C {{VolumeRetirementFixture.Quote(scratch)}} -c commit.gpgsign=false commit -qm scratch
            printf 'edited\n' > {{VolumeRetirementFixture.Quote(scratch)}}/note.txt
            rm -f -- {{VolumeRetirementFixture.Quote(Path.Combine(seeded, ".git", "index"))}} {{VolumeRetirementFixture.Quote(Path.Combine(seeded, ".gitignore"))}} {{VolumeRetirementFixture.Quote(Path.Combine(seeded, "readme.txt"))}}
            """);
        planted.Exit.ShouldBe(0, "c1609-r3: plant snapshots; " + planted.Output);
        var dirty = await VolumeRetirementFixture.Preview(fixture);
        var dirtyText = dirty.Output + await VolumeRetirementFixture.AuditText(fixture);
        dirty.Exit.ShouldBe(2, dirtyText);
        dirtyText.ShouldContain("RecycleWorktreeDirty");
        dirtyText.ShouldContain("\"kind\":\"dirty\"");
        dirtyText.ShouldContain("\"kind\":\"reflog\"");
        dirtyText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        Directory.Move(scratch, Path.Combine(fixture.Root, "retained"));
        // CARD-2764: four standalone cache HEAD files in the tmp census.
        for (var i = 1; i <= 4; i++)
        {
            var cache = Directory.CreateDirectory(Path.Combine(snapshots, $"100-{i}-0123456789abcdef"));
            await File.WriteAllTextAsync(Path.Combine(cache.FullName, "HEAD"), "ref: refs/heads/main\n");
        }
        var ok = await VolumeRetirementFixture.Preview(fixture);
        var okText = ok.Output + await VolumeRetirementFixture.AuditText(fixture);
        ok.Exit.ShouldBe(0, "c1609-r3: exact snapshots are tool scratch; " + VolumeRetirementFixture.Truncate(okText));
        okText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        okText.ShouldContain("disposable-fixture classifier=bash-edit-diff-v1 path=/tmp/claude-1654/bash-edit-diff/10132844646867334109-4770532842197759895-8745e6346e434d17 commit=");
        okText.ShouldContain("disposable-fixture classifier=bash-edit-diff-v1 path=/tmp/claude-1654/bash-edit-diff/1041258303595891311-12499127780866753949-ef910dbe4c97b2e6 commit=");
        okText.ShouldNotContain("reason=evidence-name");
        okText.ShouldContain("\"kind\":\"dirty\"");
        okText.ShouldContain("\"kind\":\"reflog\"");
        okText.ShouldContain("repos/seeded");
        fixture.Removed.ShouldBeEmpty();

        // The evidence scan emits every offending HEAD. Distinct paths let us
        // prove each refusal without one invalid snapshot hiding another.
        var variants = new (string Kind, string Path)[]
        {
            ("head-only", Path.Combine(tmp, "claude-1654", "other-tool", "1-2-0123456789abcdef")),
            ("head-with-store", Path.Combine(snapshots, "1-2-0123456789abcdef")),
            ("extra-ref", Path.Combine(snapshots, "1-3-0123456789abcdef")),
            ("stash", Path.Combine(snapshots, "1-4-0123456789abcdef")),
            ("foreign-commit", Path.Combine(snapshots, "1-5-0123456789abcdef")),
            ("parent", Path.Combine(snapshots, "1-6-0123456789abcdef")),
            ("logs", Path.Combine(snapshots, "1-7-0123456789abcdef")),
            ("packed-refs", Path.Combine(snapshots, "1-8-0123456789abcdef")),
            ("hooks", Path.Combine(snapshots, "1-9-0123456789abcdef")),
            ("remote", Path.Combine(snapshots, "1-10-0123456789abcdef")),
            ("detached", Path.Combine(snapshots, "1-11-0123456789abcdef")),
            ("exact", Path.Combine(snapshots, "1-12-0123456789abcdef", "nested")),
            ("exact", Path.Combine(snapshots, "1-2-0123456789ABCDEF")),
            ("exact", Path.Combine(tmp, "claude-1654", "other-tool", "1-3-0123456789abcdef")),
            ("exact", Path.Combine(tmp, "bash-edit-diff", "1-2-0123456789abcdef")),
        };
        var commands = variants.Select(v => "snapshot " + VolumeRetirementFixture.Quote(v.Path) + " " + v.Kind);
        var batch = await VolumeRetirementFixture.Bash("set -euo pipefail\n" + SnapshotFunction + "\n" + string.Join('\n', commands));
        batch.Exit.ShouldBe(0, "c1609-r3: plant snapshot variants; " + batch.Output);
        var refused = await VolumeRetirementFixture.Preview(fixture);
        var text = refused.Output + await VolumeRetirementFixture.AuditText(fixture);
        refused.Exit.ShouldBe(2, text);
        text.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
        foreach (var (kind, path) in variants)
        {
            var head = "/tmp/" + Path.GetRelativePath(tmp, path) + "/HEAD";
            text.ShouldContain($"C1609_FINDING role=tmp repo={head} kind=evidence commit=null reason=evidence-name",
                customMessage: kind + " at " + head + " must independently refuse; " + text);
            Directory.Move(path, Path.Combine(fixture.Root, Path.GetRandomFileName()));
        }

        // The same exact shape in the work volume is never tool scratch.
        var work = Path.Combine(VolumeRetirementFixture.WorkMount(fixture), "claude-1654", "bash-edit-diff", "1-2-0123456789abcdef");
        var moved = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            {{SnapshotFunction}}
            snapshot {{VolumeRetirementFixture.Quote(work)}} exact
            """);
        moved.Exit.ShouldBe(0, "c1609-r3: plant work snapshot; " + moved.Output);
        var workRun = await VolumeRetirementFixture.Preview(fixture);
        var workText = workRun.Output + await VolumeRetirementFixture.AuditText(fixture);
        workRun.Exit.ShouldBe(2, "c1609-r3: work-volume snapshot refuses; " + VolumeRetirementFixture.Truncate(workText));
        workText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        workText.ShouldNotContain("disposable-fixture classifier=bash-edit-diff-v1 path=claude-1654");
        fixture.Removed.ShouldBeEmpty();
        _ = outer;
    }

    // snapshot <dir> <kind>: the Claude Code bash-edit-diff layout, optionally varied.
    private const string SnapshotFunction = """
        snapshot() {
            local dir="$1" kind="$2" tree oid author msg parent=''
            if [ "$kind" = head-only ] || [ "$kind" = head-with-store ]; then
                mkdir -p -- "$dir"
                printf 'ref: refs/heads/main\n' > "$dir/HEAD"
                if [ "$kind" = head-with-store ]; then mkdir -- "$dir/objects" "$dir/refs"; fi
                return 0
            fi
            mkdir -p -- "$dir/objects/info" "$dir/refs/heads" "$dir/refs/tags" "$dir/info"
            printf 'ref: refs/heads/main\n' > "$dir/HEAD"
            git config --file "$dir/config" core.repositoryformatversion 0
            git config --file "$dir/config" core.bare false
            git config --file "$dir/config" core.logallrefupdates false
            git config --file "$dir/config" core.untrackedcache true
            : > "$dir/config.global"
            printf '# exclude\n' > "$dir/info/exclude"
            printf '* -filter -working-tree-encoding -text -eol -ident !diff\n' > "$dir/info/attributes"
            printf '/work/repos/antiphon/.git/objects\n' > "$dir/objects/info/alternates"
            printf 'snapshot bytes\n' > "$dir/objects/blob.txt"
            tree="$(printf '100644 blob %s\tfile.txt\n' "$(git --git-dir="$dir" hash-object -w "$dir/objects/blob.txt")" | git --git-dir="$dir" mktree)"
            rm -f -- "$dir/objects/blob.txt"
            author='bash-edit-diff <bash-edit-diff@localhost> 1000000000 +0000'
            msg='snapshot'
            [ "$kind" != foreign-commit ] || msg='real work'
            if [ "$kind" = parent ]; then
                parent="$(printf 'tree %s\nauthor %s\ncommitter %s\n\nsnapshot\n' "$tree" "$author" "$author" | git --git-dir="$dir" hash-object -w -t commit --stdin)"
                parent="parent $parent"$'\n'
            fi
            oid="$(printf 'tree %s\n%sauthor %s\ncommitter %s\n\n%s\n' "$tree" "$parent" "$author" "$author" "$msg" | git --git-dir="$dir" hash-object -w -t commit --stdin)"
            printf '%s\n' "$oid" > "$dir/refs/heads/main"
            GIT_INDEX_FILE="$dir/index" git --git-dir="$dir" read-tree "$oid"
            case "$kind" in
                extra-ref) printf '%s\n' "$oid" > "$dir/refs/heads/other" ;;
                stash) printf '%s\n' "$oid" > "$dir/refs/stash" ;;
                logs) mkdir -p -- "$dir/logs/refs/heads"; printf '%s %s x <x@x> 1 +0000\tx\n' 0000000000000000000000000000000000000000 "$oid" > "$dir/logs/refs/heads/main" ;;
                packed-refs) printf '%s refs/heads/kept\n' "$oid" > "$dir/packed-refs" ;;
                hooks) mkdir -p -- "$dir/hooks"; printf '#!/bin/sh\n' > "$dir/hooks/post-checkout"; chmod +x "$dir/hooks/post-checkout" ;;
                remote) git config --file "$dir/config" remote.origin.url https://fixture.invalid/x.git ;;
                detached) printf '%s\n' "$oid" > "$dir/HEAD" ;;
            esac
        }
        """;

    [Test]
    public async Task Gone_tracking_retains_original_commit_protection()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        var (bare, outer) = await repositories.CopyInto(fixture);
        var reachable = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            git -C {{VolumeRetirementFixture.Quote(outer)}} checkout -q -b feature
            printf 'feature\n' > {{VolumeRetirementFixture.Quote(outer)}}/feature.txt
            git -C {{VolumeRetirementFixture.Quote(outer)}} add feature.txt
            git -C {{VolumeRetirementFixture.Quote(outer)}} -c commit.gpgsign=false commit -qm feature
            git -C {{VolumeRetirementFixture.Quote(outer)}} push -q origin HEAD:refs/heads/feature
            git -C {{VolumeRetirementFixture.Quote(outer)}} checkout -q main
            git -C {{VolumeRetirementFixture.Quote(outer)}} merge -q --no-ff feature -m merge-feature
            git -C {{VolumeRetirementFixture.Quote(outer)}} push -q origin HEAD:refs/heads/main
            git -C {{VolumeRetirementFixture.Quote(bare)}} update-ref -d refs/heads/feature
            git -C {{VolumeRetirementFixture.Quote(outer)}} fetch -q origin
            git -C {{VolumeRetirementFixture.Quote(outer)}} remote prune origin
            """);
        reachable.Exit.ShouldBe(0, "c1609-c14: reachable original; " + reachable.Output);
        var passed = await VolumeRetirementFixture.Preview(fixture);
        var passedText = passed.Output + await VolumeRetirementFixture.AuditText(fixture);
        passed.Exit.ShouldBe(0, "c1609-c14: original still reachable; " + VolumeRetirementFixture.Truncate(passedText));
        passedText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        var rebased = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            cd {{VolumeRetirementFixture.Quote(outer)}}
            git checkout -q -b replay
            printf 'replay\n' > replay.txt
            git add replay.txt
            # Force the two otherwise identical commits across a Git timestamp boundary.
            export GIT_AUTHOR_DATE='1700000000 +0000' GIT_COMMITTER_DATE='1700000000 +0000'
            git -c commit.gpgsign=false commit -qm replay
            original=$(git rev-parse HEAD)
            export GIT_AUTHOR_DATE='1700000001 +0000' GIT_COMMITTER_DATE='1700000001 +0000'
            alt=$(git commit-tree HEAD^{tree} -p HEAD^ -m replay)
            # Leave origin/replay tracking the deleted branch while only the twin is published.
            git push -q origin replay "$alt":refs/heads/twin
            git -C {{VolumeRetirementFixture.Quote(bare)}} update-ref -d refs/heads/replay
            git update-ref refs/heads/replay "$alt"
            git checkout -q main
            git fetch -q --no-prune origin
            printf 'original=%s\nalt=%s\n' "$original" "$alt"
            """);
        rebased.Exit.ShouldBe(0, "c1609-c14: rebased twin; " + rebased.Output);
        var original = rebased.Output.Split('\n').Single(line => line.StartsWith("original=", StringComparison.Ordinal))[9..];
        var alt = rebased.Output.Split('\n').Single(line => line.StartsWith("alt=", StringComparison.Ordinal))[4..];
        alt.ShouldNotBe(original);
        var refused = await VolumeRetirementFixture.Preview(fixture);
        var refusedText = refused.Output + await VolumeRetirementFixture.AuditText(fixture);
        refused.Exit.ShouldBe(2, "c1609-c14: twin is not the original; " + VolumeRetirementFixture.Truncate(refusedText));
        refusedText.ShouldContain("published-fetch-head " + alt);
        refusedText.ShouldContain(original);
        refusedText.ShouldContain("commits=1 tips=1 gone-tracking=1");
        refusedText.ShouldContain("recovery=publish-the-original-commit-to-an-origin-archive-branch-then-preview-again");
        refusedText.ShouldNotContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();

        var archive = await VolumeRetirementFixture.Bash(
            "set -euo pipefail\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " push -q origin " +
            VolumeRetirementFixture.Quote(original) + ":refs/heads/archive\n" +
            "git -C " + VolumeRetirementFixture.Quote(outer) + " fetch -q origin\n");
        archive.Exit.ShouldBe(0, "c1609-c14: archive branch; " + archive.Output);
        var again = await VolumeRetirementFixture.Preview(fixture);
        var againText = again.Output + await VolumeRetirementFixture.AuditText(fixture);
        again.Exit.ShouldBe(0, "c1609-c14: archive head publishes the original; " + VolumeRetirementFixture.Truncate(againText));
        againText.ShouldContain("published-fetch-head " + original);
        againText.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        fixture.Removed.ShouldBeEmpty();
    }

    private static HashSet<string> InventoryFiles(C1008HostFixture fixture)
    {
        var dir = Path.Combine(fixture.Root, "server", "retirement", VolumeRetirementFixture.Operation);
        if (!Directory.Exists(dir)) return new HashSet<string>(StringComparer.Ordinal);
        return Directory.GetFiles(dir, "inventory-*.out").ToHashSet(StringComparer.Ordinal);
    }

    private static string NewInventoryText(C1008HostFixture fixture, HashSet<string> prior)
    {
        var dir = Path.Combine(fixture.Root, "server", "retirement", VolumeRetirementFixture.Operation);
        if (!Directory.Exists(dir)) return "";
        var text = "";
        foreach (var path in Directory.GetFiles(dir, "inventory-*.out").Order(StringComparer.Ordinal))
        {
            if (!prior.Contains(path)) text += File.ReadAllText(path);
        }
        return text;
    }

    private static async Task<(int Exit, string Output)> SeedFixtureRepo(
        string path, string authorName, string authorEmail, int commits)
    {
        return await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            rm -rf -- {{VolumeRetirementFixture.Quote(path)}}
            git init -q -b main {{VolumeRetirementFixture.Quote(path)}}
            git -C {{VolumeRetirementFixture.Quote(path)}} config user.name {{VolumeRetirementFixture.Quote(authorName)}}
            git -C {{VolumeRetirementFixture.Quote(path)}} config user.email {{VolumeRetirementFixture.Quote(authorEmail)}}
            git -C {{VolumeRetirementFixture.Quote(path)}} config commit.gpgsign false
            i=1
            while [ "$i" -le {{commits}} ]; do
                printf 'note %s\n' "$i" > {{VolumeRetirementFixture.Quote(path)}}/note.txt
                git -C {{VolumeRetirementFixture.Quote(path)}} add note.txt
                git -C {{VolumeRetirementFixture.Quote(path)}} -c commit.gpgsign=false commit -qm "note $i"
                i=$((i + 1))
            done
            """);
    }

    private static async Task<(int Exit, string Output)> SeedTemplate(string path, string kind)
    {
        var header = kind switch
        {
            "gpgsig" => "printf 'gpgsig -----BEGIN PGP SIGNATURE-----\\n HEADER-SENTINEL-1609\\n -----END PGP SIGNATURE-----\\n'\n",
            "encoding" => "printf 'encoding HEADER-SENTINEL-1609\\n'\n",
            "custom" => "printf 'x-card-1609 HEADER-SENTINEL-1609\\n'\n",
            _ => ""
        };
        return await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            rm -rf -- {{VolumeRetirementFixture.Quote(path)}}
            git init -q -b main {{VolumeRetirementFixture.Quote(path)}}
            git -C {{VolumeRetirementFixture.Quote(path)}} config user.name Fixture
            git -C {{VolumeRetirementFixture.Quote(path)}} config user.email fixture@example.invalid
            git -C {{VolumeRetirementFixture.Quote(path)}} config commit.gpgsign false
            printf '.antiphon/\n' > {{VolumeRetirementFixture.Quote(path)}}/.gitignore
            printf 'benign fixture' > {{VolumeRetirementFixture.Quote(path)}}/seed.txt
            git -C {{VolumeRetirementFixture.Quote(path)}} add .gitignore seed.txt
            tree=$(git -C {{VolumeRetirementFixture.Quote(path)}} write-tree)
            {
              printf 'tree %s\n' "$tree"
              {{header}}
              printf 'author Fixture <fixture@example.invalid> 1000000000 +0000\n'
              printf 'committer Fixture <fixture@example.invalid> 1000000001 +0000\n'
              printf '\nseed\n'
            } > {{VolumeRetirementFixture.Quote(path)}}/.git/COMMIT_EDITMSG
            oid=$(git -C {{VolumeRetirementFixture.Quote(path)}} hash-object --literally -t commit -w --stdin < {{VolumeRetirementFixture.Quote(path)}}/.git/COMMIT_EDITMSG)
            rm -rf -- {{VolumeRetirementFixture.Quote(path)}}/.git/logs
            git -C {{VolumeRetirementFixture.Quote(path)}} update-ref refs/heads/main "$oid"
            git -C {{VolumeRetirementFixture.Quote(path)}} symbolic-ref HEAD refs/heads/main
            git -C {{VolumeRetirementFixture.Quote(path)}} read-tree HEAD
            printf 'oid=%s\n' "$oid"
            """);
    }

    private static void ReplaceReceipt(C1008HostFixture fixture, JsonObject seed, string operation, string sourceSha, string image, bool append = false)
    {
        var copy = JsonNode.Parse(seed.ToJsonString())!.AsObject();
        copy["operationId"] = operation;
        copy["sourceSha"] = sourceSha;
        copy["image"] = image;
        copy["dryRun"] = false;
        copy["outcome"] = "completed";
        copy.Remove("originalCleanupOperationId");
        var dir = Path.Combine(fixture.Root, "server", "temp-container-retirement");
        if (!append)
        {
            foreach (var file in Directory.GetFiles(dir, "c994*.json")) File.Delete(file);
        }
        File.WriteAllText(Path.Combine(dir, operation + ".json"), copy.ToJsonString());
    }

    // CARD-1665. C1008HostFixture runs a caller's setup once, at the script's top-level
    // EXIT trap. The temp content audit arms and restores its own EXIT traps mid-run;
    // re-running the setup there would wrap this renamed write_result around its own
    // wrapper, so the final result would recurse instead of being written once.
    [Test]
    public async Task Fixture_setup_runs_once_across_audit_traps()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        const string wrap = """
            FUNCNEST=100
            printf 'setup\n' >> "$C1008_FIXTURE_ROOT/c1665-setup"
            c1665_body="$(declare -f write_result)"; eval "${c1665_body/write_result/c1665_original_write_result}"
            write_result() { printf 'wrapped\n' >> "$C1008_FIXTURE_ROOT/c1665-wrapped"; c1665_original_write_result "$@"; }
            """;
        var preview = await fixture.Run("retire-temp-runner", wrap, dryRun: true);
        var wrapped = Path.Combine(fixture.Root, "c1665-wrapped");
        (File.Exists(wrapped) ? File.ReadAllLines(wrapped).Length : 0).ShouldBe(1,
            "c1665: the renamed write_result wraps the product once and the result is written once; " + preview.Output);
        File.ReadAllLines(Path.Combine(fixture.Root, "c1665-setup")).Length.ShouldBe(1,
            "c1665: the setup ran once although the audit armed its own EXIT traps; " + preview.Output);
        preview.Exit.ShouldBe(0, "c1665: the wrapped preview completes; " + preview.Output);
        preview.Output.ShouldContain(VolumeRetirementFixture.ReadyMarker);
        File.Exists(Path.Combine(fixture.Root, "evidence", "retire-temp-runner", "preview-audit.out"))
            .ShouldBeTrue("c1665: the temp content audit, which arms the inner EXIT trap, ran");
    }

    // CARD-1665 (review 88cb4849 A-3). The temp apply's post-removal content audit is
    // conditional on removed containers, but a temp recycle never removes one: binding the
    // generation refuses any present owned temp container (that cleanup is the separate
    // exact-ID retire-temp-containers phase) before the lock, any stop or any audit.
    // C1364 pins the reachable case (no container, one scan); this pins the other branch shut.
    [Test]
    public async Task Temp_recycle_refuses_a_present_owned_container_before_any_audit()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        fixture.ReloadDocker();
        fixture.Statuses["server2-temp"]!["runnerSessions"] = 0;
        fixture.Docker["containers"]!.AsArray().Add(
            fixture.Container('7', "antiphon-runner-temp", "session-runner", running: false));
        var traceBefore = fixture.Trace.Length;
        var run = await fixture.Run("retire-temp-runner");
        run.Exit.ShouldBe(2, "c1665-a3: a present owned temp container refuses; " + run.Output);
        run.Output.ShouldContain("DIAGNOSIS=RecycleContainerStateUnknown");
        var observed = fixture.Trace.Skip(traceBefore).ToArray();
        observed.Count(a => a[0] == "run").ShouldBe(0, "c1665-a3: no content audit before the refusal; " + run.Output);
        observed.Count(a => a[0] is "stop" or "rm" or "create" or "start").ShouldBe(0, "c1665-a3: no container effect");
        fixture.Removed.ShouldBeEmpty("c1665-a3: no volume removed");
        File.Exists(Path.Combine(fixture.Root, "server", "recycle", "c100800000000000000000000000000000001.json"))
            .ShouldBeFalse("c1665-a3: the refusal precedes the recycle journal");
    }

    // CARD-1673 (M65-B). The generation binding refuses a present owned temp container on its own:
    // it answers before the topology layer (c1008_owned_mounts) is ever called, so that layer cannot
    // mask its loss. The wrapper only records that the topology layer was reached.
    [Test]
    public async Task Temp_recycle_generation_binding_refuses_a_present_owned_container_alone()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        fixture.ReloadDocker();
        fixture.Statuses["server2-temp"]!["runnerSessions"] = 0;
        fixture.Docker["containers"]!.AsArray().Add(
            fixture.Container('7', "antiphon-runner-temp", "session-runner", running: false));
        var reached = Path.Combine(fixture.Root, "c1673-owned-mounts-reached");
        var run = await fixture.Run("retire-temp-runner", extra: $$"""
            eval "$(declare -f c1008_owned_mounts | sed '1s/^c1008_owned_mounts/c1673_real_owned_mounts/')"
            c1008_owned_mounts() { : > '{{reached}}'; c1673_real_owned_mounts "$@"; }
            """);
        run.Exit.ShouldBe(2, "c1673-b: a present owned temp container refuses; " + run.Output);
        run.Output.ShouldContain("DIAGNOSIS=RecycleContainerStateUnknown");
        File.Exists(reached).ShouldBeFalse("c1673-b: the generation binding refused before the topology layer; " + run.Output);
        File.Exists(Path.Combine(fixture.Root, "server", "recycle", "c100800000000000000000000000000000001.json"))
            .ShouldBeFalse("c1673-b: the refusal precedes the recycle journal");
    }

    // CARD-1673 (M65-T). The topology layer refuses a present owned temp container on its own: the
    // generation binding is shown a census without the project's containers (so it passes), and the
    // owned-container topology at the recycle (the temp model declares no services) still refuses
    // with the same diagnosis before any run, stop or rm and before the journal.
    [Test]
    public async Task Temp_recycle_topology_layer_refuses_a_present_owned_container_alone()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        using var fixture = new C1008HostFixture(main: false);
        await VolumeRetirementFixture.ReadyPreview(fixture);
        fixture.ReloadDocker();
        fixture.Statuses["server2-temp"]!["runnerSessions"] = 0;
        fixture.Docker["containers"]!.AsArray().Add(
            fixture.Container('7', "antiphon-runner-temp", "session-runner", running: false));
        var bound = Path.Combine(fixture.Root, "c1673-generation-bound");
        var traceBefore = fixture.Trace.Length;
        var run = await fixture.Run("retire-temp-runner", extra: $$"""
            eval "$(declare -f c1008_bind_generation | sed '1s/^c1008_bind_generation/c1673_real_bind_generation/')"
            c1008_bind_generation() {
                local c1673_census="$C1008_CENSUS"
                C1008_CENSUS="$(printf '%s' "$c1673_census" | jq -c --arg p "$C1008_PROJECT" '[.[]|select(.Config.Labels["com.docker.compose.project"]!=$p)]')"
                c1673_real_bind_generation "$@"
                C1008_CENSUS="$c1673_census"
                : > '{{bound}}'
            }
            """);
        File.Exists(bound).ShouldBeTrue("c1673-t: the generation binding passed with the container hidden; " + run.Output);
        run.Exit.ShouldBe(2, "c1673-t: the topology layer refuses the present owned temp container; " + run.Output);
        run.Output.ShouldContain("DIAGNOSIS=RecycleContainerStateUnknown");
        var observed = fixture.Trace.Skip(traceBefore).ToArray();
        observed.Count(a => a[0] == "run").ShouldBe(0, "c1673-t: no content audit before the refusal; " + run.Output);
        observed.Count(a => a[0] is "stop" or "rm" or "create" or "start").ShouldBe(0, "c1673-t: no container effect");
        fixture.Removed.ShouldBeEmpty("c1673-t: no volume removed");
        File.Exists(Path.Combine(fixture.Root, "server", "recycle", "c100800000000000000000000000000000001.json"))
            .ShouldBeFalse("c1673-t: the refusal precedes the recycle journal");
    }

    // Task 5b7656a9: the real census read (no fixture seam) streams the packet to ssh stdin and returns only the census text. Unit 65:
    // the deploy-server2 command's transport (Server2RollingOs) with the output witness's fake ssh first on its children's PATH; the
    // hold-lift cases of that witness are Server2RollingWitnessTests.
    [Test]
    public async Task Real_census_read_returns_only_the_census_text()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("ds2-census-").FullName;
        try
        {
            var bin = Path.Combine(root, "bin");
            Directory.CreateDirectory(bin);
            // The FD8 rollout lock answers ready and holds until released; anything else is a census read.
            await FixtureExecutable.WriteAsync(Path.Combine(bin, "ssh"),
                "#!/bin/sh\ncase \"$*\" in *rollout.lock*) printf 'C1008_LOCKED\\n'; read -r release; exit 0 ;; esac\nprintf '%s\\n' \"$*\" > \"$W_ROOT/argv\"\ncat > \"$W_ROOT/stdin\"\ncat \"$W_ROOT/reply\"\n");
            const string reply = "{\"volumes\":[],\"journals\":[]}\n";
            File.WriteAllText(Path.Combine(root, "reply"), reply);
            var os = new Antiphon.Nightly.Server2RollingOs(DockerStackDocuments.RepoRoot, new Dictionary<string, string>
            {
                ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"), ["W_ROOT"] = root,
            });
            var census = os.TempRetirementRead(new Antiphon.Nightly.Server2RollingCall { Sha = new string('a', 40), RunId = "c727witness00", Operation = "" });
            File.Exists(Path.Combine(root, "argv")).ShouldBeTrue("the fake ssh answered");
            var packet = Antiphon.Nightly.RollingPs.NewC1609RetirementReadPacket(
                File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, "scripts", "c1008-retirement.sh")),
                File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, "scripts", "c590-remote.sh")), "", true);
            (census.Exit, census.Stdout).ShouldBe((0, reply), "OUTPUT census count=1 types=System.String");
            File.ReadAllText(Path.Combine(root, "stdin")).ShouldBe(packet, "streamed=True");
            var proof = os.TempRetirementRead(new Antiphon.Nightly.Server2RollingCall { Sha = new string('a', 40), RunId = "c727witness00", Operation = VolumeRetirementFixture.Operation });
            (proof.Exit, proof.Stdout).ShouldBe((0, reply), "OUTPUT proof count=1 types=System.String");
            Should.NotThrow(() => Antiphon.Nightly.Server2RollingDeploy.CheckTempRetirementCensus(census.Stdout), "OUTPUT clearable ok");
        }
        finally { ReadOnlyDirectory.Delete(root); }
    }
    // CARD-1689: the temp-retirement exchange refused three different causes as the
    // same bare RecycleGitAuditUnknown, and the coordinator console shows only that
    // diagnosis. Each cause now names itself and the host file that holds its detail.
    private const string ExchangeProject = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaa1";
    private const string ExchangeNonce = "0123456789abcdef0123456789abcdef";
    private const string ExchangeOrigin = "https://fixture.invalid/card-1689/private.git";
    private static readonly string ExchangeRequest = "C1008_PRIVATE_ORIGIN repo=repos/private origin=" + ExchangeOrigin +
        " originHash=" + new string('1', 64) + " proofName=" + new string('2', 64);

    [Test]
    public async Task Exchange_inventory_refusal_names_its_check_and_detail_file()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("c1689-exchange-").FullName;
        try
        {
            var refused = await PrepareExchange(root, 2,
                "audit check=git-dir-shape status=0 repo=repos/private\nRecycleGitAuditUnknown\n", registry: "", stdin: "/dev/null");
            refused.Exit.ShouldBe(2, refused.Output);
            Diagnosis(refused.Output).ShouldBe("RecycleGitAuditUnknown audit check=git-dir-shape status=0 repo=repos/private reason=inventory detail=" +
                ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + ".out", refused.Output);
            var empty = await PrepareExchange(root, 2, "", registry: "", stdin: "/dev/null", fresh: true);
            Diagnosis(empty.Output).ShouldBe("RecycleGitAuditUnknown audit check=unclassified status= repo=. reason=inventory detail=" +
                ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + ".out", empty.Output);

            // Publication and dirty-tree refusals keep their established diagnoses.
            var unpublished = await PrepareExchange(root, 3, "", registry: "", stdin: "/dev/null", fresh: true);
            Diagnosis(unpublished.Output).ShouldBe("RecycleUnpublishedWork", unpublished.Output);
            var dirty = await PrepareExchange(root, 4, "", registry: "", stdin: "/dev/null", fresh: true);
            Diagnosis(dirty.Output).ShouldBe("RecycleWorktreeDirty", dirty.Output);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Exchange_registry_refusals_name_the_registry_cause()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("c1689-exchange-").FullName;
        try
        {
            var registry = Path.Combine(root, "server", "retirement-origins.json");
            var requests = ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + "/private-origins.txt";
            var write = "umask 077; jq -ncS --arg p " + VolumeRetirementFixture.Quote(ExchangeProject) + " --arg o " +
                VolumeRetirementFixture.Quote(ExchangeOrigin) + " ";
            var vectors = new (string Name, string Registry, string Expected)[]
            {
                ("missing", "", "RecycleGitAuditUnknown reason=registry-missing detail=" + registry),
                ("non-canonical", "umask 077; jq -nS --arg p " + VolumeRetirementFixture.Quote(ExchangeProject) +
                    " '{schema:1,projects:{($p):{origins:[]}}}' > \"$registry\"",
                    "RecycleGitAuditUnknown reason=registry-invalid detail=" + registry),
                ("writable", write + "'{schema:1,projects:{($p):{origins:[$o]}}}' > \"$registry\"; chmod 0666 \"$registry\"",
                    "RecycleGitAuditUnknown reason=registry-invalid detail=" + registry),
                ("project", write + "'{schema:1,projects:{\"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb2\":{origins:[$o]}}}' > \"$registry\"",
                    "RecycleGitAuditUnknown reason=registry-project detail=" + registry),
                ("unapproved", write + "'{schema:1,projects:{($p):{origins:[($o|rtrimstr(\".git\"))]}}}' > \"$registry\"",
                    "RecycleGitAuditUnknown reason=unapproved-origin detail=" + requests),
            };
            var seen = new List<string>();
            foreach (var vector in vectors)
            {
                var run = await PrepareExchange(root, 0, ExchangeRequest + "\n", vector.Registry, stdin: "/dev/null", fresh: seen.Count > 0);
                run.Exit.ShouldBe(2, vector.Name + "; " + run.Output);
                Diagnosis(run.Output).ShouldBe(vector.Expected, vector.Name + "; " + run.Output);
                run.Output.ShouldNotContain("C1609_PROOF_REQUEST", Case.Sensitive, vector.Name + ": the registry refuses before the exchange");
                seen.Add(vector.Expected);
            }
            seen.Distinct().Count().ShouldBe(4, "missing, invalid, project and unapproved are distinct causes");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Exchange_proof_failure_names_its_stage()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("c1689-exchange-").FullName;
        try
        {
            var registry = "umask 077; jq -ncS --arg p " + VolumeRetirementFixture.Quote(ExchangeProject) + " --arg o " +
                VolumeRetirementFixture.Quote(ExchangeOrigin) + " '{schema:1,projects:{($p):{origins:[$o]}}}' > \"$registry\"";
            var silent = await PrepareExchange(root, 0, ExchangeRequest + "\n", registry, stdin: "/dev/null");
            silent.Exit.ShouldBe(2, silent.Output);
            silent.Output.ShouldContain("C1609_PROOF_REQUEST ", Case.Sensitive, "a registered origin reaches the desktop exchange");
            Diagnosis(silent.Output).ShouldBe("RecycleGitAuditUnknown reason=proof-exchange stage=response", silent.Output);

            var reply = Path.Combine(root, "reply");
            await File.WriteAllTextAsync(reply, "C1609_PROOF_RESPONSE " + new string('0', 32) + "\n");
            var mismatched = await PrepareExchange(root, 0, ExchangeRequest + "\n", registry, stdin: reply, fresh: true);
            Diagnosis(mismatched.Output).ShouldBe("RecycleGitAuditUnknown reason=proof-exchange stage=binding", mismatched.Output);

            // No private origin: no registry read and no exchange, as before.
            var none = await PrepareExchange(root, 0, "", registry: "", stdin: "/dev/null", fresh: true);
            none.Exit.ShouldBe(0, none.Output);
            none.Output.ShouldContain("PREPARE_EXIT=0", Case.Sensitive);
            none.Output.ShouldNotContain("DIAGNOSIS=");
            File.Exists(ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + "/c590-result.json").ShouldBeTrue(none.Output);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // CARD-1689 Mutation X-3a/X-3b: a canonical, private registry that names this
    // project and lists the origin is still refused when its shape is wrong.
    [Test]
    public async Task Exchange_registry_with_a_wrong_shape_is_invalid_before_the_exchange()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("c1689-exchange-").FullName;
        try
        {
            var registry = Path.Combine(root, "server", "retirement-origins.json");
            var trusted = ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + "/trusted-origins.json";
            var write = "umask 077; jq -ncS --arg p " + VolumeRetirementFixture.Quote(ExchangeProject) + " --arg o " +
                VolumeRetirementFixture.Quote(ExchangeOrigin) + " ";
            var control = await PrepareExchange(root, 0, ExchangeRequest + "\n",
                write + "'{schema:1,projects:{($p):{origins:[$o]}}}' > \"$registry\"", stdin: "/dev/null");
            control.Output.ShouldContain("C1609_PROOF_REQUEST ", Case.Sensitive, "control: the well-shaped registry reaches the exchange");
            var vectors = new (string Name, string Program)[]
            {
                ("schema-2", "{schema:2,projects:{($p):{origins:[$o]}}}"),
                ("extra-key", "{schema:1,extra:1,projects:{($p):{origins:[$o]}}}"),
                ("duplicate-origin", "{schema:1,projects:{($p):{origins:[$o,$o]}}}"),
                ("non-guid-project", "{schema:1,projects:{($p):{origins:[$o]},\"NOT-A-GUID\":{origins:[$o]}}}"),
                ("extra-entry-key", "{schema:1,projects:{($p):{origins:[$o],note:1}}}"),
                ("empty-origin", "{schema:1,projects:{($p):{origins:[$o,\"\"]}}}"),
                ("non-string-origin", "{schema:1,projects:{($p):{origins:[$o,1]}}}"),
            };
            foreach (var vector in vectors)
            {
                var run = await PrepareExchange(root, 0, ExchangeRequest + "\n", write + "'" + vector.Program + "' > \"$registry\"",
                    stdin: "/dev/null", fresh: true);
                run.Exit.ShouldBe(2, vector.Name + "; " + run.Output);
                Diagnosis(run.Output).ShouldBe("RecycleGitAuditUnknown reason=registry-invalid detail=" + registry, vector.Name + "; " + run.Output);
                run.Output.ShouldNotContain("C1609_PROOF_REQUEST", Case.Sensitive, vector.Name + ": the registry refuses before the exchange");
                File.Exists(trusted).ShouldBeFalse(vector.Name + ": nothing is exported from an invalid registry");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // CARD-1689 Mutation X-7: the desktop approves origins from trusted-origins.json,
    // so the export carries this project's registered origins and no other project's.
    [Test]
    public async Task Exchange_exports_only_this_projects_registered_origins()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("c1689-exchange-").FullName;
        try
        {
            const string second = "https://fixture.invalid/card-1689/second.git";
            const string other = "https://fixture.invalid/card-1689/other-project.git";
            var registry = "umask 077; jq -ncS --arg p " + VolumeRetirementFixture.Quote(ExchangeProject) + " --arg o " +
                VolumeRetirementFixture.Quote(ExchangeOrigin) + " --arg s " + VolumeRetirementFixture.Quote(second) + " --arg x " +
                VolumeRetirementFixture.Quote(other) +
                " '{schema:1,projects:{($p):{origins:[$o,$s]},\"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbb2\":{origins:[$x]}}}' > \"$registry\"";
            var run = await PrepareExchange(root, 0, ExchangeRequest + "\n", registry, stdin: "/dev/null");
            Diagnosis(run.Output).ShouldBe("RecycleGitAuditUnknown reason=proof-exchange stage=response", run.Output);
            var exported = await File.ReadAllBytesAsync(ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + "/trusted-origins.json");
            var expected = "{\"origins\":[\"" + ExchangeOrigin + "\",\"" + second + "\"],\"projectId\":\"" + ExchangeProject + "\",\"schema\":1}\n";
            Encoding.UTF8.GetString(exported).ShouldBe(expected);
            exported.SequenceEqual(Encoding.UTF8.GetBytes(expected)).ShouldBeTrue("trusted-origins.json bytes");
            var memory = await VolumeRetirementFixture.Bash($$"""
                set -euo pipefail
                SERVER2_ROOT={{VolumeRetirementFixture.Quote(Path.Combine(root, "server"))}}
                C1008_PROJECT_ID={{VolumeRetirementFixture.Quote(ExchangeProject)}}
                . {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh"))}}
                requests={{VolumeRetirementFixture.Quote(ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + "/private-origins.txt")}}
                unused={{VolumeRetirementFixture.Quote(Path.Combine(root, "memory-must-not-be-written.json"))}}
                body="$(sync() { return 99; }; c1609_export_trusted_origins "$requests" "$unused" memory)"
                printf 'MEMORY_JSON %s\n' "$body"
                [ ! -e "$unused" ] && [ ! -L "$unused" ]
                if c1609_export_trusted_origins "$requests" "$unused" invalid; then exit 74; fi
                umask 077
                jq -cS --arg p "$C1008_PROJECT_ID" '.projects[$p].origins=[]' "$SERVER2_ROOT/retirement-origins.json" > "$SERVER2_ROOT/revoked.json"
                mv -T -- "$SERVER2_ROOT/revoked.json" "$SERVER2_ROOT/retirement-origins.json"
                if c1609_export_trusted_origins "$requests" "$unused" memory; then exit 73; fi
                [ "$C1609_ORIGINS_REASON" = unapproved-origin ]
                [ ! -e "$unused" ] && [ ! -L "$unused" ]
                printf 'MEMORY_REVOKED\n'
                """);
            memory.Exit.ShouldBe(0, memory.Output);
            memory.Output.ShouldContain("MEMORY_JSON " + expected.TrimEnd('\n'),
                customMessage: "fresh memory validation returns independently expected project-scoped canonical JSON without fsync");
            memory.Output.ShouldContain("MEMORY_REVOKED", customMessage: "revoking the real registry must invalidate the next memory check");
            File.Exists(Path.Combine(root, "memory-must-not-be-written.json")).ShouldBeFalse();

        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // CARD-1689 Mutation X-8: git error text ahead of the audit line never reaches the
    // console diagnosis; only the first `audit check=` line does.
    [Test]
    public async Task Exchange_inventory_diagnosis_skips_git_error_lines()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("c1689-exchange-").FullName;
        try
        {
            var refused = await PrepareExchange(root, 2,
                "fatal: unable to access 'https://user@fixture.invalid/card-1689/private.git/': Could not resolve host\n" +
                "audit check=ls-remote status=128 repo=repos/private\n" +
                "audit check=git-dir-shape status=0 repo=repos/other\n", registry: "", stdin: "/dev/null");
            refused.Exit.ShouldBe(2, refused.Output);
            var diagnosis = Diagnosis(refused.Output);
            diagnosis.ShouldBe("RecycleGitAuditUnknown audit check=ls-remote status=128 repo=repos/private reason=inventory detail=" +
                ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + ".out", refused.Output);
            diagnosis.ShouldNotContain("://");
            diagnosis.ShouldNotContain("@");
            diagnosis.ShouldNotContain("fatal:");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // CARD-1689 Mutation X-6: a request line that does not have the exact private-origin
    // shape is never approved. jq's all() treats an unmatched capture as vacuously true.
    [Test]
    public async Task Exchange_malformed_private_origin_lines_are_never_approved()
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var root = Directory.CreateTempSubdirectory("c1689-exchange-").FullName;
        try
        {
            const string spaced = "https://fixture.invalid/card-1689/private copy.git";
            var requests = ExchangeOperationRoot(root) + "/inventory-" + ExchangeNonce + "/private-origins.txt";
            var registry = "umask 077; jq -ncS --arg p " + VolumeRetirementFixture.Quote(ExchangeProject) + " --arg o " +
                VolumeRetirementFixture.Quote(ExchangeOrigin) + " --arg s " + VolumeRetirementFixture.Quote(spaced) +
                " '{schema:1,projects:{($p):{origins:[$o,$s]}}}' > \"$registry\"";
            var suffix = " originHash=" + new string('1', 64) + " proofName=" + new string('2', 64);
            var vectors = new (string Name, string Line)[]
            {
                ("repeated-suffix", ExchangeRequest + suffix),
                ("spaced-origin", "C1008_PRIVATE_ORIGIN repo=repos/private origin=" + spaced + suffix),
                ("upper-hash", "C1008_PRIVATE_ORIGIN repo=repos/private origin=" + ExchangeOrigin +
                    " originHash=" + new string('A', 64) + " proofName=" + new string('2', 64)),
            };
            var fresh = false;
            foreach (var vector in vectors)
            {
                var run = await PrepareExchange(root, 0, vector.Line + "\n", registry, stdin: "/dev/null", fresh: fresh);
                fresh = true;
                run.Exit.ShouldBe(2, vector.Name + "; " + run.Output);
                Diagnosis(run.Output).ShouldBe("RecycleGitAuditUnknown reason=unapproved-origin detail=" + requests, vector.Name + "; " + run.Output);
                run.Output.ShouldNotContain("C1609_PROOF_REQUEST", Case.Sensitive, vector.Name + ": no exchange for an unmatched request line");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    // An idle checkpoint build lock is a regular empty file nobody holds. A link,
    // bytes, a hold, and every other lock name still refuse.
    [Test]
    [Arguments("build-output-lock")]
    [Arguments("build-output-lock-common")]
    [Arguments("build-output-lock-link")]
    [Arguments("build-output-lock-bytes")]
    [Arguments("build-output-lock-held")]
    [Arguments("build-output-lock-other")]
    public void Checkpoint_build_output_lock_is_idle_only_when_empty_and_unheld(string variant)
    {
        NativeLinuxGate.Require(NativeLinuxReason);
        var output = LinuxShell(
            "node \"$repo/scripts/fixtures/c1105-git-audit.cjs\" " + variant
            + " \"$repo/scripts/c590-remote.sh\"\n", "repo");
        output.ShouldContain("PASS " + variant);
    }

    private static string ExchangeOperationRoot(string root) =>
        Path.Combine(root, "server", "retirement", VolumeRetirementFixture.Operation);

    private static string Diagnosis(string output) =>
        output.Split('\n').Where(line => line.StartsWith("DIAGNOSIS=", StringComparison.Ordinal))
            .Select(line => line["DIAGNOSIS=".Length..]).SingleOrDefault() ?? "<none>";

    // Real c1609_prepare_exchange with only the host inventory helper and the
    // c590-remote refusal writer stubbed. stdin is the desktop coordinator's reply.
    private static async Task<(int Exit, string Output)> PrepareExchange(string root, int inventoryExit, string inventory,
        string registry, string stdin, bool fresh = false)
    {
        var inventoryFile = Path.Combine(root, "inventory-lines");
        await File.WriteAllTextAsync(inventoryFile, inventory);
        var run = await VolumeRetirementFixture.Bash($$"""
            set -euo pipefail
            SERVER2_ROOT={{VolumeRetirementFixture.Quote(Path.Combine(root, "server"))}}
            registry="$SERVER2_ROOT/retirement-origins.json"
            {{(fresh ? "rm -rf -- \"$SERVER2_ROOT\"" : ":")}}
            C1008_OPERATION={{VolumeRetirementFixture.Operation}}
            C1008_PROJECT_ID={{ExchangeProject}}
            C1609_EXCHANGE=1
            C1609_PHASE_NONCE={{ExchangeNonce}}
            C1609_EXCHANGE_PROOF_ROOT={{VolumeRetirementFixture.Quote(Path.Combine(root, "control"))}}
            c1008_refuse() { printf 'DIAGNOSIS=%s\n' "$1"; exit 2; }
            c1008_audit_readonly() {
                [ "$1" = inventory ] || return 9
                cat -- {{VolumeRetirementFixture.Quote(inventoryFile)}}
                return {{inventoryExit}}
            }
            source {{VolumeRetirementFixture.Quote(Path.Combine(DockerStackDocuments.RepoRoot, "scripts/c1008-retirement.sh"))}}
            (umask 077; mkdir -p -- "$(c1609_retirement_root)")
            {{(registry.Length == 0 ? ":" : registry)}}
            code=0
            c1609_prepare_exchange < {{VolumeRetirementFixture.Quote(stdin)}} || code=$?
            printf 'PREPARE_EXIT=%s\n' "$code"
            exit "$code"
            """);
        return run;
    }
}
