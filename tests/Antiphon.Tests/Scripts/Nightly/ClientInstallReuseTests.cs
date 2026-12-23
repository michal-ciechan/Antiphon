using Antiphon.Nightly;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts.Nightly;

/// <summary>
/// The nightly client install's reuse rule (ClientInstallReuse): node_modules is reused only when a verified install of the
/// same package.json, package-lock.json and node left its stamp, and the installed tree still matches the lock.
/// </summary>
[Category("Unit")]
public sealed class ClientInstallReuseTests
{
    internal const string Manifest = "{ \"name\": \"client\", \"devDependencies\": { \"a\": \"^1.0.0\" } }\n";

    /// <summary>A lock with one installed package and one optional package for another platform.</summary>
    internal static string Lock(string version = "1.0.0") => """
        {
          "name": "client", "lockfileVersion": 3, "requires": true,
          "packages": {
            "": { "name": "client", "devDependencies": { "a": "^1.0.0" } },
            "node_modules/a": { "version": "VERSION", "resolved": "https://registry.npmjs.org/a/-/a-VERSION.tgz", "integrity": "sha512-VERSION", "dev": true },
            "node_modules/@x/aix-only": { "version": "2.0.0", "resolved": "https://registry.npmjs.org/@x/aix-only/-/aix-only-2.0.0.tgz", "integrity": "sha512-B", "dev": true, "optional": true, "os": [ "aix" ] }
          }
        }
        """.Replace("VERSION", version, StringComparison.Ordinal);

    /// <summary>npm's record of what it installed: the lock's tree without the other platform's optional package.</summary>
    internal static string Installed(string version = "1.0.0", string extra = "") => """
        {
          "name": "client", "lockfileVersion": 3, "requires": true,
          "packages": {
            "node_modules/a": { "version": "VERSION", "resolved": "https://registry.npmjs.org/a/-/a-VERSION.tgz", "integrity": "sha512-VERSION", "dev": true }EXTRA
          }
        }
        """.Replace("VERSION", version, StringComparison.Ordinal).Replace("EXTRA", extra, StringComparison.Ordinal);

    internal static void WriteClient(string client, string lockVersion = "1.0.0")
    {
        Directory.CreateDirectory(client);
        File.WriteAllText(Path.Combine(client, "package.json"), Manifest);
        File.WriteAllText(Path.Combine(client, "package-lock.json"), Lock(lockVersion));
    }

    internal static void WriteInstalled(string client, string version = "1.0.0", string extra = "")
    {
        Directory.CreateDirectory(Path.Combine(client, "node_modules"));
        File.WriteAllText(Path.Combine(client, "node_modules", ".package-lock.json"), Installed(version, extra));
    }

    [Test]
    public void A_verified_install_of_the_same_inputs_is_reused()
    {
        using var fixture = NightlyFixture.Create("install-reuse");
        var client = fixture.PathOf("client");
        WriteClient(client);
        WriteInstalled(client);
        var key = ClientInstallReuse.Key(client, () => "v24.22.3")!;

        ClientInstallReuse.TreeDifferences(client).ShouldBeEmpty("an optional package for another platform may be absent");
        ClientInstallReuse.ReuseRefusal(client, key).ShouldBe("node_modules has no verified install");
        ClientInstallReuse.WriteStamp(client, key);
        ClientInstallReuse.ReuseRefusal(client, key).ShouldBe("");
    }

    [Test]
    public void The_key_follows_package_json_the_lock_and_node()
    {
        using var fixture = NightlyFixture.Create("install-key");
        var client = fixture.PathOf("client");
        Directory.CreateDirectory(client);
        var asked = 0;
        ClientInstallReuse.Key(client, () => { asked++; return "v24.22.3"; }).ShouldBeNull();
        asked.ShouldBe(0, "without a lock nothing is reused, so node is never asked");

        WriteClient(client);
        var key = ClientInstallReuse.Key(client, () => "v24.22.3")!;
        ClientInstallReuse.Key(client, () => "v24.22.3").ShouldBe(key);
        ClientInstallReuse.Key(client, () => "v26.0.0").ShouldNotBe(key);
        File.WriteAllText(Path.Combine(client, "package.json"), Manifest.Replace("^1.0.0", "^1.1.0", StringComparison.Ordinal));
        ClientInstallReuse.Key(client, () => "v24.22.3").ShouldNotBe(key);
        WriteClient(client, "1.0.1");
        ClientInstallReuse.Key(client, () => "v24.22.3").ShouldNotBe(key);
    }

    [Test]
    public void A_changed_key_or_a_changed_tree_is_not_reused()
    {
        using var fixture = NightlyFixture.Create("install-refuse");
        var client = fixture.PathOf("client");
        WriteClient(client);
        WriteInstalled(client);
        var key = ClientInstallReuse.Key(client, () => "v24.22.3")!;
        ClientInstallReuse.WriteStamp(client, key);

        ClientInstallReuse.ReuseRefusal(client, null).ShouldBe("client/package.json or client/package-lock.json is missing");
        ClientInstallReuse.ReuseRefusal(client, key + "x").ShouldBe("package.json, package-lock.json or node changed since the last verified install");
        WriteInstalled(client, "1.0.1");
        ClientInstallReuse.ReuseRefusal(client, key).ShouldBe("node_modules differs from package-lock.json: node_modules/a: version locked 1.0.0, installed 1.0.1");
        ClientInstallReuse.ClearStamp(client);
        ClientInstallReuse.ReuseRefusal(client, key).ShouldBe("node_modules has no verified install");
    }

    [Test]
    public void Each_difference_from_the_lock_is_named()
    {
        using var fixture = NightlyFixture.Create("install-diff");
        var client = fixture.PathOf("client");
        WriteClient(client);
        ClientInstallReuse.TreeDifferences(client).ShouldBe(["node_modules/.package-lock.json is missing"]);

        WriteInstalled(client, extra: ",\n    \"node_modules/b\": { \"version\": \"3.0.0\" }");
        ClientInstallReuse.TreeDifferences(client).ShouldBe(["node_modules/b: installed, not locked"]);

        File.WriteAllText(Path.Combine(client, "node_modules", ".package-lock.json"), "{ \"packages\": {} }");
        ClientInstallReuse.TreeDifferences(client).ShouldBe(["node_modules/a: locked, not installed"]);

        File.WriteAllText(Path.Combine(client, "node_modules", ".package-lock.json"),
            Installed().Replace("sha512-1.0.0", "sha512-other", StringComparison.Ordinal));
        ClientInstallReuse.TreeDifferences(client).ShouldBe(["node_modules/a: integrity locked sha512-1.0.0, installed sha512-other"]);
    }

    [Test]
    public void The_lint_cache_is_removed_after_an_install()
    {
        using var fixture = NightlyFixture.Create("install-lint-cache");
        var client = fixture.PathOf("client");
        var cache = Path.Combine(client, "node_modules", ".tmp", "eslintcache");
        var buildInfo = Path.Combine(client, "node_modules", ".tmp", "tsconfig.app.tsbuildinfo");
        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        File.WriteAllText(cache, "stale");
        File.WriteAllText(buildInfo, "kept");
        ClientInstallReuse.ClearLintCache(client);
        File.Exists(cache).ShouldBeFalse();
        File.Exists(buildInfo).ShouldBeTrue("the TypeScript build info records what it read, so it stays valid across an install");
    }
}
