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

    internal static string Resolve(string? pin, string? candidate, string installed, string staging,
        IReadOnlyList<HerdrRelease> releases, Func<DirectoryInfo> extractionRoot) =>
        candidate ?? installed;
}
