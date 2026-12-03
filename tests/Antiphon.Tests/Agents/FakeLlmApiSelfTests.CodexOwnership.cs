using System.Runtime.InteropServices;
using Antiphon.FakeLlmApi;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

public partial class FakeLlmApiSelfTests
{
    [Test]
    public void Codex_owned_home_retains_unknown_file_at_public_name()
    {
        var fixture = Directory.CreateTempSubdirectory("codex-guard-");
        var previousInputs = CodexTestHome.RuntimeInputsOverride.Value;
        RealCliStubEnv.CodexLaunchOverlay? competing = null;
        try
        {
            CodexTestHome.RuntimeInputsOverride.Value = new(fixture.Parent!.FullName,
                Path.Combine(fixture.FullName, "local-app-data"), Path.Combine(fixture.FullName, "profile"));
            var candidate = Path.Combine(fixture.FullName, "codex-home");
            using var overlay = RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, fixture);
            var sentinel = Path.Combine(overlay.Env["CODEX_HOME"], "cli-output.txt");
            File.WriteAllText(sentinel, "synthetic CLI output");

            var attemptedClaim = false;
            InvalidOperationException? refusal = null;
            overlay.Dispose(() =>
            {
                attemptedClaim = true;
                refusal = RecordCodexHomeRefusal(() => competing = RealCliStubEnv.ForCodex(
                    "http://127.0.0.1:9", "stub-codex-key", candidate, fixture));
            });

            attemptedClaim.ShouldBeTrue("the same-name claim must race the directory removal");
            File.Exists(sentinel).ShouldBeTrue("the retained home must remain at its public name during a competing claim");
            File.ReadAllText(sentinel).ShouldBe("synthetic CLI output");
            refusal.ShouldNotBeNull().Message.ShouldContain("the disposable home already exists");
            Directory.GetFileSystemEntries(fixture.FullName, ".codex-discard-*").ShouldBeEmpty();
        }
        finally
        {
            competing?.Dispose();
            CodexTestHome.RuntimeInputsOverride.Value = previousInputs;
            fixture.Delete(recursive: true);
        }
    }

    [Test]
    public void Codex_owned_home_refuses_linux_arm64()
    {
        var error = Should.Throw<InvalidOperationException>(() =>
            CodexTestHome.RequireSupportedPosixOwnedHome(OSPlatform.Linux, Architecture.Arm64));

        error.Message.ShouldContain("Linux");
        error.Message.ShouldContain("x86-64");
        AssertNativeArm64HomeRefusal(OSPlatform.Linux, error.Message);
    }

    [Test]
    public void Codex_owned_home_refuses_macos_arm64()
    {
        var error = Should.Throw<InvalidOperationException>(() =>
            CodexTestHome.RequireSupportedPosixOwnedHome(OSPlatform.OSX, Architecture.Arm64));

        error.Message.ShouldContain("macOS");
        error.Message.ShouldContain("x86-64");
        AssertNativeArm64HomeRefusal(OSPlatform.OSX, error.Message);
    }

    private static void AssertNativeArm64HomeRefusal(OSPlatform platform, string expectedMessage)
    {
        if (!RuntimeInformation.IsOSPlatform(platform)
            || (RuntimeInformation.OSArchitecture != Architecture.Arm64 && RuntimeInformation.ProcessArchitecture != Architecture.Arm64))
            return;

        var fixture = Directory.CreateTempSubdirectory("codex-guard-");
        try
        {
            var candidate = Path.Combine(fixture.FullName, "codex-home");
            var error = RecordCodexHomeRefusal(() =>
            {
                using var overlay = RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, fixture);
            });
            Directory.EnumerateFileSystemEntries(fixture.FullName).ShouldBeEmpty();
            error.ShouldNotBeNull().Message.ShouldBe(expectedMessage);
        }
        finally
        {
            fixture.Delete(recursive: true);
        }
    }

    [Test]
    public void Codex_ownership_refused_canary_cleanup_preserves_internal_protected_sentinel()
    {
        var sandbox = Directory.CreateTempSubdirectory("codex-guard-");
        try
        {
            var fixture = sandbox.CreateSubdirectory("fixture");
            var candidate = Path.Combine(fixture.FullName, "codex-home");
            var protectedHome = Directory.CreateDirectory(Path.Combine(candidate, ".codex"));
            var sentinel = Path.Combine(protectedHome.FullName, "sentinel");
            File.WriteAllText(sentinel, "synthetic protected data");
            var inputs = new CodexTestHomeInputs(sandbox.Parent!.FullName, Path.Combine(sandbox.FullName, "local-app-data"), candidate);

            RealCliStubEnv.CodexLaunchOverlay? overlay = null;
            try
            {
                Should.Throw<InvalidOperationException>(() =>
                    overlay = RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, fixture, inputs));
            }
            finally
            {
                CodexRealCliStubProxyCanaryTests.CleanupExecFixture(overlay);
            }

            File.Exists(sentinel).ShouldBeTrue("canary refusal and cleanup must preserve the protected sentinel inside the fixture");
            File.ReadAllText(sentinel).ShouldBe("synthetic protected data");
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }

    [Test]
    public void Codex_ownership_public_builder_refuses_profile_under_temp_as_fixture_root()
    {
        var sandbox = Directory.CreateTempSubdirectory("codex-guard-");
        var previousInputs = CodexTestHome.RuntimeInputsOverride.Value;
        try
        {
            var profile = sandbox.CreateSubdirectory("profile");
            var protectedHome = profile.CreateSubdirectory(".codex");
            var candidate = Path.Combine(profile.FullName, "codex-home");
            CodexTestHome.RuntimeInputsOverride.Value = new(
                sandbox.Parent!.FullName, Path.Combine(sandbox.FullName, "local-app-data"), profile.FullName);

            var error = RecordCodexHomeRefusal(() =>
                RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, profile));

            Directory.Exists(candidate).ShouldBeFalse("a profile under temp cannot grant fixture ownership");
            error.ShouldNotBeNull();

            protectedHome.Delete();
            var withoutCodex = RecordCodexHomeRefusal(() =>
                RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, profile));
            Directory.Exists(candidate).ShouldBeFalse("the profile is also protected before its .codex exists");
            withoutCodex.ShouldNotBeNull();
        }
        finally
        {
            CodexTestHome.RuntimeInputsOverride.Value = previousInputs;
            sandbox.Delete(recursive: true);
        }
    }

    [Test]
    public void Codex_ownership_failed_config_seed_preserves_replacement_auth()
    {
        var root = Directory.CreateTempSubdirectory("codex-guard-");
        try
        {
            var inputs = new CodexTestHomeInputs(root.Parent!.FullName, Path.Combine(root.FullName, "local-app-data"),
                Path.Combine(root.FullName, "profile"));
            var candidate = Path.Combine(root.FullName, "codex-home");
            var auth = Path.Combine(candidate, "auth.json");
            var movedSeed = Path.Combine(candidate, "original-seed");
            var config = Path.Combine(candidate, "config.toml");
            var replaced = false;

            var error = Should.Throw<InvalidOperationException>(() => RealCliStubEnv.ForCodex(
                "http://127.0.0.1:9", "stub-codex-key", candidate, root, inputs, beforeSeedCreate: path =>
                {
                    if (Path.GetFileName(path) != "config.toml")
                        return;

                    File.Exists(auth).ShouldBeTrue("the competing writer runs after the exclusive auth create");
                    File.Move(auth, movedSeed);
                    using (File.Create(auth)) { }
                    File.WriteAllText(config, "# competing config");
                    replaced = true;
                }));

            error.Message.ShouldContain("exclusively seed");
            replaced.ShouldBeTrue();
            File.Exists(auth).ShouldBeTrue("rollback must preserve the competing auth entry");
            new FileInfo(auth).Length.ShouldBe(0, "the competing auth file was created empty");
            File.ReadAllText(config).ShouldBe("# competing config");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void Codex_ownership_parent_swap_after_validation_cannot_redirect_seed()
    {
        if (!OperatingSystem.IsLinux())
            throw new TUnit.Core.Exceptions.SkipTestException("This witness uses a Linux directory symlink.");

        var sandbox = Directory.CreateTempSubdirectory("codex-guard-");
        try
        {
            var fixture = sandbox.CreateSubdirectory("fixture");
            var foreign = sandbox.CreateSubdirectory("foreign");
            var candidate = Path.Combine(fixture.FullName, "codex-home");
            var inputs = new CodexTestHomeInputs(sandbox.Parent!.FullName, Path.Combine(sandbox.FullName, "local-app-data"),
                Path.Combine(sandbox.FullName, "profile"));
            var swapped = false;
            FileSystemInfo? alias = null;
            try
            {
                var error = RecordCodexHomeRefusal(() => RealCliStubEnv.ForCodex(
                    "http://127.0.0.1:9", "stub-codex-key", candidate, fixture, inputs, beforeHomeCreate: () =>
                    {
                        Directory.Move(fixture.FullName, Path.Combine(sandbox.FullName, "moved"));
                        alias = Directory.CreateSymbolicLink(fixture.FullName, foreign.FullName);
                        swapped = true;
                    }));

                swapped.ShouldBeTrue();
                Directory.Exists(Path.Combine(foreign.FullName, "codex-home"))
                    .ShouldBeFalse("seed creation must never follow the swapped parent");
                error.ShouldNotBeNull("the stale launch path cannot be handed to Codex");
            }
            finally
            {
                alias?.Delete();
            }
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }
}
