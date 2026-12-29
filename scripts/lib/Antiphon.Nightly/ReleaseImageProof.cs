// CARD-2872. The same Git projection defines what Docker receives and what a later pin must match.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly;

public static class ReleaseImageProof
{
    public const string Name = "release-image-proof";
    public const string Usage = Name + " --sha <full sha> --context <docker context> --output <candidate folder>";
    private const string FileName = Name + ".json";
    private static readonly string[] Targets = ["session-testing", "runtime", "receipt-probe", "server"];
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private sealed record Image(string Target, string Id, long Bytes, double Minutes, Dictionary<string, string> Bases);
    private sealed record Proof(int Schema, string Sha, Dictionary<string, ReleaseImageInputs.Input> Inputs, List<Image> Images,
        Dictionary<string, string> Checks, string Result);
    private sealed record Envelope(JsonElement Proof, string Digest);

    private static string Digest(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    internal static void Admit(NightlyHost host, string checkout, string sha, string candidate)
    {
        var file = Path.Combine(candidate, FileName);
        Envelope receipt;
        Proof proof;
        try
        {
            receipt = JsonSerializer.Deserialize<Envelope>(File.ReadAllBytes(file), Json);
            if (receipt == null || receipt.Proof.ValueKind != JsonValueKind.Object) throw new JsonException();
            if (Digest(receipt.Proof.GetRawText()) != receipt.Digest) throw new NightlyRefusal("digest");
            proof = receipt.Proof.Deserialize<Proof>(Json);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw new NightlyRefusal("missing"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new NightlyRefusal("unreadable"); }
        catch (JsonException) { throw new NightlyRefusal("invalid"); }

        if (proof.Schema != 2 || !ReleaseGateCredit.FullSha(proof.Sha) || proof.Inputs == null || proof.Images == null ||
            proof.Checks == null || string.IsNullOrWhiteSpace(proof.Result)) throw new NightlyRefusal("invalid");
        if (proof.Result != "passed") throw new NightlyRefusal("red:" + proof.Result);
        if (proof.Images.Count != Targets.Length || proof.Images.Where((image, i) => image == null || image.Target != Targets[i] ||
            !ImageId(image.Id) || image.Bytes <= 0 || image.Minutes < 0 || !CompleteBases(image.Bases)).Any()) throw new NightlyRefusal("images-incomplete");
        if (ReleaseImageProbe.Missing(proof.Checks) is string missing) throw new NightlyRefusal("check-missing:" + missing);

        var expected = ReleaseImageInputs.Read(checkout, sha);
        foreach (var path in expected.Keys.Union(proof.Inputs.Keys))
            if (!expected.TryGetValue(path, out var value) || !proof.Inputs.TryGetValue(path, out var actual) || actual != value)
                throw new NightlyRefusal("tree-mismatch:" + path);
        host.Out.WriteLine($"{Name} passed built={proof.Sha} pin={sha} digest={receipt.Digest}");
    }

    private static bool ImageId(string id) => id != null && Regex.IsMatch(id, @"\Asha256:[0-9a-f]{64}\z");

    private static bool CompleteBases(Dictionary<string, string> bases) =>
        bases is { Count: > 0 } && bases.All(pair => pair.Key.StartsWith("pkg:docker/", StringComparison.Ordinal) && ImageId(pair.Value));

    // Only keep Docker materials and their resolved digests. Buildx can emit SLSA v0.2 or v1.
    private static Dictionary<string, string> ReadBases(string metadata)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(metadata));
        var provenance = document.RootElement.GetProperty("buildx.build.provenance");
        var materials = provenance.TryGetProperty("buildDefinition", out var definition)
            ? definition.GetProperty("resolvedDependencies") : provenance.GetProperty("materials");
        var bases = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var material in materials.EnumerateArray())
        {
            var uri = material.GetProperty("uri").GetString();
            if (uri?.StartsWith("pkg:docker/", StringComparison.Ordinal) == true)
                bases.Add(uri, "sha256:" + material.GetProperty("digest").GetProperty("sha256").GetString());
        }
        if (!CompleteBases(bases)) throw new NightlyRefusal("bases");
        return bases;
    }

    public static int Run(IReadOnlyList<string> args, string checkout, NightlyHost host, BuildSlotRunner slot)
    {
        var flags = NightlyArgs.Parse(args, ["--sha", "--context", "--output"], []);
        var sha = flags.Required("--sha");
        var context = flags.Required("--context");
        var output = flags.Required("--output");
        if (sha.Length != 40 || !ReleaseGateCredit.FullSha(sha)) throw new NightlyUsageException("--sha requires a full lowercase commit SHA");
        if (string.IsNullOrWhiteSpace(context) || string.IsNullOrWhiteSpace(output)) throw new NightlyUsageException(Usage);

        var probeContainer = "antiphon-proof-" + Guid.NewGuid().ToString("N");
        var proof = new Proof(2, sha, new(), new(), new(), "passed");
        var exit = 0;
        var stage = "archive";
        var folder = Directory.CreateTempSubdirectory("antiphon-proof-");
        var runner = Path.Combine(folder.FullName, "runner");
        var serverSource = Path.Combine(folder.FullName, "server");
        var tags = new List<string>();
        var docker = new[] { "docker", "--context", context };
        var probeMayRemain = false;

        void Leased(string source, string[] command, StringWriter capture = null)
        {
            var code = slot(new BuildSlotOptions { Label = Name + "-" + stage, WorkingDirectory = source, Command = command }, capture);
            if (code == 0) return;
            exit = code;
            if (capture != null)
            {
                var failure = Regex.Match(capture.ToString(), @"(?m)^PROBE_FAILED ([a-z0-9.-]+)");
                if (failure.Success) throw new NightlyRefusal(failure.Groups[1].Value);
            }
            throw new NightlyRefusal("exit-" + code);
        }

        void Fail(string reason)
        {
            if (exit == 0) exit = 1;
            if (proof.Result == "passed") proof = proof with { Result = reason };
            host.Error.WriteLine(Name + " failed " + reason);
        }

        try
        {
            Directory.CreateDirectory(output);
            var tar = Path.Combine(folder.FullName, "source.tar");
            proof = proof with { Inputs = ReleaseImageInputs.Read(checkout, sha, tar) };
            TarFile.ExtractToDirectory(tar, folder.FullName, overwriteFiles: false);

            foreach (var target in Targets)
            {
                stage = "build-" + target;
                var tag = probeContainer + ":" + target;
                var server = target == "server";
                var file = server ? "Dockerfile" : CodexImageQualification.Dockerfile;
                var metadata = Path.Combine(folder.FullName, target + ".json");
                tags.Add(tag);
                var started = Stopwatch.GetTimestamp();
                Leased(server ? serverSource : runner, [.. docker, "build", "--pull", "--metadata-file", metadata,
                    "--load", "--platform", "linux/amd64", "--file", file, "--target", server ? "runtime" : target,
                    "--build-arg", "SOURCE_REVISION=" + sha, "--tag", tag, "."]);
                var minutes = Stopwatch.GetElapsedTime(started).TotalMinutes;
                var bases = ReadBases(metadata);

                stage = "inspect-" + target;
                var inspect = host.Launch(new NightlyLaunch("docker",
                    ["--context", context, "image", "inspect", "--format", "{{.Id}} {{.Size}} " + CodexImageQualification.RevisionFormat, tag],
                    checkout, CaptureOutput: true));
                var parts = inspect.StandardOutputText.Trim().Split(' ');
                if (inspect.ExitCode != 0 || parts.Length != 3 || !ImageId(parts[0]) ||
                    !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size <= 0)
                    throw new NightlyRefusal("identity");
                if (parts[2] != sha) throw new NightlyRefusal("revision");
                proof.Images.Add(new Image(target, parts[0], size, minutes, bases));
                host.Out.WriteLine(FormattableString.Invariant($"{target} id={parts[0]} bytes={size} minutes={minutes:F2}"));
            }

            stage = "probe";
            using var capture = new StringWriter(CultureInfo.InvariantCulture);
            var probe = ReleaseImageProbe.Script(runner);
            probeMayRemain = true;
            Leased(runner, [.. docker, "run", "--rm", "--name", probeContainer, "--pull", "never", "--network", "none",
                "--user", CodexImageQualification.AppUser, "--entrypoint", "/bin/bash", proof.Images[0].Id, "-c", probe], capture);
            probeMayRemain = false;
            ReleaseImageProbe.Grade(runner, capture.ToString(), proof.Checks);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fail(stage + ":" + (e is NightlyRefusal ? e.Message : e.GetType().Name));
        }
        finally
        {
            var cleanupStarted = Stopwatch.GetTimestamp();
            void Remove(params string[] args)
            {
                var failure = "remove:" + args[^1];
                var remainingMs = 30_000 - (int)Stopwatch.GetElapsedTime(cleanupStarted).TotalMilliseconds;
                try
                {
                    if (remainingMs <= 0 || host.Launch(new NightlyLaunch("docker", ["--context", context, .. args],
                        checkout, TimeoutMilliseconds: remainingMs, CaptureOutput: true, ProtectFromCtrlC: true)).ExitCode != 0)
                        Fail(failure);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { Fail(failure); }
            }

            if (probeMayRemain) Remove("container", "rm", "--force", probeContainer);
            foreach (var tag in tags) Remove("image", "rm", tag);
            try { folder.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fail("remove-archive"); }
        }

        var payload = JsonSerializer.SerializeToElement(proof, Json);
        var receipt = new Envelope(payload, Digest(payload.GetRawText()));
        var path = Path.Combine(output, FileName);
        var pending = path + "." + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(pending, JsonSerializer.SerializeToUtf8Bytes(receipt, Json));
        File.Move(pending, path, overwrite: true);
        host.Out.WriteLine($"{Name} {proof.Result} sha={sha} digest={receipt.Digest} path={path}");
        return exit;
    }
}
