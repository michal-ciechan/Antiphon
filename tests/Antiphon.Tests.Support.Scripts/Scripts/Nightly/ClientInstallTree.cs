namespace Antiphon.Tests.Scripts.Nightly;

/// <summary>A client folder with its lock and, optionally, the installed tree npm leaves for it (ClientInstallReuse reads both).</summary>
internal static class ClientInstallTree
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
}
