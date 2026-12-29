using static Antiphon.Tests.TestHelpers.RemoteScriptContractSupport;
using System.Text.RegularExpressions;
using Antiphon.Tests.Scripts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

// CARD-0660 S2 (V-1). The phone-home runner image carries the whole native codex-cli platform
// package, verified by npm's published SHA-512 before tar runs; the state initializer seeds one
// runner-owned Codex home without ever replacing an existing file; and the runner service names
// that same home twice (CODEX_HOME for the CLI, PhoneHome__CodexHome for the auth probe). These
// are text contracts over files only a Docker build or a root process on server2 ever reads.
// The verify-card0660-codex-image command (Q-1/2; scripts/lib/Antiphon.Nightly/CodexImageQualification.cs,
// which replaced scripts/verify-card0660-codex-image.ps1 in unit 48 of the 2026-11-22 plan) executes them.
//
// Amended by operator decision ("put the codex auth file somewhere in server2 and mount it in"):
// the home is a DIRECTORY on the server2 host beside the other identity files, bind-mounted
// read-write into state-init (which seeds it) and the runner (which uses it). A directory and not
// a single auth.json file: Codex rewrites auth.json by rename on token refresh, which a single-file
// bind mount cannot survive.
[Timeout(600_000)]
[Category("Unit")]
public sealed class CodexRunnerImageContractTests
{
    private const string Version = "0.177.4";
    // Microsoft's 9.0.20 release metadata, sdk.files dotnet-sdk-linux-x64.tar.gz.
    private const string Net9SdkSha512 = "e8685293a3512178e0de1bb3c1663e31fdf9d761af705094bf833cc1ff6b9a18c543aa4141f0216503c98039c719585a6d32905b0bbb3279e93b7e7616e047c3";

    // Microsoft's 9.0.23 release metadata, the same file entry: the packs that SDK 10.0.405 selects (CARD-0916).
    private const string Net9DefaultSdkSha512 = "612bae8e90be6e69b65b904647b88a28d0d8c4d79ed4b208d9fdfa61ab34be57e6fd018ab46c3897dc08aad203380130e6af3e748f742a09aa11f8f189cab7e8";

    // npm's dist.integrity for @openai/codex@0.177.4-linux-x64, verified against the downloaded tarball on
    // 2026-12-13 (CARD-2437; sha512sum of codex-0.177.4-linux-x64.tgz equals this value in hex).
    private const string NpmIntegrity =
        "sha512-DRvCCqRt4krDATyxcEYVHHniCshGkSlDOAyZXp0APe1y9F3ZFlDnNKZSnGVtQVUPhjR/h5t4GeT8jCp/kUnfFw==";

    // Regular files in @openai/codex@0.177.4-linux-x64, counted from the extracted tarball on 2026-12-13.
    private const int PackageFiles = 45;

    private const string PackageRoot = "/opt/codex/${CODEX_VERSION}/package";
    private const string NativeBinary = PackageRoot + "/vendor/x86_64-unknown-linux-musl/bin/codex";

    private const string SeededConfig =
        "check_for_update_on_startup = false\n"
        + "cli_auth_credentials_store = \"file\"\n"
        + "forced_login_method = \"chatgpt\"\n"
        + "\n"
        + "[projects.\"/work/repos/antiphon\"]\n"
        + "trust_level = \"trusted\"\n";

    [Test]
    public void Document_extractors_use_lf_on_every_platform()
    {
        var stage = DockerStackDocuments.Stages("FROM base AS sample\r\nRUN echo ready\r\n")
            .Single();
        var service = DockerStackDocuments.Service("services:\r\n  sample:\r\n    image: sample\r\n", "sample");
        stage.Body.ShouldBe("RUN echo ready\n\n");
        service.ShouldBe("    image: sample\n\n");
        stage.Body.ShouldNotContain('\r');
        service.ShouldNotContain('\r');

        // AppendLine is LF on Linux and CRLF on Windows. Closure must join with the same explicit
        // LF as Stages and Service. Injected CRLF dockerfile text must not survive, and the helper
        // must contain no AppendLine at all: slicing Stages then Service by method order missed Closure.
        var closure = DockerStackDocuments.Closure(new[] { stage }, "sample");
        closure.ShouldBe("base\nRUN echo ready\n\n\n");
        closure.ShouldNotContain('\r');

        var helper = DockerStackDocuments.Read("tests/Antiphon.Tests/Infrastructure/DockerStackDocuments.cs");
        helper.ShouldNotContain(".AppendLine(");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_cursor_move_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[8;9Hy").ShouldBe("x y", "CUP must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_cursor_up_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[1Ay").ShouldBe("x y", "CUU must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_cursor_down_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[1By").ShouldBe("x y", "CUD must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_cursor_back_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[1Dy").ShouldBe("x y", "CUB must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_cursor_next_line_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[1Ey").ShouldBe("x y", "CNL must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_cursor_previous_line_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[1Fy").ShouldBe("x y", "CPL must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_cursor_horizontal_absolute_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[9Gy").ShouldBe("x y", "CHA must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_horizontal_vertical_position_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[8;9fy").ShouldBe("x y", "HVP must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_line_position_absolute_preserves_the_next_character()
    {
        StripVerifierCapture("x\u001b[8dy").ShouldBe("x y", "VPA must separate positioned words without eating y");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_finds_the_0160_trust_prompt_in_raw_cursor_positioned_text()
    {
        // The measured 0.160.0 control capture in the CARD-0904 investigation: one CUP per word.
        const string raw = "\u001b[8;3H\u001b[22mTrust\u001b[8;9Hthis\u001b[8;14Hfolder?\u001b[8;22HCodex";
        StripVerifierCapture(raw).ShouldContain("Trust this folder", customMessage: "0.160.0 trust control must be visible to the image row");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Verifier_still_strips_colour_and_erase_sequences()
    {
        StripVerifierCapture("A\u001b[31mB\u001b[0m\u001b[2KC").ShouldBe("ABC", "ordinary CSI must not consume following text");
        StripVerifierCapture("A\u001b[1;40rB").ShouldBe("AB", "a scroll-region CSI is not a word separator");
    }

    [Test]
    public void In_image_verifier_pins_the_same_cli_and_the_measured_package_layout()
    {
        // CARD-2437: verify-codex-image.sh grades the image against its own copy of the pin. A
        // Dockerfile bump without it fails every layout/version row at qualification time.
        var probe = Read("docker/session-runner-grok/verify-codex-image.sh");
        probe.ShouldContain("\nCODEX_VERSION=" + Version + "\n");
        probe.ShouldContain("\nPACKAGE_FILES=" + PackageFiles + "\n");
        probe.ShouldContain("# Regular files in @openai/codex@" + Version + "-linux-x64 (measured from the pinned tarball).");
        probe.ShouldContain("grep -q '\"version\": \"" + Version + "-linux-x64\"' \"$PACKAGE_ROOT/package.json\"");
        probe.ShouldContain("grep -q '\"version\": \"" + Version + "\"' \"$VENDOR/codex-package.json\"");
        Regex.Matches(probe, @"0\.[0-9]+\.[0-9]+(-linux-x64)?").Select(match => match.Value.Replace("-linux-x64", ""))
            .Where(value => value.StartsWith("0.1", StringComparison.Ordinal)).Distinct()
            .ShouldBe([Version], "no stale Codex version literal survives in the verifier");
    }

    [Test]
    public void Pin_integrity_and_install_are_in_runtime_base()
    {
        var dockerfile = Read("docker/session-runner-grok/Dockerfile");
        var stages = DockerStackDocuments.Stages(dockerfile);
        var body = stages.Single(stage => stage.Name == "runtime-base").Body.Replace("\r\n", "\n");

        // A reviewed pair: the version and the hex form of npm's published integrity.
        body.ShouldContain("ARG CODEX_VERSION=" + Version + "\n");
        var digest = Regex.Match(body, @"ARG CODEX_SHA512=([0-9a-f]{128})\n");
        digest.Success.ShouldBeTrue("the platform tarball is pinned by a 128-hex SHA-512");
        var published = Convert.ToHexStringLower(Convert.FromBase64String(NpmIntegrity["sha512-".Length..]));
        digest.Groups[1].Value.ShouldBe(published, "CODEX_SHA512 is npm's dist.integrity for the pinned tarball");

        var install = Run(body, "codex-${CODEX_VERSION}-linux-x64.tgz");
        install.ShouldContain("https://registry.npmjs.org/@openai/codex/-/codex-${CODEX_VERSION}-linux-x64.tgz");
        install.ShouldContain("| sha512sum -c -");
        Order(install, "sha512sum -c -", "tar ").ShouldBeTrue("the archive is hashed before tar runs");
        install.ShouldContain("tar --no-same-owner -xzf /opt/codex-download/codex.tgz -C /opt/codex/${CODEX_VERSION}");
        install.Contains("--strip-components", StringComparison.Ordinal)
            .ShouldBeFalse("the whole npm package keeps its package/ root and relative layout");

        // The whole platform package, root-owned and not writable by the app uid.
        install.ShouldContain("chown -R 0:0 /opt/codex");
        install.ShouldContain("chmod -R go-w /opt/codex");
        foreach (var helper in new[] { "bin/codex-code-mode-host", "codex-path/rg", "codex-resources/bwrap", "codex-package.json" })
            install.ShouldContain(PackageRoot + "/vendor/x86_64-unknown-linux-musl/" + helper);
        install.ShouldContain("ln -s " + NativeBinary + " /usr/local/bin/codex");

        // Exact version output from an isolated, non-/tmp home that is gone with the scratch tree.
        install.ShouldContain(
            "test \"$(env HOME=/opt/codex-probe CODEX_HOME=/opt/codex-probe/home /usr/local/bin/codex --version)\" = \"codex-cli ${CODEX_VERSION}\"");
        Order(install, "ln -s " + NativeBinary, "/usr/local/bin/codex --version").ShouldBeTrue();
        Order(install, "/usr/local/bin/codex --version", "rm -rf /opt/codex-download /opt/codex-probe")
            .ShouldBeTrue("download and probe scratch are removed in the same layer, last");

        // No npm shim, no unpinned install, no binary-only copy.
        dockerfile.Contains("npm install", StringComparison.Ordinal).ShouldBeFalse();
        dockerfile.Contains("@openai/codex@", StringComparison.Ordinal).ShouldBeFalse("no moving npm tag");
        install.Contains("install -m 0755", StringComparison.Ordinal).ShouldBeFalse("no binary-only copy");

        // No baked home, credential or credential name.
        foreach (var token in new[] { "ENV CODEX_HOME", "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "auth.json", "/state/codex", "/codex-home" })
            dockerfile.Contains(token, StringComparison.Ordinal).ShouldBeFalse("the image bakes " + token);

        // Both deployed targets inherit it, and nothing after runtime-base replaces the link.
        foreach (var target in new[] { stages[^1].Name, "session-testing" })
        {
            var closure = DockerStackDocuments.Closure(stages, target).Replace("\r\n", "\n");
            closure.Contains("ln -s " + NativeBinary + " /usr/local/bin/codex", StringComparison.Ordinal)
                .ShouldBeTrue(target + " inherits the Codex install");
        }

        foreach (var stage in stages.Where(stage => stage.Name is "receipt-probe" or "session-testing" or "runtime"))
            stage.Body.Contains("codex", StringComparison.OrdinalIgnoreCase)
                .ShouldBeFalse(stage.Name + " must not re-install or shadow codex");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void Net9_packs_are_pinned_verified_before_extraction_and_available_to_session_testing()
    {
        var dockerfile = Read("docker/session-runner-grok/Dockerfile");
        var stages = DockerStackDocuments.Stages(dockerfile);
        var packs = stages.Single(stage => stage.Name == "net9-packs").Body;
        packs.ShouldContain("ARG NET9_SDK_VERSION=9.0.318\n", customMessage: "pin-pair");
        packs.ShouldContain("ARG NET9_PACK_VERSION=9.0.20\n", customMessage: "pin-pair");
        Regex.Match(packs, @"ARG NET9_SDK_SHA512=([0-9a-f]{128})\n").Groups[1].Value
            .ShouldBe(Net9SdkSha512, "pin-pair: the digest must match Microsoft's pinned SDK archive");

        var install = Run(packs, "dotnet-sdk-${NET9_SDK_VERSION}-linux-x64.tar.gz");
        install.ShouldContain("https://builds.dotnet.microsoft.com/dotnet/Sdk/${NET9_SDK_VERSION}/dotnet-sdk-${NET9_SDK_VERSION}-linux-x64.tar.gz");
        install.ShouldContain("&& echo \"${NET9_SDK_SHA512}  /tmp/net9-sdk.tar.gz\" | sha512sum -c -");
        install.ShouldContain("&& tar --no-same-owner -xzf /tmp/net9-sdk.tar.gz", customMessage: "host-pack-image-owner");
        Order(install, "sha512sum -c -", "tar --no-same-owner -xzf").ShouldBeTrue("the hash must pass before extraction");
        foreach (var pack in new[] { "Microsoft.NETCore.App.Ref", "Microsoft.NETCore.App.Host.linux-x64", "Microsoft.AspNetCore.App.Ref" })
            install.ShouldContain("./packs/" + pack + "/${NET9_PACK_VERSION}", customMessage: pack switch
            {
                "Microsoft.NETCore.App.Host.linux-x64" => "host-pack-member",
                "Microsoft.NETCore.App.Ref" => "core-ref-member",
                _ => "aspnet-ref-member"
            });
        install.ShouldContain("&& rm /tmp/net9-sdk.tar.gz");

        // CARD-0916: the SDK-selected packs come from their own archive through the same install chain.
        var defaults = stages.Single(stage => stage.Name == "net9-default-packs").Body;
        defaults.ShouldContain("ARG NET9_DEFAULT_SDK_VERSION=9.0.321\n", customMessage: "default-pin-pair");
        defaults.ShouldContain("ARG NET9_DEFAULT_PACK_VERSION=9.0.23\n", customMessage: "default-pin-pair");
        defaults.ShouldContain("ARG NET9_DEFAULT_SDK_SHA512=" + Net9DefaultSdkSha512 + "\n", customMessage: "default-pin-pair");
        Run(defaults, "dotnet-sdk-${NET9_DEFAULT_SDK_VERSION}-linux-x64.tar.gz")
            .Replace("NET9_DEFAULT_", "NET9_").Replace("/opt/net9-default-packs", "/opt/net9-packs")
            .ShouldBe(install, "default-pack-install-chain");

        stages.Single(stage => stage.Name == "build").From.ShouldContain("sdk:10.0", customMessage: "sdk10-policy");
        var testing = stages.Single(stage => stage.Name == "session-testing").Body;
        Order(testing, "COPY --from=build /usr/share/dotnet /usr/share/dotnet",
            "COPY --from=net9-packs /opt/net9-packs/packs/ /usr/share/dotnet/packs/").ShouldBeTrue("packs-visible-after-sdk-copy");
        Order(testing, "COPY --from=build /usr/share/dotnet /usr/share/dotnet",
            "COPY --from=net9-default-packs /opt/net9-default-packs/packs/ /usr/share/dotnet/packs/").ShouldBeTrue("default-packs-visible-after-sdk-copy");
        dockerfile.ShouldContain("dotnet --list-sdks | grep -E '^10\\.'");

        var probe = Read("docker/session-runner-grok/verify-codex-image.sh");
        probe.ShouldContain("<FrameworkReference Include=\"Microsoft.AspNetCore.App\"", customMessage: "aspnet-framework-reference");
        probe.ShouldContain("net9-offline)");
        probe.ShouldContain("need_uid 1654");
        probe.ShouldContain("NUGET_PACKAGES=/home/app/.nuget/packages");
        probe.ShouldContain("<fallbackPackageFolders><clear/></fallbackPackageFolders>");
        probe.ShouldContain("<UseAppHost>true</UseAppHost>");
        probe.ShouldContain("dotnet build \"$project/Offline.csproj\" --no-restore");
        // The qualification grades the row for session-testing only, as uid 1654 (the command in process, CodexImageWorld).
        var qualification = new CodexImageWorld();
        qualification.Run().Lines[0].ShouldEndWith(" net9-offline=ok");
        var net9 = qualification.ProbeCall("net9-offline");
        net9[Array.IndexOf(net9, "--user") + 1].ShouldBe("1654:1654");
        var runtime = new CodexImageWorld();
        runtime.Run("runtime").Lines[0].ShouldNotContain("net9-offline");
        runtime.DockerCalls.ShouldNotContain(call => call.Contains("net9-offline"));
        var output = LinuxShell("bash \"$repo/scripts/fixtures/c913-image-contract.sh\" archive \"$repo\"\n", "repo");
        output.ShouldContain("PASS archive-digest-gates-extraction");
        output.ShouldContain("PASS host-pack-public-executable");
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void C913_Net9_probe_rejects_warm_caches_and_missing_packs()
    {
        var output = LinuxShell("bash \"$repo/scripts/fixtures/c913-image-contract.sh\" probe \"$repo\"\n", "repo");
        output.ShouldContain("PASS sources-and-fallbacks-cleared", customMessage: "sources-and-fallbacks-cleared");
        output.ShouldContain("PASS sdk-default-net9-and-net10");
        output.ShouldContain("PASS probe-boundaries-complete");
        output.ShouldNotContain("FAIL ");
    }

    // CARD-0849 C913 (V-8, PC-8 to PC-13 and PC-28 to PC-31): the image wrapper's boundaries. Until unit 48 of the 2026-11-22
    // plan this ran scripts/fixtures/c913-image-wrapper.ps1 under WSL pwsh, which faked docker and git around
    // scripts/verify-card0660-codex-image.ps1. It now runs the verify-card0660-codex-image command in process against the same
    // fake (CodexImageWorld), one world per fault, and each message keeps the fixture's case label and witness.
    [Test]
    public void C913_Image_wrapper_isolates_mounts_and_qualifies_receipts()
    {
        static string Fail(string witness, string label) => "FAIL " + witness + " [case=" + label + "]";

        var world = new CodexImageWorld();
        var run = world.Run();
        run.Exit.ShouldBe(0, Fail("wrapper-success", "wrapper-success") + "\n" + run.Output);

        var probe = world.ProbeCall("net9-offline");
        var mounts = CodexImageWorld.Mounts(probe);
        mounts.Count(mount => Regex.IsMatch(mount, @"^type=volume,source=c660q-[a-zA-Z0-9-]+-packages,target=/home/app/\.nuget/packages,volume-nocopy$"))
            .ShouldBe(1, Fail("package-mount-contract", "package-mount-contract"));
        mounts.Count(mount => Regex.IsMatch(mount, @"^type=volume,source=c660q-[a-zA-Z0-9-]+-scratch,target=/var/cache/antiphon/nuget-scratch,volume-nocopy$"))
            .ShouldBe(1, Fail("private-scratch-contract", "private-scratch-contract"));
        probe[Array.IndexOf(probe, "--network") + 1].ShouldBe("none", Fail("network-none", "network-none"));
        probe[Array.IndexOf(probe, "--user") + 1].ShouldBe("1654:1654", Fail("uid-1654", "uid-1654"));
        (probe.Contains("PhoneHome__Enabled=false") && !Regex.IsMatch(string.Join(" ", probe), "(docker.sock|/state/codex|target=/state[, ]|target=/work[, ])"))
            .ShouldBeTrue(Fail("isolated-child-allowlist", "no-sensitive-child-mounts"));

        var initializers = world.DockerCalls.Where(call => Regex.IsMatch(string.Join(" ", call), "chown 1654:1654", RegexOptions.IgnoreCase)).ToArray();
        (initializers.Length == 1 && initializers[0][^1] == "set -eu; for p in /home/app/.nuget/packages /var/cache/antiphon/nuget-scratch; do test -d \"$p\"; "
            + "test -z \"$(find \"$p\" -mindepth 1 -print -quit)\"; chown 1654:1654 \"$p\"; chmod 0700 \"$p\"; done")
            .ShouldBeTrue(Fail("owned-roots-only", "owned-roots-only"));
        var initMounts = CodexImageWorld.Mounts(initializers[0]);
        var createdPair = world.Created.Where(volume => Regex.IsMatch(volume, "-(packages|scratch)$")).ToArray();
        (createdPair.Length == 2 && initMounts.Length == 2
            && initMounts[0] == "type=volume,source=" + createdPair[0] + ",target=/home/app/.nuget/packages,volume-nocopy"
            && initMounts[1] == "type=volume,source=" + createdPair[1] + ",target=/var/cache/antiphon/nuget-scratch,volume-nocopy")
            .ShouldBeTrue(Fail("owned-init-only", "owned-init-only"));

        foreach (var fault in new[] { "child-exit", "wrong-row", "duplicate-row", "image-id", "partial-create", "revision", "dirty" })
        {
            var refusedWitness = fault switch
            {
                "revision" => "revision-mismatch-refused",
                "child-exit" => "child-exit-required",
                "wrong-row" or "duplicate-row" => "matching-row-required",
                _ => fault + "-refused",
            };
            var faulted = new CodexImageWorld { Fault = fault };
            faulted.Run(skipBuild: fault == "revision").Exit.ShouldNotBe(0, Fail(refusedWitness, fault + "-refused"));
            if (fault == "dirty") faulted.DockerCalls.ShouldBeEmpty(Fail("dirty-source-no-docker", "dirty-source-no-docker"));
            var created = faulted.Created.ToArray();
            if (fault == "partial-create") created = created.Take(1).ToArray();
            string.Join(",", faulted.Removed).ShouldBe(string.Join(",", created), Fail("cleanup-owned-volumes-only", fault + "-owned-cleanup"));
        }
    }

    [Test]
    public void State_initializer_seeds_the_mounted_host_home_without_overwrite()
    {
        var text = Read("docker/stack/init-state.sh");
        text.All(c => c < 128).ShouldBeTrue("init-state.sh stays ASCII");

        // The home is the host directory state-init mounts at /codex-home, not a directory on the
        // runner-state volume: nothing on the volume is named or created for Codex any more.
        text.ShouldContain("codex_home=/codex-home\n");
        text.Contains("/runner-state/codex", StringComparison.Ordinal).ShouldBeFalse("the volume is no longer the Codex home");
        text.Contains("/state/codex", StringComparison.Ordinal).ShouldBeFalse("wrong spelling for the state-init mount");

        // A missing mount refuses rather than seeding a directory that dies with the container.
        var home = Section(text, "codex_home=/codex-home\n", "codex_config=");
        home.ShouldContain("if [ -L \"$codex_home\" ] || [ ! -d \"$codex_home\" ]; then\n");
        home.ShouldContain("echo \"CodexHomeNotMounted path=$codex_home\" >&2\n");

        // Root (a mount Docker had to create itself) is taken over; any other owner refuses. Only
        // the directory itself is chowned and made 0700 -- never recursively, never its contents.
        home.ShouldContain("owner=$(stat -c %u \"$codex_home\")\n");
        home.ShouldContain("if [ \"$owner\" != \"0\" ] && [ \"$owner\" != \"$uid\" ]; then\n");
        home.ShouldContain("echo \"ForeignStateOwner path=$codex_home uid=$owner\" >&2\n");
        text.ShouldContain("chown \"$uid:$gid\" \"$codex_home\"\n");
        text.ShouldContain("chmod 0700 \"$codex_home\"\n");
        Order(home, "ForeignStateOwner path=$codex_home", "chown \"$uid:$gid\" \"$codex_home\"").ShouldBeTrue();
        foreach (var line in text.Split('\n').Where(line => line.Contains("$codex_home", StringComparison.Ordinal)))
        {
            Regex.IsMatch(line, @"\b(chown|chmod)\s+-R\b").ShouldBeFalse("recursive over the Codex home: " + line);
            Regex.IsMatch(line, @"\bown_tree\b").ShouldBeFalse("own_tree over the Codex home: " + line);
        }
        text.Contains("\nchown -R ", StringComparison.Ordinal).ShouldBeFalse(
            "volume ownership is per path so a vanished file does not fail init");
        // Exactly these three calls, in this order. An added own_tree, including
        // own_tree "$codex_home", would walk the operator's host home.
        text.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("own_tree ", StringComparison.Ordinal))
            .ToArray()
            .ShouldBe(new[] { "own_tree /state", "own_tree /work", "own_tree /runner-state" });

        // Only when absent: neither a regular file nor a dangling link is ever replaced.
        text.ShouldContain("codex_config=\"$codex_home/config.toml\"\n");
        text.ShouldContain("if [ ! -e \"$codex_config\" ] && [ ! -L \"$codex_config\" ]; then\n");

        // Exact bytes, from a quoted heredoc so nothing expands.
        var start = text.IndexOf("<<'CODEX_CONFIG'\n", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1, "the seeded config is a quoted heredoc");
        start += "<<'CODEX_CONFIG'\n".Length;
        var end = text.IndexOf("\nCODEX_CONFIG\n", start, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start);
        (text[start..end] + "\n").ShouldBe(SeededConfig);

        // Written to a scratch name at 0600 as the app uid, then linked in: ln refuses an existing
        // target, so a config that appears meanwhile is never clobbered.
        var seed = SeedBlock(text);
        seed.ShouldContain("umask 077\n");
        seed.ShouldContain("chown \"$uid:$gid\" \"$codex_seed\"\n");
        seed.ShouldContain("chmod 0600 \"$codex_seed\"\n");
        seed.ShouldContain("ln \"$codex_seed\" \"$codex_config\"\n");
        seed.ShouldContain("rm -f \"$codex_seed\"\n");
        Order(seed, "chmod 0600 \"$codex_seed\"", "ln \"$codex_seed\" \"$codex_config\"").ShouldBeTrue("never visible at a wider mode");
        seed.Contains("mv ", StringComparison.Ordinal).ShouldBeFalse("mv replaces an existing target");

        // Never touches credentials, sessions or stores; seeded after the volume owner check.
        foreach (var token in new[] { "auth.json", "sessions", "sqlite", ".db" })
            text.Contains(token, StringComparison.Ordinal).ShouldBeFalse("init-state touches " + token);
        Order(text, "ForeignStateOwner path=$d", "codex_home=/codex-home").ShouldBeTrue("a foreign owner refuses before any seed");
        Order(text, "ln \"$codex_seed\" \"$codex_config\"", "own_tree /state").ShouldBeTrue();
    }

    // The Codex section of init-state.sh, run for real against a directory shaped like the host
    // mount deploy-parent leaves: it already exists and may already hold the operator's sign-in.
    // The sentinel is not a credential; the seed must neither read-modify nor re-mode it.
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void State_initializer_seeds_an_existing_host_home_and_leaves_its_contents()
    {
        var text = Read("docker/stack/init-state.sh");
        var section = Section(text, "codex_home=/codex-home\n", "own_tree() {");
        var script = string.Join('\n',
            "root=\"$(mktemp -d)\"",
            "trap 'rm -rf \"$root\"' EXIT",
            "cd \"$root\"",
            "uid=\"$(id -u)\"; gid=\"$(id -g)\"",
            "export CODEX_HOME_REQUIRED=1",
            "seed() {",
            "( set -eu",
            section.Replace("codex_home=/codex-home\n", "codex_home=\"$root/codex\"\n", StringComparison.Ordinal),
            ")",
            "}",
            "mkdir -m 0755 \"$root/codex\"",
            "printf 'c660-sentinel-not-a-credential\\n' > \"$root/codex/auth.json\"",
            "chmod 0640 \"$root/codex/auth.json\"",
            "seed; echo \"existing exit=$?\"",
            "stat -c 'home=%a' \"$root/codex\"",
            "stat -c 'config=%a %F' \"$root/codex/config.toml\"",
            "printf 'entries=%s\\n' \"$(ls -A \"$root/codex\" | tr '\\n' ' ')\"",
            "stat -c 'sentinel=%a' \"$root/codex/auth.json\"",
            "printf 'sentinel-bytes=%s\\n' \"$(cat \"$root/codex/auth.json\")\"",
            "echo '--- config ---'; cat \"$root/codex/config.toml\"; echo '--- end ---'",
            "printf 'model = \"operator\"\\n' > \"$root/codex/config.toml\"",
            "seed; echo \"again exit=$?\"",
            "printf 'kept=%s\\n' \"$(cat \"$root/codex/config.toml\")\"",
            "rm -rf \"$root/codex\"",
            "seed 2>&1; echo \"missing exit=$?\"",
            "[ -e \"$root/codex\" ] || echo missing-not-created",
            "mkdir \"$root/elsewhere\"; ln -s \"$root/elsewhere\" \"$root/codex\"",
            "seed 2>&1; echo \"symlink exit=$?\"",
            "[ -e \"$root/elsewhere/config.toml\" ] || echo symlink-target-untouched",
            "") + "\n";

        var output = LinuxShell(script).Replace("\r\n", "\n");
        output.ShouldContain("existing exit=0\n");
        output.ShouldContain("home=700\n");
        output.ShouldContain("config=600 regular file\n");
        output.ShouldContain("entries=auth.json config.toml \n", customMessage: "no seed scratch is left behind");
        output.ShouldContain("sentinel=640\n", customMessage: "the seed never re-modes what the home already holds");
        output.ShouldContain("sentinel-bytes=c660-sentinel-not-a-credential\n");
        output.ShouldContain("--- config ---\n" + SeededConfig + "--- end ---\n");
        output.ShouldContain("again exit=0\n");
        output.ShouldContain("kept=model = \"operator\"\n", customMessage: "an existing config is never replaced");
        output.ShouldContain("CodexHomeNotMounted path=");
        output.ShouldContain("missing exit=43\n");
        output.ShouldContain("missing-not-created");
        output.ShouldContain("symlink exit=43\n");
        output.ShouldContain("symlink-target-untouched");
    }

    // Review 275c5757 D1. The whole init-state.sh, run for real under each compose file's
    // state-init shape: whether it mounts /codex-home and what it sets CODEX_HOME_REQUIRED to are
    // read from the compose files themselves. The base stack (and the nested child built from it)
    // has no Codex home, and antiphon and session-runner wait on its state-init succeeding, so a
    // missing mount there is skipped; only the server2 state-init refuses one.
    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public void State_initializer_runs_under_each_compose_state_init_shape()
    {
        var baseInit = DockerStackDocuments.Service(Read("docker-compose.yml"), "state-init");
        var server2Init = DockerStackDocuments.Service(Read("docker-compose.server2-runner.yml"), "state-init");
        MountsCodexHome(baseInit).ShouldBeFalse("the base state-init has no Codex home mount");
        MountsCodexHome(server2Init).ShouldBeTrue("the server2 state-init mounts the host Codex home");

        // The script's absolute roots move under a per-case $R and its fixed app uid becomes the
        // caller's, so an unprivileged shell runs every line. The quoted config heredoc is left
        // alone (its trust key follows a quote), which the byte check below proves.
        var script = Regex.Replace(Read("docker/stack/init-state.sh"),
                @"(?<=[\s=])/(state|work|runner-state|codex-home)(?=[/\s;]|$)", "$$R/$1", RegexOptions.Multiline)
            .Replace("\nuid=1654\n", "\nuid=$(id -u)\n", StringComparison.Ordinal)
            .Replace("\ngid=1654\n", "\ngid=$(id -g)\n", StringComparison.Ordinal);
        script.ShouldContain("\nuid=$(id -u)\ngid=$(id -g)\n");
        script.ShouldContain("codex_home=$R/codex-home\n");
        script.ShouldContain("for d in $R/state $R/work $R/runner-state; do\n");
        script.ShouldContain("own_tree $R/state\n");
        script.ShouldContain("own_tree $R/work\n");
        script.ShouldContain("own_tree $R/runner-state\n");
        script.Contains("chown -R ", StringComparison.Ordinal).ShouldBeFalse();
        script.Contains("INIT_STATE_SH", StringComparison.Ordinal).ShouldBeFalse();

        string Case(string name, string service, bool mounted) =>
            "run " + name + " \"" + OptionalEnv(service, "CODEX_HOME_REQUIRED") + "\" " + (mounted ? "mounted" : "absent");

        var harness = string.Join('\n',
            "root=\"$(mktemp -d)\"",
            "trap 'rm -rf \"$root\"' EXIT",
            "cat > \"$root/init-state.sh\" <<'INIT_STATE_SH'",
            script.TrimEnd('\n'),
            "INIT_STATE_SH",
            "run() {",
            "  R=\"$root/$1\"; mkdir \"$R\"",
            "  if [ \"$3\" = mounted ]; then mkdir -m 0755 \"$R/codex-home\"; fi",
            "  if [ -n \"$2\" ]; then env CODEX_HOME_REQUIRED=\"$2\" R=\"$R\" sh \"$root/init-state.sh\" > \"$root/$1.log\" 2>&1",
            "  else env -u CODEX_HOME_REQUIRED R=\"$R\" sh \"$root/init-state.sh\" > \"$root/$1.log\" 2>&1; fi",
            "  echo \"$1 exit=$?\"",
            "  sed \"s/^/$1 | /\" \"$root/$1.log\"",
            "  if [ -d \"$R/runner-state/claude\" ]; then echo \"$1 volumes=initialized\"; fi",
            "  if [ -e \"$R/codex-home\" ]; then echo \"$1 codex-home=present\"; else echo \"$1 codex-home=absent\"; fi",
            "}",
            Case("base", baseInit, MountsCodexHome(baseInit)),
            Case("server2-absent", server2Init, mounted: false),
            Case("server2-mounted", server2Init, MountsCodexHome(server2Init)),
            "stat -c 'server2-mounted home=%a' \"$root/server2-mounted/codex-home\"",
            "stat -c 'server2-mounted config=%a %F' \"$root/server2-mounted/codex-home/config.toml\"",
            "echo '--- config ---'; cat \"$root/server2-mounted/codex-home/config.toml\"; echo '--- end ---'",
            "") + "\n";

        var output = LinuxShell(harness).Replace("\r\n", "\n");

        // Base (and the nested child): no mount, no requirement. The volumes are initialized,
        // state-init exits 0 so antiphon and session-runner can start, and no Codex home appears.
        output.ShouldContain("base exit=0\n", customMessage: "the base stack's state-init must succeed without a Codex home");
        output.ShouldContain("base | state-init owned uid=");
        output.ShouldContain("base volumes=initialized\n");
        output.ShouldContain("base codex-home=absent\n", customMessage: "a skipped Codex home is never created");
        output.Contains("base | CodexHomeNotMounted", StringComparison.Ordinal).ShouldBeFalse();

        // server2 with its mount missing refuses rather than seeding a directory that dies with
        // the container.
        output.ShouldContain("server2-absent exit=43\n");
        output.ShouldContain("server2-absent | CodexHomeNotMounted path=");
        output.ShouldContain("server2-absent codex-home=absent\n");

        // server2 with its mount: seeded with the exact bytes, owned, and the volumes swept.
        output.ShouldContain("server2-mounted exit=0\n");
        output.ShouldContain("server2-mounted | state-init seeded codex config\n");
        output.ShouldContain("server2-mounted | state-init owned uid=");
        output.ShouldContain("server2-mounted volumes=initialized\n");
        output.ShouldContain("server2-mounted home=700\n");
        output.ShouldContain("server2-mounted config=600 regular file\n");
        output.ShouldContain("--- config ---\n" + SeededConfig + "--- end ---\n");

        // Only the server2 compose opts in to the refusal; the base (and child) never does.
        OptionalEnv(baseInit, "CODEX_HOME_REQUIRED").ShouldBeNull("the base state-init does not require a Codex home");
        OptionalEnv(server2Init, "CODEX_HOME_REQUIRED").ShouldBe("1", "the server2 state-init requires its Codex home");
    }

    [Test]
    public void Compose_binds_one_host_directory_as_the_codex_home()
    {
        var compose = Read("docker-compose.server2-runner.yml");
        var runner = DockerStackDocuments.Service(compose, "session-runner");
        var init = DockerStackDocuments.Service(compose, "state-init");

        DockerStackDocuments.Env(runner, "CODEX_HOME").ShouldBe("/state/codex");
        DockerStackDocuments.Env(runner, "PhoneHome__CodexHome").ShouldBe("/state/codex", "the auth probe reads the CLI's own store");

        // The same required host directory in both services, read-write (the CLI rewrites
        // auth.json by rename): state-init seeds it where init-state.sh names it, and the runner
        // mounts it exactly at CODEX_HOME.
        var initTarget = HostHomeTarget(init);
        var runnerTarget = HostHomeTarget(runner);
        var seeded = Regex.Match(Read("docker/stack/init-state.sh"), @"codex_home=(\S+)\n");
        seeded.Success.ShouldBeTrue("init-state names the Codex home");
        initTarget.ShouldBe(seeded.Groups[1].Value);
        runnerTarget.ShouldBe(DockerStackDocuments.Env(runner, "CODEX_HOME"));

        // A directory, never a single file: nothing mounts auth.json on its own.
        compose.Contains("auth.json", StringComparison.Ordinal).ShouldBeFalse("a single-file auth.json mount breaks Codex's rename-on-refresh");

        // Subscription-only: no credential name is ever configured on the runner.
        foreach (var name in new[] { "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN" })
            compose.Contains(name, StringComparison.OrdinalIgnoreCase).ShouldBeFalse("compose configures " + name);
    }

    // The host path is operator configuration on server2, beside the other identity files; the
    // docs carry the identity-table row and the one-time move of the pre-amendment sign-in.
    [Test]
    public void Stack_env_and_docs_name_the_host_codex_home()
    {
        Read("docker/stack.env.example")
            .ShouldContain("\nRUNNER_CODEX_HOME_DIR=/home/mc/antiphon-server2/secrets/codex\n");

        var docs = Read("docs/docker-stack.md");
        var row = docs.Split('\n').SingleOrDefault(line => line.StartsWith("| `secrets/codex/`", StringComparison.Ordinal));
        row.ShouldNotBeNull("the identity table has a row for the Codex home");
        foreach (var token in new[] { "**Yes**", "0700", "1654", "`deploy-parent`", "`RUNNER_CODEX_HOME_DIR`", "`/state/codex`", "`/codex-home`", "`CODEX_HOME`", "`PhoneHome__CodexHome`", "rename" })
            row.ShouldContain(token);

        // The migration: stream the file between containers with docker cp, never through a
        // terminal or the host filesystem, then fix owner and mode and check presence only.
        foreach (var command in Migration)
            docs.ShouldContain("\n" + command + "\n");
        docs.Contains("cat /state/codex", StringComparison.Ordinal).ShouldBeFalse("the migration never prints the file");

        // Review 275c5757 D2: `docker cp -a` resolves the archive's owner by name inside the target
        // and fails on a runner whose user is 0:0 (getent finds no "0:0"); chown/chmod set both.
        docs.Contains("docker cp -a", StringComparison.Ordinal).ShouldBeFalse("docker cp -a fails against a 0:0 runner");
    }

    private static readonly string[] Migration =
    [
        "i=antiphon-runner-state-init-1",
        "c=antiphon-runner-session-runner-1",
        "docker cp \"$i:/runner-state/codex/auth.json\" - | docker cp - \"$c:/state/codex/\"",
        "docker exec -u 0:0 \"$c\" chown 1654:1654 /state/codex/auth.json",
        "docker exec -u 0:0 \"$c\" chmod 0600 /state/codex/auth.json",
        "docker exec -u 1654:1654 \"$c\" stat -c '%u:%g %a %F' /state/codex/auth.json",
    ];

    // The bind target of the required RUNNER_CODEX_HOME_DIR host directory, read-write.
    private static string HostHomeTarget(string service)
    {
        const string source = "${RUNNER_CODEX_HOME_DIR:?RUNNER_CODEX_HOME_DIR is required}:";
        var entry = DockerStackDocuments.List(service, "volumes")
            .SingleOrDefault(line => line.StartsWith(source, StringComparison.Ordinal));
        entry.ShouldNotBeNull("the service binds the required host Codex home");
        var target = entry[source.Length..];
        target.Contains(':', StringComparison.Ordinal).ShouldBeFalse("the Codex home is mounted read-write: " + entry);
        return target;
    }

    private static bool MountsCodexHome(string service) =>
        DockerStackDocuments.List(service, "volumes")
            .Any(entry => entry.EndsWith(":/codex-home", StringComparison.Ordinal) || entry.Contains(":/codex-home:", StringComparison.Ordinal));

    private static string? OptionalEnv(string service, string key) =>
        service.Split('\n').Any(line => line.Trim().StartsWith(key + ":", StringComparison.Ordinal))
            ? DockerStackDocuments.Env(service, key)
            : null;

    private static string SeedBlock(string text)
    {
        // The seed's own `fi`, at the indentation of its `if` (it nests inside the mounted branch).
        var at = text.IndexOf("if [ ! -e \"$codex_config\" ]", StringComparison.Ordinal);
        var indent = text[(text.LastIndexOf('\n', at) + 1)..at];
        var close = "\n" + indent + "fi\n";
        var seed = text[at..];
        return seed[..(seed.IndexOf(close, StringComparison.Ordinal) + close.Length)];
    }

    private static string Section(string text, string from, string to)
    {
        var start = text.IndexOf(from, StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1, "init-state.sh contains " + from.Trim());
        var end = text.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        end.ShouldBeGreaterThan(start, "init-state.sh contains " + to.Trim() + " after " + from.Trim());
        return text[start..end];
    }

    // The RUN instruction (with its continuation lines) that mentions the marker.
    private static string Run(string body, string marker)
    {
        var at = body.IndexOf(marker, StringComparison.Ordinal);
        at.ShouldBeGreaterThan(-1, "runtime-base mentions " + marker);
        var start = body.LastIndexOf("\nRUN ", at, StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1);
        var lines = body[(start + 1)..].Split('\n');
        var run = new List<string>();
        foreach (var line in lines)
        {
            run.Add(line);
            if (!line.TrimEnd().EndsWith('\\'))
                break;
        }

        return string.Join("\n", run);
    }

    private static bool Order(string text, string first, string second)
    {
        var a = text.IndexOf(first, StringComparison.Ordinal);
        var b = text.IndexOf(second, StringComparison.Ordinal);
        return a >= 0 && b >= 0 && a < b;
    }

    private static string StripVerifierCapture(string raw)
    {
        var line = Read("docker/session-runner-grok/verify-codex-image.sh").Split('\n')
            .Single(line => line.TrimStart().StartsWith("sed -e 's/\\x1b", StringComparison.Ordinal));
        var command = line.Trim();
        var pipeline = command[..command.IndexOf(" > \"$log.txt\"", StringComparison.Ordinal)]
            .Replace("\"$log\"", "-", StringComparison.Ordinal);
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(raw));
        return LinuxShell("printf '%s' '" + encoded + "' | base64 -d | " + pipeline)
            .TrimEnd(' ', '\n', '\r');
    }

    private static string Read(string relative) => DockerStackDocuments.Read(relative).Replace("\r\n", "\n");
}
