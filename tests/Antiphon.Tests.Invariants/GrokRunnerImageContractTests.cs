using Antiphon.Tests.Infrastructure;
using static Antiphon.Tests.TestHelpers.RemoteScriptContractSupport;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.Tests.Scripts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
public sealed class GrokRunnerImageContractTests
{
    private const string Version = "1.0.41";
    private const string Sha256 = "9ce03ed23e16ea01072b4496263d6213a27899e1e3e107f008d36edf82e70407";

    [Test]
    public void Qualified_pin_agrees_with_install_assertion_docs_fixtures_and_verifiers()
    {
        var image = Read("docker/session-runner-grok/Dockerfile");
        var runtime = DockerStackDocuments.Stages(image).Single(stage => stage.Name == "runtime-base").Body;
        var installed = Regex.Match(runtime, @"(?m)^ARG GROK_VERSION=(\d+\.\d+\.\d+)$");
        installed.Success.ShouldBeTrue();
        installed.Groups[1].Value.ShouldBe(Version, "only the captured 120x30 dashboard version is qualified");
        var digest = Regex.Match(runtime, @"(?m)^ARG GROK_SHA256=([0-9a-f]{64})$");
        digest.Success.ShouldBeTrue();
        digest.Groups[1].Value.ShouldBe(Sha256, "the qualified artifact retains its reviewed digest");
        runtime.ShouldNotContain("x.ai/cli/install.sh");
        runtime.ShouldContain("curl -fsSL -o /tmp/grok-download/grok \"https://x.ai/cli/grok-${GROK_VERSION}-linux-x86_64\"");
        const string checksum = "printf '%s  %s\\n' \"${GROK_SHA256}\" /tmp/grok-download/grok | sha256sum --check --strict";
        const string install = "install -m 0755 /tmp/grok-download/grok /usr/local/bin/grok";
        const string versionProbe = "/usr/local/bin/grok --version | grep -F \"${GROK_VERSION}\"";
        runtime.ShouldContain(checksum);
        runtime.ShouldContain("[ \"${grok_checksum_status}\" = \"/tmp/grok-download/grok: OK\" ]");
        runtime.ShouldContain(install);
        runtime.ShouldContain(versionProbe);
        runtime.IndexOf(checksum, StringComparison.Ordinal).ShouldBeLessThan(runtime.IndexOf(install, StringComparison.Ordinal));
        runtime.IndexOf(install, StringComparison.Ordinal).ShouldBeLessThan(runtime.IndexOf(versionProbe, StringComparison.Ordinal));
        Read("docs/docker-stack.md").ShouldContain("SHA-256 `" + Sha256 + "`");
        Read("docs/testing-and-build.md").ShouldContain("SHA-256 `" + Sha256 + "`");

        foreach (var path in new[] { "docs/docker-stack.md", "docs/bootstrap.md", "docs/testing-and-build.md", "docs/agent-kinds.md", "docs/ai-agent-tui-configuration.md", "tests/fixtures/card0490-linux/README.md" })
        {
            var doc = Read(path);
            doc.ShouldContain("Grok " + Version, customMessage: path);
            doc.ShouldNotContain("Grok 1.0.40", customMessage: path + " must not advertise the previous image pin");
        }

        Read("docs/agent-kinds.md").ShouldContain("120x30 Grok Build " + Version);
        Read("tests/fixtures/card0490-linux/card0490-live.example.json").ShouldContain("\"grokVersion\": \"" + Version + "\"");
        // The CARD-0490 harness is the verify-phone-home-grok command since unit 36 (2026-11-22 plan).
        var phoneHome = Read("scripts/lib/Antiphon.Nightly/PhoneHomeGrokVerify.cs");
        phoneHome.ShouldContain("public const string GrokVersion = \"" + Version + "\";");
        phoneHome.ShouldContain("new Regex(@\"1\\.0\\.41\"");
        phoneHome.ShouldNotContain("1.0.40");

        var probe = Read("docker/session-runner-grok/verify-codex-image.sh");
        probe.ShouldContain("GROK_VERSION=" + Version + "\n");
        var row = GrokRow(probe);
        row.ShouldContain("need_uid 1654");
        row.ShouldContain("env HOME=$PROBE_HOME GROK_HOME=$PROBE_HOME/grok /usr/local/bin/grok --version");
        row.ShouldContain("[ $code -eq 0 ] || result fail");
        row.ShouldContain("[ ! -s \"$PROBE_HOME/grok-version.err\" ] || result fail");
        // The image qualification is the verify-card0660-codex-image command since unit 48 (2026-11-22 plan): it grades the row,
        // probed as uid 1654 with no extra argument (run in process against CodexImageWorld).
        Antiphon.Nightly.CodexImageQualification.Rows("runtime").ShouldContain("grok-version");
        var qualification = new CodexImageWorld();
        qualification.Run("runtime").Lines[0].ShouldContain(" grok-version=ok ");
        var grok = qualification.ProbeCall("grok-version");
        grok[Array.IndexOf(grok, "--user") + 1].ShouldBe("1654:1654");
        grok[^2..].ShouldBe(["/c660/verify-codex-image.sh", "grok-version"]);
    }

    [Test]
    [Arguments("grok 1.0.41 (4220f3b224a6)", 0, "ok")]
    [Arguments("grok 1.0.41 (4220f3b224a6) [stable]", 0, "ok")]
    [Arguments("grok 1.0.41 (abcdef123456)", 0, "ok")]
    [Arguments("grok 1.0.41 (abcdef123456) [stable]", 0, "ok")]
    [Arguments("grok 1.0.40 (abcdef123456) [stable]", 0, "fail")]
    [Arguments("grok 1.0.410 (abcdef123456) [stable]", 0, "fail")]
    [Arguments("grok 1.0.42 (abcdef123456) [stable]", 0, "fail")]
    [Arguments("grok 1.0.41-beta (abcdef123456)", 0, "fail")]
    [Arguments("grok 1x0x41 (abcdef123456)", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef123456) [alpha]", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef123456) [stable]", 1, "fail")]
    [Arguments("", 0, "fail")]
    [Arguments("grok 1.0.41", 0, "fail")]
    [Arguments("grok 1.0.41 ()", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef1234) [stable]", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef12345)", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef1234567)", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef12345g)", 0, "fail")]
    [Arguments("grok 1.0.41 (ABCDEF123456)", 0, "fail")]
    [Arguments("grok 1.0.41 abcdef123456", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef123456) extra", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef123456) [stable] extra", 0, "fail")]
    [Arguments("extra grok 1.0.41 (abcdef123456)", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef123456) ", 0, "fail")]
    [Arguments("grok 1.0.41 (abcdef123456)\nextra", 0, "fail")]
    // The only child is a Linux shell (wsl.exe on Windows) reading the script from stdin; it writes only its mktemp folder.
    [ParallelLimiter<RepositoryReaderSpawnLimit>]
    public void Image_version_row_accepts_only_the_successful_qualified_version(string versionOutput, int exitCode, string outcome)
    {
        // Every candidate shares one shell: the first case to get here runs all of them, the rest read their own
        // verdict. Starting wsl.exe took 1-3 s a case, so 25 shells cost about 34 s on Windows.
        VersionRowVerdicts.Value[(versionOutput, exitCode)].ShouldContain("C660_ROW grok-version " + outcome + " ");
    }

    private static readonly Lazy<IReadOnlyDictionary<(string Output, int Exit), string>> VersionRowVerdicts = new(RunVersionRows);

    // Execute the committed row with only the CLI and uid substituted. No image, provider, auth or network: env is
    // a shell stub returning the candidate version and exit code. Each candidate runs in its own subshell, so the
    // row's exit ends only that candidate, and its output sits between its own begin and end markers.
    private static IReadOnlyDictionary<(string Output, int Exit), string> RunVersionRows()
    {
        var cases = typeof(GrokRunnerImageContractTests)
            .GetMethod(nameof(Image_version_row_accepts_only_the_successful_qualified_version))!
            .GetCustomAttributes<ArgumentsAttribute>()
            .Select(arguments => ((string)arguments.Values[0]!, (int)arguments.Values[1]!))
            .ToArray();
        var row = GrokRow(Read("docker/session-runner-grok/verify-codex-image.sh"));
        var script = new StringBuilder("GROK_VERSION=" + Version + "\n" + """
            env() { printf '%s\n' "$candidate"; return "$candidate_exit"; }
            need_uid() { [ "$1" = 1654 ] || exit 2; }
            result() { printf 'C660_ROW grok-version %s %s\n' "$1" "$2"; [ "$1" = ok ] && exit 0; exit 1; }
            """ + "\n");
        for (var i = 0; i < cases.Length; i++)
        {
            script.Append("printf 'C986_CASE_BEGIN %d\\n' " + i + "\n(\n");
            script.Append("candidate='" + cases[i].Item1.Replace("'", "'\\''") + "'\n");
            script.Append("candidate_exit=" + cases[i].Item2 + "\n");
            script.Append("""
                PROBE_HOME=$(mktemp -d /tmp/c986-version-XXXXXX) || exit 2
                printf 'owned root=%s\n' "$PROBE_HOME"
                trap 'rm -f "$PROBE_HOME/grok-version.err"; rmdir "$PROBE_HOME/grok" "$PROBE_HOME"' EXIT
                """ + "\n");
            script.Append(row);
            script.Append(")\nprintf 'C986_CASE_END %d exit=%d\\n' " + i + " $?\n");
        }

        var output = LinuxShell(script.ToString()).Replace("\r\n", "\n");
        var verdicts = new Dictionary<(string Output, int Exit), string>();
        for (var i = 0; i < cases.Length; i++)
        {
            var verdict = Regex.Match(output, $@"(?ms)^C986_CASE_BEGIN {i}\n.*?^C986_CASE_END {i} exit=\d+$");
            verdict.Success.ShouldBeTrue($"version candidate {i} reached its end marker:\n{output}");
            verdicts.Add(cases[i], verdict.Value);
        }

        return verdicts;
    }

    private static string GrokRow(string probe)
    {
        var row = Regex.Match(probe, @"(?ms)^  grok-version\)\n(?<body>.*?)^    ;;$");
        row.Success.ShouldBeTrue("the image verifier exposes a grok-version row");
        return row.Groups["body"].Value;
    }

    private static string Read(string path) => DockerStackDocuments.Read(path).Replace("\r\n", "\n");
}
