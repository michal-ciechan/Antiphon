using Antiphon.FakeLlmApi;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

public partial class FakeLlmApiSelfTests
{
    [Test]
    public void Codex_owned_home_retains_unknown_file_at_public_name()
    {
        var sandbox = Directory.CreateTempSubdirectory("codex-guard-");
        var before = CodexTestHome.RuntimeInputsOverride.Value;
        try
        {
            CodexTestHome.RuntimeInputsOverride.Value = new(
                sandbox.FullName, Path.Combine(sandbox.FullName, "local-app-data"), Path.Combine(sandbox.FullName, "profile"));

            using var overlay = RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key");
            using var second = RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key");
            var home = overlay.Env["CODEX_HOME"];
            Path.IsPathFullyQualified(home).ShouldBeTrue();
            second.Env["CODEX_HOME"].ShouldNotBe(home);
            if (!OperatingSystem.IsWindows())
            {
                File.GetUnixFileMode(home).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                File.GetUnixFileMode(Path.Combine(home, "config.toml")).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var sentinel = Path.Combine(home, "cli-output.txt");
            File.WriteAllText(sentinel, "synthetic CLI output");
            overlay.Dispose();

            File.ReadAllText(sentinel).ShouldBe("synthetic CLI output");
            File.Exists(Path.Combine(home, "auth.json")).ShouldBeTrue();
            File.Exists(Path.Combine(home, "config.toml")).ShouldBeTrue();
            TestContext.Current!.Output.GetErrorOutput().ShouldContain("Retained disposable test CODEX_HOME: " + home);
        }
        finally
        {
            CodexTestHome.RuntimeInputsOverride.Value = before;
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
            var protectedHome = fixture.CreateSubdirectory("protected");
            var sentinel = Path.Combine(protectedHome.FullName, "sentinel");
            File.WriteAllText(sentinel, "synthetic protected data");
            var inputs = new CodexTestHomeInputs(
                sandbox.FullName, Path.Combine(sandbox.FullName, "local-app-data"), Path.Combine(sandbox.FullName, "profile"),
                ParentCodexHome: protectedHome.FullName);

            RealCliStubEnv.CodexLaunchOverlay? overlay = null;
            try
            {
                var error = RecordCodexHomeRefusal(() =>
                    overlay = RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, fixture, inputs));
                error.ShouldNotBeNull().Message.ShouldContain("protected directory");
            }
            finally
            {
                overlay?.Dispose(); // the moved canary's CleanupExecFixture (slice 18: Antiphon.Agents.Codex.Tests)
            }

            Directory.Exists(candidate).ShouldBeFalse();
            File.ReadAllText(sentinel).ShouldBe("synthetic protected data");
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }

    [Test]
    public void Codex_ownership_refuses_the_profile_temp_and_filesystem_roots()
    {
        var sandbox = Directory.CreateTempSubdirectory("codex-guard-");
        try
        {
            var profile = sandbox.CreateSubdirectory("profile");
            var inputs = new CodexTestHomeInputs(sandbox.FullName, Path.Combine(sandbox.FullName, "local-app-data"), profile.FullName);
            Directory.Exists(Path.Combine(profile.FullName, ".codex")).ShouldBeFalse();

            var profileCandidate = Path.Combine(profile.FullName, "home");
            AssertCodexHomeRefused(profile, profileCandidate, inputs, "protected directory");
            Directory.Exists(profileCandidate).ShouldBeFalse("a profile is protected before its .codex exists");

            var tempCandidate = Path.Combine(sandbox.FullName, "home");
            AssertCodexHomeRefused(sandbox, tempCandidate, inputs, "below the fixture temp root");
            Directory.Exists(tempCandidate).ShouldBeFalse();

            var filesystemRoot = new DirectoryInfo(Path.GetPathRoot(sandbox.FullName)!);
            AssertCodexHomeRefused(filesystemRoot, tempCandidate, inputs, "below the fixture temp root");
            Directory.Exists(tempCandidate).ShouldBeFalse();
        }
        finally
        {
            sandbox.Delete(recursive: true);
        }
    }

    [Test]
    public void Codex_ownership_exclusive_auth_create_preserves_competing_file()
    {
        var sandbox = Directory.CreateTempSubdirectory("codex-guard-");
        var fixture = sandbox.CreateSubdirectory("fixture");
        var inputs = new CodexTestHomeInputs(sandbox.FullName, Path.Combine(sandbox.FullName, "local-app-data"),
            Path.Combine(sandbox.FullName, "profile"));
        var candidate = Path.Combine(fixture.FullName, "codex-home");
        var auth = Path.Combine(candidate, "auth.json");
        var competingFileCreated = false;

        var error = Should.Throw<InvalidOperationException>(() => RealCliStubEnv.ForCodex(
            "http://127.0.0.1:9", "stub-codex-key", candidate, fixture, inputs, beforeSeedCreate: path =>
            {
                Path.GetFileName(path).ShouldBe("auth.json");
                File.Exists(auth).ShouldBeFalse("the competing writer runs after the seed preflight");
                using (new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                competingFileCreated = true;
            }));

        error.Message.ShouldContain("exclusively seed");
        competingFileCreated.ShouldBeTrue();
        new FileInfo(auth).Length.ShouldBe(0, "the competing auth file was created empty");
        File.Exists(Path.Combine(candidate, "config.toml")).ShouldBeFalse();
    }
}
