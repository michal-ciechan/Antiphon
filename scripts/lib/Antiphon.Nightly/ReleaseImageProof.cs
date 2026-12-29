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

    private sealed record Image(string Target, string Id, long Bytes, double Minutes);
    private sealed record Proof(int Schema, string Sha, Dictionary<string, string> Inputs, List<Image> Images,
        Dictionary<string, string> Checks, string Result);
    private sealed record Envelope(JsonElement Proof, string Digest);

    private static string Digest(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    // The runner has COPY . . so constrain the archive itself. Keep the root Dockerfile's
    // scripts/lib/*.cs glob shallow. Object mode matters for executable files.
    private static Dictionary<string, string> Inputs(NightlyHost host, string checkout, string sha)
    {
        var tree = host.RunGit(checkout, "ls-tree", "--full-tree", sha + "^{commit}", "--",
            ".dockerignore", ".gitattributes", ".editorconfig", "Dockerfile", "Dockerfile.dockerignore",
            "Directory.Build.props", "Directory.Build.targets", "Directory.Build.rsp", "global.json", "version.json",
            "client", "server", "src", "scripts/lib/", "docker/git-minimum-version.sh", "docker/session-runner-grok",
            "docker/session-testing/fakegrok-linux.sh", "docker/server/gitconfig", "docker/stack/init-state.sh");
        if (tree.ExitCode != 0) throw new NightlyRefusal("inputs-unavailable");
        var inputs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in tree.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var split = line.IndexOf('\t');
            if (split < 0) throw new NightlyRefusal("inputs-unreadable");
            var path = line[(split + 1)..];
            if (path.StartsWith("scripts/lib/", StringComparison.Ordinal) && !path.EndsWith(".cs", StringComparison.Ordinal)) continue;
            inputs.Add(path, line[..split]);
        }
        if (!inputs.ContainsKey("Dockerfile") || !inputs.ContainsKey("docker/session-runner-grok"))
            throw new NightlyRefusal("inputs-missing");
        return inputs;
    }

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

        if (proof.Schema != 1 || !ReleaseGateCredit.FullSha(proof.Sha) || proof.Inputs == null || proof.Images == null ||
            proof.Checks == null || string.IsNullOrWhiteSpace(proof.Result)) throw new NightlyRefusal("invalid");
        if (proof.Result != "passed") throw new NightlyRefusal("red:" + proof.Result);
        if (proof.Images.Count != Targets.Length || proof.Images.Where((image, i) => image == null || image.Target != Targets[i] ||
            !ImageId(image.Id) || image.Bytes <= 0 || image.Minutes < 0).Any()) throw new NightlyRefusal("images-incomplete");
        if (ReleaseImageProbe.Missing(proof.Checks) is string missing) throw new NightlyRefusal("check-missing:" + missing);

        var expected = Inputs(host, checkout, sha);
        foreach (var path in expected.Keys.Union(proof.Inputs.Keys))
            if (!expected.TryGetValue(path, out var value) || !proof.Inputs.TryGetValue(path, out var actual) || actual != value)
                throw new NightlyRefusal("tree-mismatch:" + path);
        host.Out.WriteLine($"{Name} passed built={proof.Sha} pin={sha} digest={receipt.Digest}");
    }

    private static bool ImageId(string id) => id != null && Regex.IsMatch(id, @"\Asha256:[0-9a-f]{64}\z");

    public static int Run(IReadOnlyList<string> args, string checkout, NightlyHost host, BuildSlotRunner slot)
    {
        var flags = NightlyArgs.Parse(args, ["--sha", "--context", "--output"], []);
        var sha = flags.Required("--sha");
        var context = flags.Required("--context");
        var output = flags.Required("--output");
        if (sha.Length != 40 || !ReleaseGateCredit.FullSha(sha)) throw new NightlyUsageException("--sha requires a full lowercase commit SHA");
        if (string.IsNullOrWhiteSpace(context) || string.IsNullOrWhiteSpace(output)) throw new NightlyUsageException(Usage);

        var tagPrefix = "antiphon-proof-" + Guid.NewGuid().ToString("N") + ":";
        var proof = new Proof(1, sha, new(), new(), new(), "passed");
        var exit = 0;
        var stage = "archive";
        var folder = Directory.CreateTempSubdirectory("antiphon-proof-");
        var source = Path.Combine(folder.FullName, "source");
        var tags = new List<string>();
        var docker = new[] { "docker", "--context", context };

        NightlyLaunchResult ImageCommand(params string[] arguments) =>
            host.Launch(new NightlyLaunch("docker", ["--context", context, "image", .. arguments], checkout, CaptureOutput: true));

        void Leased(string[] command, StringWriter capture = null)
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
            proof = proof with { Inputs = Inputs(host, checkout, sha) };
            var archive = host.RunGit(checkout, ["-c", "core.autocrlf=false", "-c", "core.eol=lf",
                "archive", "--format=tar", "--output=" + tar, sha, "--", .. proof.Inputs.Keys]);
            if (archive.ExitCode != 0) throw new NightlyRefusal("git-archive");
            Directory.CreateDirectory(source);
            TarFile.ExtractToDirectory(tar, source, overwriteFiles: false);

            foreach (var target in Targets)
            {
                stage = "build-" + target;
                var tag = tagPrefix + target;
                var server = target == "server";
                var file = server ? "Dockerfile" : CodexImageQualification.Dockerfile;
                tags.Add(tag);
                var started = Stopwatch.GetTimestamp();
                Leased([.. docker, "build", "--load", "--platform", "linux/amd64", "--file", file, "--target", server ? "runtime" : target,
                    "--build-arg", "SOURCE_REVISION=" + sha, "--tag", tag, "."]);
                var minutes = Stopwatch.GetElapsedTime(started).TotalMinutes;

                stage = "inspect-" + target;
                var inspect = ImageCommand("inspect", "--format", "{{.Id}} {{.Size}} " + CodexImageQualification.RevisionFormat, tag);
                var parts = inspect.StandardOutputText.Trim().Split(' ');
                if (inspect.ExitCode != 0 || parts.Length != 3 || !ImageId(parts[0]) ||
                    !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) || size <= 0)
                    throw new NightlyRefusal("identity");
                if (parts[2] != sha) throw new NightlyRefusal("revision");
                proof.Images.Add(new Image(target, parts[0], size, minutes));
                host.Out.WriteLine(FormattableString.Invariant($"{target} id={parts[0]} bytes={size} minutes={minutes:F2}"));
            }

            stage = "probe";
            using var capture = new StringWriter(CultureInfo.InvariantCulture);
            Leased([.. docker, "run", "--rm", "--pull", "never", "--network", "none", "--user", CodexImageQualification.AppUser,
                "--entrypoint", "/bin/bash", proof.Images[0].Id, "-c", ReleaseImageProbe.Script(source)], capture);
            ReleaseImageProbe.Grade(source, capture.ToString(), proof.Checks);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Fail(stage + ":" + (e is NightlyRefusal ? e.Message : e.GetType().Name));
        }
        finally
        {
            foreach (var tag in tags)
            {
                try
                {
                    if (ImageCommand("rm", tag).ExitCode != 0) Fail("remove:" + tag);
                }
                catch (Exception e) when (e is not OutOfMemoryException) { Fail("remove:" + tag); }
            }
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
