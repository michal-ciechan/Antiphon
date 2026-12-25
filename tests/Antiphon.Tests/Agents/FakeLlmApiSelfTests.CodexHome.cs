using Antiphon.FakeLlmApi;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

public partial class FakeLlmApiSelfTests
{
    [Test]
    public void ForCodex_refuses_an_ancestor_of_a_protected_home_before_seeding()
    {
        var root = Directory.CreateTempSubdirectory("codex-guard-");
        try
        {
            var fixture = root.CreateSubdirectory("fixture");
            var candidate = Path.Combine(fixture.FullName, "candidate");
            var protectedHome = Directory.CreateDirectory(Path.Combine(candidate, ".codex"));
            var inputs = new CodexTestHomeInputs(root.Parent!.FullName, Path.Combine(root.FullName, "local-app-data"), candidate);

            var error = RecordCodexHomeRefusal(() =>
                RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, fixture, inputs));

            Directory.GetFileSystemEntries(candidate).Select(Path.GetFileName).ShouldBe([".codex"],
                "refusal must precede creation of either fixture seed beside the protected home");
            Directory.GetFileSystemEntries(protectedHome.FullName).ShouldBeEmpty();
            error.ShouldNotBeNull();
            error.Message.ShouldContain("protected directory");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void ForCodex_public_entry_point_refuses_a_sibling_of_the_owned_fixture()
    {
        var root = Directory.CreateTempSubdirectory("codex-guard-");
        var previousInputs = CodexTestHome.RuntimeInputsOverride.Value;
        try
        {
            var ownedFixture = root.CreateSubdirectory("owned");
            var sibling = Path.Combine(root.FullName, "writable-sibling");
            CodexTestHome.RuntimeInputsOverride.Value = new(
                root.Parent!.FullName, Path.Combine(root.FullName, "local-app-data"), Path.Combine(root.FullName, "profile"));

            var error = RecordCodexHomeRefusal(() =>
                RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", sibling, ownedFixture));

            Directory.Exists(sibling).ShouldBeFalse("the public entry point must respect the caller-owned fixture boundary");
            error.ShouldNotBeNull();
            error.Message.ShouldContain("below the fixture temp root");

            var other = Directory.CreateDirectory(sibling);
            using var alias = CreateCodexHomeLink(Path.Combine(root.FullName, "root-alias"), other.FullName);
            var aliasHome = Path.Combine(alias.Path, "codex-home");
            var aliasError = Should.Throw<InvalidOperationException>(() =>
                RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", aliasHome, new DirectoryInfo(alias.Path)));
            aliasError.Message.ShouldContain("fixture temp root");
            Directory.GetFileSystemEntries(sibling).ShouldBeEmpty();
        }
        finally
        {
            CodexTestHome.RuntimeInputsOverride.Value = previousInputs;
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void ForCodex_public_entry_point_uses_macos_protected_path_comparison()
    {
        var root = Directory.CreateTempSubdirectory("codex-guard-");
        var previousInputs = CodexTestHome.RuntimeInputsOverride.Value;
        try
        {
            var fixture = root.CreateSubdirectory("Protected-Home");
            var candidate = Path.Combine(fixture.FullName, "codex-home");
            var inputs = new CodexTestHomeInputs(
                root.Parent!.FullName,
                Path.Combine(root.FullName, "local-app-data"),
                Path.Combine(root.FullName, "profile"),
                ParentCodexHome: Path.Combine(root.FullName, "protected-home"),
                IgnorePathCase: true);
            CodexTestHome.RuntimeInputsOverride.Value = inputs;

            var error = RecordCodexHomeRefusal(() =>
                RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", candidate, fixture));

            Directory.Exists(candidate).ShouldBeFalse("case variation must be refused before the home is created");
            error.ShouldNotBeNull();
            error.Message.ShouldContain("protected directory");

            var safeFixture = root.CreateSubdirectory("safe-fixture");
            var safeHome = Path.Combine(safeFixture.FullName, "disposable");
            using var overlay = RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", safeHome, safeFixture);
            Path.GetFileName(overlay.Env["CODEX_HOME"]).ShouldBe("disposable");
            File.Exists(Path.Combine(safeHome, "auth.json")).ShouldBeTrue();
            File.Exists(Path.Combine(safeHome, "config.toml")).ShouldBeTrue();
        }
        finally
        {
            CodexTestHome.RuntimeInputsOverride.Value = previousInputs;
        }
    }

    [Test]
    public void Stub_fixture_teardown_unlinks_directory_alias_without_touching_external_sentinel()
    {
        var fixture = Directory.CreateTempSubdirectory("codex-stub-fixture-");
        var external = Directory.CreateTempSubdirectory("codex-stub-sentinel-");
        var sentinel = Path.Combine(external.FullName, "external-sentinel");
        try
        {
            File.WriteAllText(sentinel, "synthetic sentinel");
            File.SetAttributes(sentinel, FileAttributes.ReadOnly);
            var expectedAttributes = File.GetAttributes(sentinel);
            expectedAttributes.HasFlag(FileAttributes.ReadOnly).ShouldBeTrue();
            var ownedFile = Path.Combine(fixture.FullName, "owned-file");
            File.WriteAllText(ownedFile, "fixture-owned file");
            File.SetAttributes(ownedFile, FileAttributes.ReadOnly);
            using var alias = CreateCodexHomeLink(Path.Combine(fixture.FullName, "alias"), external.FullName);
            File.Exists(Path.Combine(alias.Path, "external-sentinel")).ShouldBeTrue();

            RealCliStubBServerHarness.TryDelete(fixture.FullName);

            File.Exists(sentinel).ShouldBeTrue();
            File.GetAttributes(sentinel).ShouldBe(expectedAttributes, "teardown must never change attributes through a fixture link");
            Directory.Exists(fixture.FullName).ShouldBeFalse();
            DirectoryLink.IsLink(alias.Path).ShouldBeFalse();
        }
        finally
        {
            if (File.Exists(sentinel))
                File.SetAttributes(sentinel, FileAttributes.Normal);
            if (Directory.Exists(fixture.FullName))
            {
                var ownedFile = Path.Combine(fixture.FullName, "owned-file");
                if (File.Exists(ownedFile))
                    File.SetAttributes(ownedFile, FileAttributes.Normal);
                fixture.Delete(recursive: true);
            }
            external.Delete(recursive: true);
        }
    }

    [Test]
    public void ForCodex_retains_its_auth_seed_when_config_creation_loses_a_race()
    {
        var root = Directory.CreateTempSubdirectory("codex-guard-");
        var fixture = root.CreateSubdirectory("fixture");
        var inputs = new CodexTestHomeInputs(root.FullName,
            Path.Combine(root.FullName, "local-app-data"), Path.Combine(root.FullName, "profile"));
        var home = Path.Combine(fixture.FullName, "disposable");
        var auth = Path.Combine(home, "auth.json");
        var config = Path.Combine(home, "config.toml");
        const string competingConfig = "# another fixture writer owns this config";
        File.Exists(config).ShouldBeFalse();

        var error = Should.Throw<InvalidOperationException>(() => RealCliStubEnv.ForCodex(
            "http://127.0.0.1:9", "stub-codex-key", home, fixture, inputs, beforeSeedCreate: path =>
            {
                if (Path.GetFileName(path) == "config.toml")
                {
                    File.Exists(auth).ShouldBeTrue("config creation must fail after this call creates auth");
                    File.WriteAllText(config, competingConfig);
                }
            }));

        error.Message.ShouldContain("exclusively seed");
        File.Exists(auth).ShouldBeTrue("a failed config create must retain the auth seed already created");
        File.ReadAllText(config).ShouldBe(competingConfig);
        TestContext.Current!.Output.GetErrorOutput().ShouldContain("Retained disposable test CODEX_HOME:");
    }

    private static InvalidOperationException? RecordCodexHomeRefusal(Action launch)
    {
        try
        {
            launch();
            return null;
        }
        catch (InvalidOperationException error)
        {
            return error;
        }
    }

    [Test]
    public void ForCodex_refuses_protected_home_before_seeding()
    {
        var root = Directory.CreateTempSubdirectory("codex-guard-");
        try
        {
            var fixture = root.CreateSubdirectory("fixture");
            var profile = Path.Combine(root.FullName, "profile");
            var codexHome = Directory.CreateDirectory(Path.Combine(profile, ".codex")).FullName;
            var inputs = new CodexTestHomeInputs(root.Parent!.FullName, Path.Combine(root.FullName, "local-app-data"), profile);
            inputs.ParentCodexHome.ShouldBeNull();
            inputs.UserCodexHome.ShouldBeNull();
            Exception? refusal = null;
            try
            {
                RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", codexHome, fixture, inputs);
            }
            catch (InvalidOperationException error)
            {
                refusal = error;
            }

            Directory.GetFileSystemEntries(codexHome).Length.ShouldBe(0,
                "refusal must precede creation of either fixture seed file");
            refusal.ShouldNotBeNull("the protected fixture home must be refused");
            refusal!.Message.ShouldContain("protected directory");

            var inherited = fixture.CreateSubdirectory("inherited").FullName;
            AssertCodexHomeRefused(fixture, inherited, inputs with { ParentCodexHome = inherited }, "protected directory");
            AssertCodexHomeRefused(fixture, inherited, inputs with { UserCodexHome = inherited }, "protected directory");
            Directory.GetFileSystemEntries(inherited).Length.ShouldBe(0);

            var environmentProfile = Path.Combine(fixture.FullName, "override");
            var environmentCodex = Path.Combine(environmentProfile, ".codex");
            AssertCodexHomeRefused(fixture, environmentCodex, inputs with { EnvironmentHome = environmentProfile }, "protected directory");
            Directory.Exists(environmentProfile).ShouldBeFalse();

            var headedAppData = Path.Combine(fixture.FullName, "app-data");
            var headed = Path.Combine(headedAppData, "Antiphon", "codex-test-home");
            AssertCodexHomeRefused(fixture, Path.Combine(headed, "child"), inputs with { LocalAppData = headedAppData }, "protected directory");
            Directory.Exists(headedAppData).ShouldBeFalse();

            var xdgRoot = Path.Combine(fixture.FullName, "xdg-data");
            AssertCodexHomeRefused(fixture, Path.Combine(xdgRoot, "codex"), inputs with { XdgRoots = [xdgRoot] }, "protected directory");
            Directory.Exists(xdgRoot).ShouldBeFalse();

            var descendant = Path.Combine(codexHome, "missing", "child");
            AssertCodexHomeRefused(fixture, descendant, inputs, "protected directory");
            Directory.Exists(Path.Combine(codexHome, "missing")).ShouldBeFalse();

            using var leaf = CreateCodexHomeLink(Path.Combine(fixture.FullName, "leaf-alias"), codexHome);
            using var ancestor = CreateCodexHomeLink(Path.Combine(fixture.FullName, "ancestor-alias"), profile);
            AssertCodexHomeRefused(fixture, leaf.Path, inputs, "protected directory");
            AssertCodexHomeRefused(fixture, Path.Combine(ancestor.Path, ".codex", "missing"), inputs, "protected directory");

            if (OperatingSystem.IsWindows())
            {
                var mixedPath = ancestor.Path + "/.CoDeX\\MiSsInG";
                Directory.Exists(ancestor.Path + "/.CoDeX").ShouldBeTrue();
                AssertCodexHomeRefused(fixture, mixedPath, inputs, "protected directory");
            }

            var removedTarget = Directory.CreateDirectory(Path.Combine(root.FullName, "removed-target"));
            using var dangling = CreateCodexHomeLink(Path.Combine(fixture.FullName, "dangling"), removedTarget.FullName);
            removedTarget.Delete();
            DirectoryLink.IsLink(dangling.Path).ShouldBeTrue();
            new DirectoryInfo(dangling.Path).LinkTarget.ShouldBe(removedTarget.FullName);
            Directory.Exists(removedTarget.FullName).ShouldBeFalse();
            AssertCodexHomeRefused(fixture, Path.Combine(dangling.Path, "missing"), inputs, "could not be resolved");
            Directory.Exists(removedTarget.FullName).ShouldBeFalse();
            Directory.GetFileSystemEntries(codexHome).Length.ShouldBe(0);

            AssertCodexHomeRefused(fixture, fixture.FullName, inputs, "below the fixture temp root");
            var outsideFixture = Path.Combine(root.FullName, "outside-fixture");
            var smallerTemp = root.CreateSubdirectory("fixture-temp");
            AssertCodexHomeRefused(smallerTemp, outsideFixture, inputs, "below the fixture temp root");
            Directory.Exists(outsideFixture).ShouldBeFalse();

            CodexTestHome.IsAtOrBelow(@"c:/USERS/Example/.CODEX/Sessions", @"C:\Users\example\.codex", windows: true)
                .ShouldBeTrue();
            CodexTestHome.IsAtOrBelow(@"c:\users\example\.codex-stub", @"C:/Users/example/.codex", windows: true)
                .ShouldBeFalse();
            CodexTestHome.IsAtOrBelow("/home/example/.codex/sessions", "/home/example/.codex", windows: false)
                .ShouldBeTrue();
            CodexTestHome.IsAtOrBelow("/home/example/.CODEX/sessions", "/home/example/.codex", windows: false)
                .ShouldBeFalse();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void ForCodex_emits_five_c_args_and_openai_api_key()
    {
        var root = Directory.CreateTempSubdirectory("codex-guard-");
        var fixture = root.CreateSubdirectory("fixture");
        var profile = root.CreateSubdirectory("profile").FullName;
        var workingDirectory = fixture.CreateSubdirectory("work");
        var inputs = new CodexTestHomeInputs(root.Parent!.FullName, Path.Combine(root.FullName, "local-app-data"), profile,
            ParentCodexHome: "", UserCodexHome: "");
        using var alias = CreateCodexHomeLink(Path.Combine(fixture.FullName, "fixture-alias"), workingDirectory.FullName);
        var codexHome = Path.Combine(workingDirectory.FullName, ".codex-stub");
        Directory.Exists(codexHome).ShouldBeFalse();

        using var overlay = RealCliStubEnv.ForCodex(
            "http://127.0.0.1:9/", "stub-codex-key", Path.Combine(alias.Path, ".codex-stub"), fixture, inputs);
        overlay.Env["OPENAI_API_KEY"].ShouldBe("stub-codex-key");
        var launchHome = overlay.Env["CODEX_HOME"];
        Path.GetFileName(launchHome).ShouldBe(".codex-stub");
        Path.GetFileName(Path.GetDirectoryName(launchHome)).ShouldBe("work");
        File.Exists(Path.Combine(launchHome, "auth.json")).ShouldBeTrue();
        File.Exists(Path.Combine(codexHome, "auth.json")).ShouldBeTrue();
        File.Exists(Path.Combine(codexHome, "config.toml")).ShouldBeTrue();
        Directory.Exists(Path.Combine(profile, ".codex")).ShouldBeFalse();

        overlay.Args.Count.ShouldBe(10); // five (-c, value) pairs
        overlay.Args.Where((_, i) => i % 2 == 0).ShouldAllBe(arg => arg == "-c");
        var values = overlay.Args.Where((_, i) => i % 2 == 1).ToArray();
        values[0].ShouldBe("model_providers.stub.name=\"Stub\"");
        values[1].ShouldBe("model_providers.stub.base_url=\"http://127.0.0.1:9/v1\"");
        values[2].ShouldBe("model_providers.stub.env_key=\"OPENAI_API_KEY\"");
        values[3].ShouldBe("model_providers.stub.wire_api=\"responses\"");
        values[4].ShouldBe("model_provider=stub");

        var occupiedConfigHome = fixture.CreateSubdirectory("occupied-config").FullName;
        var config = Path.Combine(occupiedConfigHome, "config.toml");
        File.WriteAllText(config, "# existing fixture config");
        AssertCodexHomeRefused(fixture, occupiedConfigHome, inputs, "disposable home already exists");
        File.Exists(Path.Combine(occupiedConfigHome, "auth.json")).ShouldBeFalse();
        File.ReadAllText(config).ShouldBe("# existing fixture config");

        var occupiedAuthHome = fixture.CreateSubdirectory("occupied-auth").FullName;
        var auth = Path.Combine(occupiedAuthHome, "auth.json");
        using (File.Create(auth)) { }
        AssertCodexHomeRefused(fixture, occupiedAuthHome, inputs, "disposable home already exists");
        new FileInfo(auth).Length.ShouldBe(0);
        File.Exists(Path.Combine(occupiedAuthHome, "config.toml")).ShouldBeFalse();

        overlay.Dispose();
        Directory.Exists(launchHome).ShouldBeTrue("the overlay retains its home even without CLI output");
    }

    private static void AssertCodexHomeRefused(DirectoryInfo root, string home, CodexTestHomeInputs inputs, string reason)
    {
        var error = Should.Throw<InvalidOperationException>(
            () => RealCliStubEnv.ForCodex("http://127.0.0.1:9", "stub-codex-key", home, root, inputs));
        error.Message.ShouldContain(reason);
        error.Message.ShouldNotContain(home);
    }

    private static DirectoryLink CreateCodexHomeLink(string path, string target)
    {
        var link = DirectoryLink.TryCreate(path, target)
            ?? throw new IOException("Could not create the owned directory link for the Codex home test.");
        try
        {
            DirectoryLink.IsLink(path).ShouldBeTrue();
            new DirectoryInfo(path).LinkTarget.ShouldBe(target);
            Directory.Exists(path).ShouldBeTrue();
            return link;
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }
}
