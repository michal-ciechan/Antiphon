// GitHub #255: run Antiphon's real herdr contract rows (HerdrContractTests, HerdrWireContractTests) against a new herdr
// release. The Windows release zip is downloaded into a new empty directory, its SHA-256 is checked against the digest
// GitHub records for the asset (no digest, or a mismatch, and nothing runs), it is unzipped there, and the rows run from
// the checkout with ANTIPHON_HEADED_TESTS=1 and ANTIPHON_HERDR_EXE naming the herdr.exe inside. The rows start their own
// private `herdr --session <unique> server` with an isolated home, never the operator's herdr
// (docs/herdr-sessions.md, "Herdr contract tests"). The directory is removed afterwards. ASCII only.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Antiphon.Nightly
{
    /// <summary>
    /// GitHub #255: how a contract run went. <see cref="Ran"/> false: nothing ran, and <see cref="Note"/> says why (not Windows,
    /// no Windows asset, no digest, a digest mismatch).
    /// </summary>
    public sealed record HerdrContractResult(bool Ran, int Passed, int Failed, int Skipped, IReadOnlyList<string> FailedRows, string Note)
    {
        public bool HostFailed { get; init; }

        public static HerdrContractResult NotRun(string note) => new HerdrContractResult(false, 0, 0, 0, Array.Empty<string>(), note);
    }

    /// <summary>GitHub #255: runs the real contract rows against a release. Tests use a fake: no test downloads or starts herdr.</summary>
    public interface IHerdrContractRunner
    {
        Task<HerdrContractResult> RunAsync(HerdrRelease release, string repoRoot, CancellationToken ct);
    }

    /// <summary>GitHub #255: the real runner. Windows only: the rows need herdr's Windows build and ConPTY.</summary>
    public sealed class ProcessHerdrContractRunner : IHerdrContractRunner
    {
        public const string WindowsAsset = "herdr-windows-x86_64.zip";
        public const string TestProject = "tests/Antiphon.Herdr.Tests/Antiphon.Herdr.Tests.csproj";
        public const string RowFilter = "/*/*/Herdr*ContractTests/*";

        private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(40);
        private readonly HttpClient _download;

        public ProcessHerdrContractRunner(HttpClient download)
        {
            _download = download ?? throw new ArgumentNullException(nameof(download));
        }

        public async Task<HerdrContractResult> RunAsync(HerdrRelease release, string repoRoot, CancellationToken ct)
        {
            if (!OperatingSystem.IsWindows())
                return HerdrContractResult.NotRun("the real contract rows need Windows; not run");
            var asset = release.Assets.FirstOrDefault(a => string.Equals(a.Name, WindowsAsset, StringComparison.Ordinal));
            if (asset is null)
                return HerdrContractResult.NotRun(release.Tag + " has no " + WindowsAsset + "; not run");
            if (ExpectedSha256(asset.Digest) is null)
                return HerdrContractResult.NotRun(release.Tag + "'s " + WindowsAsset + " has no SHA-256 digest; not run");

            var dir = Path.Combine(Path.GetTempPath(), "antiphon-herdr-upstream", Safe(release.Tag) + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(dir);
            try
            {
                var zip = Path.Combine(dir, WindowsAsset);
                byte[] bytes;
                try
                {
                    bytes = await _download.GetByteArrayAsync(asset.DownloadUrl, ct);
                }
                catch (HttpRequestException e)
                {
                    return HerdrContractResult.NotRun(WindowsAsset + " could not be downloaded: " + e.Message);
                }

                var mismatch = VerifyDigest(bytes, asset.Digest);
                if (mismatch is not null)
                    return HerdrContractResult.NotRun(mismatch + "; not run");
                await File.WriteAllBytesAsync(zip, bytes, ct);
                var unpacked = Path.Combine(dir, "herdr");
                ZipFile.ExtractToDirectory(zip, unpacked);
                var exe = Directory.EnumerateFiles(unpacked, "herdr.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (exe is null)
                    return HerdrContractResult.NotRun(WindowsAsset + " has no herdr.exe; not run");
                return await RunRowsAsync(exe, repoRoot, ct);
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        /// <summary><c>sha256:&lt;64 hex&gt;</c> to the lowercase hex; null for anything else.</summary>
        public static string ExpectedSha256(string digest)
        {
            var match = Regex.Match(digest ?? "", "^sha256:([0-9a-fA-F]{64})$");
            return match.Success ? match.Groups[1].Value.ToLowerInvariant() : null;
        }

        /// <summary>Null when <paramref name="bytes"/> hash to the digest; otherwise what differs.</summary>
        public static string VerifyDigest(byte[] bytes, string digest)
        {
            var expected = ExpectedSha256(digest);
            if (expected is null)
                return "the asset has no SHA-256 digest";
            var actual = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            return actual == expected ? null : "SHA-256 mismatch: GitHub records " + expected + ", the download is " + actual;
        }

        /// <summary>The run's counts and failed rows from the test platform's summary (<c>failed N</c>, <c>failed Name (12ms)</c>).</summary>
        public static HerdrContractResult ParseRun(string output, int exitCode)
        {
            int Count(string label)
            {
                var m = Regex.Match(output, "^\\s*" + label + ":\\s*(\\d+)\\s*$", RegexOptions.Multiline);
                return m.Success ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
            }

            var failedRows = Regex.Matches(output, "^\\s*failed\\s+(\\S.*?)\\s+\\(\\d", RegexOptions.Multiline).Cast<Match>()
                .Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();
            var passed = Count("succeeded");
            var failed = Count("failed");
            var skipped = Count("skipped");
            if (exitCode != 0 && !(exitCode == TestHostExit.TestFailed && (failed > 0 || failedRows.Count > 0)))
                return HerdrContractResult.NotRun(TestHostExit.Describe(exitCode, output)) with { HostFailed = true };
            var note = exitCode == 0 ? "contract rows passed" : failed > 0 ? "contract rows failed" : "the contract run exited " + exitCode;
            return new HerdrContractResult(true, passed, Math.Max(failed, failedRows.Count), skipped, failedRows, note);
        }

        internal static void ConfigureCandidate(ProcessStartInfo start, string exe)
        {
            // A matrix pin takes precedence over the verified download in the contract host.
            start.Environment.Remove("ANTIPHON_HERDR_TEST_VERSION");
            start.Environment["ANTIPHON_HEADED_TESTS"] = "1";
            start.Environment["ANTIPHON_HERDR_EXE"] = exe;
        }

        private static async Task<HerdrContractResult> RunRowsAsync(string exe, string repoRoot, CancellationToken ct)
        {
            var start = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = repoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            foreach (var a in new[] { "run", "--project", TestProject, "-c", "Release", "--", "--treenode-filter", RowFilter })
                start.ArgumentList.Add(a);
            ConfigureCandidate(start, exe);
            var output = new StringBuilder();
            using var process = new Process { StartInfo = start };
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (output) output.AppendLine(e.Data); };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Timeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return HerdrContractResult.NotRun("the contract run did not finish within " + Timeout.TotalMinutes + " minutes and was stopped") with { HostFailed = true };
            }

            lock (output)
                return ParseRun(output.ToString(), process.ExitCode);
        }

        private static string Safe(string tag) => Regex.Replace(tag ?? "release", "[^A-Za-z0-9._-]", "_");
    }
}
