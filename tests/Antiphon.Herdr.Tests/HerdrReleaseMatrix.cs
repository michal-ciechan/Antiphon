using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.SessionRunner.Tests;

internal sealed record HerdrRelease(string Version, int Protocol, string ArchiveSha256, string SchemaSha256);

internal static class HerdrReleaseMatrix
{
    internal const string ArchiveName = "herdr-windows-x86_64.zip";

    internal static string Checkout { get; } = FindCheckout();
    private static string Fixtures => Path.Combine(Checkout, "tests", "Antiphon.Herdr.Tests", "Fixtures", "Herdr");
    internal static string Staging => Path.Combine(Checkout, "bin-c2456-releases");

    private static string FindCheckout()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "src", "Antiphon.SessionRunner.Herdr", "HerdrClient.cs")))
                return dir.FullName;
        throw new DirectoryNotFoundException("No Antiphon checkout above the Herdr test assembly.");
    }

    internal static HerdrRelease[] Read()
    {
        var bytes = File.ReadAllBytes(Path.Combine(Fixtures, "releases.json"));
        if (Digest(bytes) != "89548aa02cd8b900909ad5ea0d898db41622e4904b08999b77dd7716c5f56893")
            throw new InvalidDataException("Herdr version, protocol or release digest bindings changed.");
        return JsonSerializer.Deserialize<HerdrRelease[]>(bytes, JsonSerializerOptions.Web)!;
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static JsonNode Schema(HerdrRelease release)
    {
        var bytes = File.ReadAllBytes(Path.Combine(Fixtures, release.SchemaSha256 + ".schema.json"));
        var actual = Digest(bytes);
        if (actual != release.SchemaSha256)
            throw new InvalidDataException($"Herdr {release.Version} schema SHA-256 {actual}, expected {release.SchemaSha256}.");
        return JsonNode.Parse(bytes)!;
    }

    internal static string Candidate(string? candidate, string installed)
    {
        if (candidate is not null && !File.Exists(candidate))
            throw new FileNotFoundException("Explicit Herdr candidate does not exist.", candidate);
        return candidate ?? installed;
    }

    internal static string Resolve(string? pin, string? candidate, string installed, string staging,
        IReadOnlyList<HerdrRelease> releases, Func<DirectoryInfo> extractionRoot)
    {
        if (pin is null) return Candidate(candidate, installed);

        var release = releases.SingleOrDefault(r => r.Version == pin)
            ?? throw new InvalidDataException($"Unknown Herdr release '{pin}'.");
        var path = Path.Combine(staging, release.Version, ArchiveName);
        if (!File.Exists(path)) throw new FileNotFoundException($"Missing Herdr {pin} archive.", path);
        using var input = File.OpenRead(path);
        var hash = Convert.ToHexStringLower(SHA256.HashData(input));
        if (hash != release.ArchiveSha256)
            throw new InvalidDataException($"Herdr {pin} archive SHA-256 {hash}, expected {release.ArchiveSha256}.");
        input.Position = 0;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        var executables = zip.Entries.Where(e => e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        if (executables.Count != 1 || !executables[0].Name.Equals("herdr.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Herdr {pin} archive must contain exactly one executable named herdr.exe.");
        if (zip.Entries.Any(e => Path.IsPathRooted(e.FullName) || e.FullName.Split('/', '\\').Contains("..")))
            throw new InvalidDataException($"Herdr {pin} archive escapes the extraction directory.");
        var root = extractionRoot();
        zip.ExtractToDirectory(root.FullName);
        return Path.Combine(root.FullName, executables[0].FullName.Replace('/', Path.DirectorySeparatorChar));
    }

    internal static void RequireReady(HerdrServerInfo info, string ownedInstance, HerdrRelease? release)
    {
        if (info.InstanceId != ownedInstance)
            throw new InvalidDataException("Herdr ping did not come from the owned process.");
        if (release is not null && (info.Version != release.Version || info.Protocol != release.Protocol))
            throw new InvalidDataException($"Expected Herdr {release.Version}/{release.Protocol}, observed {info.Version}/{info.Protocol}.");
    }
}

/// <summary>Own a single verified release for the lifetime of this test host.</summary>
public sealed class HerdrReleaseSession
{
    private static DirectoryInfo? _root;
    internal static HerdrRelease? Release { get; private set; }
    internal static string? Executable { get; private set; }
    internal static string? Pin => Environment.GetEnvironmentVariable("ANTIPHON_HERDR_TEST_VERSION");

    [TUnit.Core.Before(TUnit.Core.HookType.TestSession)]
    public static void Prepare()
    {
        if (Pin is not { } pin) return;
        if (!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable(HerdrLiveSession.EnvFlag) != "1")
            throw new InvalidOperationException("Pinned Herdr contracts require Windows and ANTIPHON_HEADED_TESTS=1.");
        var releases = HerdrReleaseMatrix.Read();
        try
        {
            Executable = HerdrReleaseMatrix.Resolve(pin, null, "", HerdrReleaseMatrix.Staging, releases,
                () => _root = Directory.CreateTempSubdirectory("herdr-release-"));
            Release = releases.Single(r => r.Version == pin);
        }
        catch
        {
            Cleanup();
            throw;
        }
    }

    [TUnit.Core.After(TUnit.Core.HookType.TestSession)]
    public static void Cleanup()
    {
        Release = null;
        Executable = null;
        Interlocked.Exchange(ref _root, null)?.Delete(true);
    }
}
