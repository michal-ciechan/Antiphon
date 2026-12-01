using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-0383: a Grok <c>--resume &lt;uuid&gt;</c> with no native directory is refused; title
/// resumes, <c>--session-id</c>, and non-Grok kinds pass through.
/// </summary>
public class HerdrGrokResumeGuardTests
{
    [Test]
    public void Unavailable_store_is_an_IO_failure_and_does_not_claim_missing_history()
    {
        var home = EmptyHome();
        try
        {
            File.WriteAllText(Path.Combine(home, "sessions"), "synthetic non-directory storage failure");
            var id = Guid.NewGuid();
            var request = GrokRequest(id, home, ["--resume", id.ToString("D")]);
            var error = Should.Throw<IOException>(() => HerdrGrokResumeGuard.Require(id, request, HerdrAgentKinds.Grok, NullLogger.Instance));
            error.Message.ShouldContain("unavailable");
            error.Message.ShouldNotContain("missing");
        }
        finally { BestEffortDelete(home); }
    }

    [Test]
    [Arguments("home")]
    [Arguments("parent")]
    public void A_file_at_or_above_grok_home_is_an_IO_failure_and_does_not_claim_missing_history(string level)
    {
        // CARD-1675: a file at GROK_HOME or its parent is unreadable storage; Missing would offer a
        // fresh start in place of the resume target.
        var root = EmptyHome();
        try
        {
            var home = level == "home" ? Path.Combine(root, "home") : Path.Combine(root, "parent", "home");
            File.WriteAllText(level == "home" ? home : Path.Combine(root, "parent"), "synthetic non-directory storage failure");
            var id = Guid.NewGuid();
            var request = GrokRequest(id, home, ["--resume", id.ToString("D")]);
            var error = Should.Throw<IOException>(() => HerdrGrokResumeGuard.Require(id, request, HerdrAgentKinds.Grok, NullLogger.Instance));
            error.Message.ShouldContain("unavailable");
            error.Message.ShouldNotContain("missing");
        }
        finally { BestEffortDelete(root); }
    }

    [Test]
    public void Guid_resume_with_no_directory_throws_the_named_code()
    {
        var sessionId = Guid.NewGuid();
        var resumeId = Guid.NewGuid();
        var home = EmptyHome();
        try
        {
            using var pin = new GrokHomePin(home);
            var request = GrokRequest(sessionId, home, ["--always-approve", "--resume", resumeId.ToString("D")]);
            var ex = Should.Throw<HerdrLaunchException>(() =>
                HerdrGrokResumeGuard.Require(sessionId, request, HerdrAgentKinds.Grok, NullLogger.Instance));
            ex.Code.ShouldBe(HerdrProblemTypes.GrokNativeSessionMissing);
            ex.Message.ShouldContain(resumeId.ToString("D"));
            ex.Message.ShouldContain(sessionId.ToString("D"));
            ex.Message.ShouldContain("explicit fresh start");
            ex.Message.ShouldNotContain("--session-id");
        }
        finally
        {
            BestEffortDelete(home);
        }
    }

    [Test]
    public void Guid_resume_with_a_directory_under_a_foreign_cwd_encoding_passes()
    {
        var sessionId = Guid.NewGuid();
        var resumeId = Guid.NewGuid();
        var home = EmptyHome();
        try
        {
            var encoded = Uri.EscapeDataString(@"D:\src\OTHER-machine\repo");
            Directory.CreateDirectory(Path.Combine(home, "sessions", encoded, resumeId.ToString("D")));
            using var pin = new GrokHomePin(home);
            var request = GrokRequest(sessionId, home, ["--resume", resumeId.ToString("D")]);
            Should.NotThrow(() =>
                HerdrGrokResumeGuard.Require(sessionId, request, HerdrAgentKinds.Grok, NullLogger.Instance));
        }
        finally
        {
            BestEffortDelete(home);
        }
    }

    [Test]
    public void Session_id_create_is_never_gated()
    {
        var sessionId = Guid.NewGuid();
        var home = EmptyHome();
        try
        {
            using var pin = new GrokHomePin(home);
            var request = GrokRequest(sessionId, home, ["--session-id", sessionId.ToString("D")]);
            Should.NotThrow(() =>
                HerdrGrokResumeGuard.Require(sessionId, request, HerdrAgentKinds.Grok, NullLogger.Instance));
        }
        finally
        {
            BestEffortDelete(home);
        }
    }

    [Test]
    public void Title_resume_passes()
    {
        var sessionId = Guid.NewGuid();
        var home = EmptyHome();
        try
        {
            using var pin = new GrokHomePin(home);
            var request = GrokRequest(sessionId, home, ["--resume", "yesterday's thread"]);
            Should.NotThrow(() =>
                HerdrGrokResumeGuard.Require(sessionId, request, HerdrAgentKinds.Grok, NullLogger.Instance));
        }
        finally
        {
            BestEffortDelete(home);
        }
    }

    [Test]
    public void Claude_resume_passes_with_its_native_history_and_is_refused_without_it()
    {
        // GitHub #74: Claude writes {CLAUDE_CONFIG_DIR}/projects/<cwd>/<id>.jsonl; with it gone, a resume dies at once.
        var sessionId = Guid.NewGuid();
        var resumeId = Guid.NewGuid();
        var home = EmptyHome();
        try
        {
            RunnerLaunchRequest Request(params string[] args) => new(
                sessionId, "claude.exe", args,
                new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = home },
                home, 120, 30, Backend: SessionBackends.Herdr,
                Herdr: new HerdrLaunchOptions("k", "l", home, "t", AgentKind: HerdrAgentKinds.Claude));

            var missing = Should.Throw<HerdrLaunchException>(() =>
                HerdrGrokResumeGuard.Require(sessionId, Request("--resume", resumeId.ToString("D")), HerdrAgentKinds.Claude, NullLogger.Instance));
            missing.Code.ShouldBe(HerdrProblemTypes.ClaudeNativeSessionMissing);
            missing.Message.ShouldContain("native history is missing");

            var project = Directory.CreateDirectory(Path.Combine(home, "projects", "C--src-app")).FullName;
            File.WriteAllText(Path.Combine(project, $"{resumeId:D}.jsonl"), "{}\n");
            Should.NotThrow(() =>
                HerdrGrokResumeGuard.Require(sessionId, Request("--resume", resumeId.ToString("D")), HerdrAgentKinds.Claude, NullLogger.Instance));

            Should.NotThrow(() => HerdrGrokResumeGuard.Require(sessionId, Request("--session-id", Guid.NewGuid().ToString("D")),
                HerdrAgentKinds.Claude, NullLogger.Instance), "a fresh start is never refused");
        }
        finally
        {
            BestEffortDelete(home);
        }
    }

    /// <summary>
    /// GitHub #74 (CARD-2198): Claude native storage the runner cannot list is an I/O failure that keeps the resume
    /// identity, never "native history is missing" (which would offer a fresh start in its place).
    /// </summary>
    [Test]
    public void Claude_unreadable_native_storage_is_an_IO_failure_and_does_not_claim_missing_history()
    {
        var home = EmptyHome();
        var locked = Directory.CreateDirectory(Path.Combine(home, "projects", "locked")).FullName;
        var restore = DenyListing(locked);
        try
        {
            Should.Throw<UnauthorizedAccessException>(() => Directory.EnumerateFiles(locked).Any(),
                "precondition: the runner cannot list the folder (a root runner ignores mode bits)");
            var sessionId = Guid.NewGuid();
            var resumeId = Guid.NewGuid();

            var error = Should.Throw<IOException>(() => HerdrGrokResumeGuard.Require(sessionId,
                ClaudeRequest(sessionId, new() { ["CLAUDE_CONFIG_DIR"] = home }, "--resume", resumeId.ToString("D")),
                HerdrAgentKinds.Claude, NullLogger.Instance));

            error.Message.ShouldContain("unavailable");
            error.Message.ShouldNotContain("missing");
        }
        finally
        {
            restore();
            BestEffortDelete(home);
        }
    }

    /// <summary>
    /// GitHub #74 (CARD-2198): the Claude history root is the launch environment's CLAUDE_CONFIG_DIR, then the
    /// runner process's, then ~/.claude when neither is set.
    /// </summary>
    [Test]
    [NotInParallel("ClaudeConfigDirEnv")]
    public void Claude_native_history_root_is_the_launch_env_then_the_process_env_then_the_user_profile()
    {
        var previous = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var launchHome = EmptyHome();
        var processHome = EmptyHome();
        try
        {
            var sessionId = Guid.NewGuid();
            var resumeId = Guid.NewGuid();
            var project = Directory.CreateDirectory(Path.Combine(processHome, "projects", "C--src-app")).FullName;
            File.WriteAllText(Path.Combine(project, $"{resumeId:D}.jsonl"), "{}\n");
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", processHome);

            Should.NotThrow(() => HerdrGrokResumeGuard.Require(sessionId,
                ClaudeRequest(sessionId, new(), "--resume", resumeId.ToString("D")), HerdrAgentKinds.Claude, NullLogger.Instance),
                "no launch value: the runner process's CLAUDE_CONFIG_DIR holds the history");
            Should.Throw<HerdrLaunchException>(() => HerdrGrokResumeGuard.Require(sessionId,
                    ClaudeRequest(sessionId, new() { ["CLAUDE_CONFIG_DIR"] = launchHome }, "--resume", resumeId.ToString("D")),
                    HerdrAgentKinds.Claude, NullLogger.Instance))
                .Code.ShouldBe(HerdrProblemTypes.ClaudeNativeSessionMissing, "the launch environment wins over the process");

            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "projects");
            TranscriptTailer.ResolveProjectsRoot(new Dictionary<string, string>()).ShouldBe(profile);
            TranscriptTailer.ResolveProjectsRoot(new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "  " }).ShouldBe(profile,
                "a blank launch value falls through like an unset one");
        }
        finally
        {
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previous);
            BestEffortDelete(launchHome);
            BestEffortDelete(processHome);
        }
    }

    private static RunnerLaunchRequest ClaudeRequest(Guid sessionId, Dictionary<string, string> env, params string[] args) => new(
        sessionId, "claude.exe", args, env, Path.GetTempPath(), 120, 30, Backend: SessionBackends.Herdr,
        Herdr: new HerdrLaunchOptions("k", "l", Path.GetTempPath(), "t", AgentKind: HerdrAgentKinds.Claude));

    /// <summary>Denies the current user listing <paramref name="directory"/>; the returned action restores it.</summary>
    private static Action DenyListing(string directory)
    {
        if (OperatingSystem.IsWindows())
            return DenyListingOnWindows(directory);
        File.SetUnixFileMode(directory, UnixFileMode.None);
        return () => File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [SupportedOSPlatform("windows")]
    private static Action DenyListingOnWindows(string directory)
    {
        var info = new DirectoryInfo(directory);
        using var identity = WindowsIdentity.GetCurrent();
        var rule = new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var acl = info.GetAccessControl(AccessControlSections.Access);
        acl.AddAccessRule(rule);
        info.SetAccessControl(acl);
        return () =>
        {
            var restored = info.GetAccessControl(AccessControlSections.Access);
            restored.RemoveAccessRule(rule);
            info.SetAccessControl(restored);
        };
    }

    [Test]
    public void Short_and_equals_forms_are_recognised()
    {
        var resumeId = Guid.NewGuid();
        HerdrGrokResumeGuard.TryReadResumeId(["-r", resumeId.ToString("D")], out var parsed).ShouldBeTrue();
        parsed.ShouldBe(resumeId);
        HerdrGrokResumeGuard.TryReadResumeId(["--resume=" + resumeId.ToString("D")], out parsed).ShouldBeTrue();
        parsed.ShouldBe(resumeId);
        HerdrGrokResumeGuard.TryReadResumeId(["--resume", resumeId.ToString("D")], out parsed).ShouldBeTrue();
        parsed.ShouldBe(resumeId);
        HerdrGrokResumeGuard.TryReadResumeId(["--session-id", resumeId.ToString("D")], out _).ShouldBeFalse();
        HerdrGrokResumeGuard.TryReadResumeId(["--resume", "not-a-guid"], out _).ShouldBeFalse();
        HerdrGrokResumeGuard.TryReadResumeId(null, out _).ShouldBeFalse();
    }

    private static RunnerLaunchRequest GrokRequest(Guid sessionId, string home, IReadOnlyList<string> args) =>
        new(
            sessionId, "grok.exe", args,
            new Dictionary<string, string> { ["GROK_HOME"] = home },
            home, 120, 30,
            Backend: SessionBackends.Herdr,
            TranscriptFormat: TranscriptFormats.Grok,
            Herdr: new HerdrLaunchOptions("k", "l", home, "t", AgentKind: HerdrAgentKinds.Grok));

    private static string EmptyHome()
    {
        var home = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);
        return home;
    }

    private static void BestEffortDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }

    private sealed class GrokHomePin : IDisposable
    {
        private readonly IDisposable _scope;
        public GrokHomePin(string home) => _scope = GrokTranscriptTailer.OverrideGrokHome(home);
        public void Dispose() => _scope.Dispose();
    }
}
