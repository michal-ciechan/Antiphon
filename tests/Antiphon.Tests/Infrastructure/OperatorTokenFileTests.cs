using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;
using Microsoft.Extensions.Configuration;

namespace Antiphon.Tests.Infrastructure;

/// <summary>CARD-0653: the force-release credential is a random, owner-only file compared in constant time.</summary>
[Category("Unit")]
public class OperatorTokenFileTests
{
    [Test]
    public async Task First_use_creates_one_owner_only_random_token_and_later_reads_return_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "antiphon-operator-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(root, "nested", "operator-token");
        try
        {
            var first = OperatorTokenFile.ReadOrCreate(path);
            first.Length.ShouldBe(64);
            first.ShouldMatch("^[0-9a-f]{64}$");
            (OperatorTokenFile.ReadOrCreate(path) == first).ShouldBeTrue("later readers must recover the existing credential");
            (File.ReadAllText(path) == first).ShouldBeTrue("the initially provisioned credential must be persisted");

            var other = OperatorTokenFile.ReadOrCreate(Path.Combine(root, "other-token"));
            (other != first).ShouldBeTrue("independent files must get distinct credentials");

            if (OperatingSystem.IsWindows())
                AssertOwnerOnly(path);
            else
                File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        await Task.CompletedTask;
    }

    [Test]
    public async Task Concurrent_first_use_readers_all_get_the_one_token_and_none_throw()
    {
        // CARD-0676: runs on every platform. Off Windows .NET's File.Move(overwrite: false) is a
        // check-then-rename, so several first-use callers' moves all succeeded (8 tokens from 16).
        const int Readers = 16;
        var root = Path.Combine(Path.GetTempPath(), "antiphon-operator-" + Guid.NewGuid().ToString("N"));
        try
        {
            for (var round = 0; round < 25; round++)
            {
                var path = Path.Combine(root, "round-" + round, "operator-token");
                using var start = new Barrier(Readers);
                var results = new string?[Readers];
                var errors = new Exception?[Readers];
                var threads = Enumerable.Range(0, Readers).Select(index => new Thread(() =>
                {
                    start.SignalAndWait();
                    try
                    {
                        results[index] = OperatorTokenFile.ReadOrCreate(path);
                    }
                    catch (Exception ex)
                    {
                        errors[index] = ex;
                    }
                })).ToArray();
                foreach (var thread in threads)
                    thread.Start();
                foreach (var thread in threads)
                    thread.Join();

                errors.ShouldAllBe(error => error == null, "concurrent provisioning round " + round);
                results.Distinct().Count().ShouldBe(1);
                results[0].ShouldNotBeNull().ShouldMatch("^[0-9a-f]{64}$");
                (File.ReadAllText(path) == results[0]).ShouldBeTrue("the published credential must match the observed winner");
                Directory.GetFiles(Path.GetDirectoryName(path)!).ShouldBe([path]);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        await Task.CompletedTask;
    }

    [Test]
    public void Existing_operator_file_has_a_byte_bound_and_requires_private_permissions()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-operator-");
        var path = Path.Combine(directory.FullName, "operator-token");
        try
        {
            var token = OperatorTokenFile.ReadOrCreate(path);
            File.WriteAllText(path, token.PadRight(4096), Encoding.ASCII);
            RunnerHttpCredentials.Matches(token, RunnerHttpCredentials.Read(path)).ShouldBeTrue("exactly 4096 bytes may be trimmed");
            File.AppendAllText(path, " ", Encoding.ASCII);
            (OperatorTokenFile.ReadExisting(path) == null).ShouldBeTrue("4097 bytes are refused before trimming");
            File.WriteAllText(path, token, Encoding.ASCII);

            if (OperatingSystem.IsWindows())
            {
                var file = new FileInfo(path);
                AssertOwnerOnly(path);
                var acl = file.GetAccessControl();
                var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
                acl.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.ReadData, AccessControlType.Allow));
                file.SetAccessControl(acl);
                file.GetAccessControl().GetAccessRules(true, false, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
                    .Any(rule => rule.IdentityReference == everyone && rule.AccessControlType == AccessControlType.Allow).ShouldBeTrue();
            }
            else
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
                File.GetUnixFileMode(path).HasFlag(UnixFileMode.GroupRead).ShouldBeTrue();
            }
            (RunnerHttpCredentials.Read(path) == null).ShouldBeTrue("the reader must refuse broader access on the opened file");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public void Operator_paths_must_be_local_and_fully_qualified()
    {
        RunnerHttpCredentials.IsLocalAbsolutePath("operator-token").ShouldBeFalse();
        RunnerHttpCredentials.IsLocalAbsolutePath(@"\\localhost\antiphon-fixture\operator-token").ShouldBeFalse();
        RunnerHttpCredentials.IsLocalAbsolutePath("//localhost/antiphon-fixture/operator-token").ShouldBeFalse();
        RunnerHttpCredentials.IsLocalAbsolutePath(Path.Combine(Path.GetTempPath(), "operator-token")).ShouldBeTrue();
        (OperatorTokenFile.ReadExisting("operator-token") == null).ShouldBeTrue();
    }

    [Test]
    public void Startup_reuses_a_preexisting_owner_private_credential()
    {
        var directory = Directory.CreateTempSubdirectory("antiphon-operator-");
        var path = Path.Combine(directory.FullName, "operator-token");
        const string fake = "startup-fixture-credential";
        try
        {
            using (var stream = OwnerPrivateCredentialFile.Create(path))
                stream.Write(Encoding.ASCII.GetBytes(fake));
            if (OperatingSystem.IsWindows())
                AssertOwnerOnly(path);
            else
                File.GetUnixFileMode(path).ShouldBe(UnixFileMode.UserRead | UnixFileMode.UserWrite);

            RunnerHttpCredentials.Matches(fake, RunnerHttpCredentials.Read(path)).ShouldBeTrue("read the existing owner-private credential");
            RunnerHttpCredentials.Matches(fake, OperatorTokenFile.ReadOrCreate(path)).ShouldBeTrue("startup must reuse the existing credential");
            directory.GetFiles().Length.ShouldBe(1);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public void Windows_credential_reader_requires_a_fixed_local_volume()
    {
        if (!OperatingSystem.IsWindows())
            throw new SkipTestException("Requires Windows drive and file handles.");

        var directory = Directory.CreateTempSubdirectory("antiphon-operator-");
        try
        {
            var path = Path.Combine(directory.FullName, "operator-token");
            new DriveInfo(Path.GetPathRoot(path)!).DriveType.ShouldBe(DriveType.Fixed);
            const string fake = "windows-fixture-credential";
            using (var stream = OwnerPrivateCredentialFile.Create(path))
                stream.Write(Encoding.ASCII.GetBytes(fake));
            RunnerHttpCredentials.Matches(fake, RunnerHttpCredentials.Read(path)).ShouldBeTrue("the private file on a fixed volume must be readable");

            var present = DriveInfo.GetDrives().Select(drive => drive.Name[0]).ToHashSet();
            var unused = Enumerable.Range('A', 26).Select(letter => (char)letter).First(letter => !present.Contains(letter));
            var nonFixedRoot = unused + ":\\";
            new DriveInfo(nonFixedRoot).DriveType.ShouldNotBe(DriveType.Fixed);
            RunnerHttpCredentials.IsLocalAbsolutePath(Path.Combine(nonFixedRoot, "operator-token")).ShouldBeFalse("a drive letter alone does not prove fixed local storage");
            (RunnerHttpCredentials.Read(@"\\localhost\fixture\operator-token") == null).ShouldBeTrue("UNC input is refused before opening");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Test]
    public void Windows_resolved_handle_path_requires_a_fixed_volume_guid()
    {
        const string volume = @"\\?\Volume{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}\";
        const string finalPath = volume + @"antiphon\operator-token";
        OwnerPrivateCredentialFile.IsFixedWindowsHandlePath(finalPath, root =>
        {
            root.ShouldBe(volume, "check the volume that owns the resolved handle");
            return 3; // DRIVE_FIXED
        }).ShouldBeTrue();
        OwnerPrivateCredentialFile.IsFixedWindowsHandlePath(finalPath, _ => 4).ShouldBeFalse("a remote volume is refused");
        OwnerPrivateCredentialFile.IsFixedWindowsHandlePath(@"\\?\UNC\host\share\operator-token", _ => 3).ShouldBeFalse();
        OwnerPrivateCredentialFile.IsFixedWindowsHandlePath(@"\\?\Z:\operator-token", _ => 3).ShouldBeFalse();
    }

    [Test]
    public async Task Operator_TokenPath_is_the_setting_and_the_PhoneHomeRunner_key_is_its_alias()
    {
        // CARD-0676 F-1: the token guards every operator surface, so its key left PhoneHomeRunner.
        var current = Path.Combine(Path.GetTempPath(), "operator-current");
        var legacy = Path.Combine(Path.GetTempPath(), "operator-legacy");

        OperatorTokenFile.ConfiguredPath(Config(("Operator:TokenPath", current))).ShouldBe(current);
        OperatorTokenFile.ConfiguredPath(Config(("PhoneHomeRunner:OperatorTokenPath", legacy))).ShouldBe(legacy);
        OperatorTokenFile.ConfiguredPath(Config(
            ("Operator:TokenPath", current), ("PhoneHomeRunner:OperatorTokenPath", legacy))).ShouldBe(current);
        OperatorTokenFile.ConfiguredPath(Config(
            ("Operator:TokenPath", " "), ("PhoneHomeRunner:OperatorTokenPath", legacy))).ShouldBe(legacy);
        OperatorTokenFile.ConfiguredPath(Config()).ShouldBe("");
        await Task.CompletedTask;

        static IConfiguration Config(params (string Key, string Value)[] pairs) =>
            new ConfigurationBuilder()
                .AddInMemoryCollection(pairs.Select(p => new KeyValuePair<string, string?>(p.Key, p.Value)))
                .Build();
    }

    [Test]
    public async Task Only_the_exact_token_matches()
    {
        OperatorTokenFile.Matches("abc123", "abc123").ShouldBeTrue();
        OperatorTokenFile.Matches("abc123", "abc124").ShouldBeFalse();
        OperatorTokenFile.Matches("abc123", "abc1234").ShouldBeFalse();
        OperatorTokenFile.Matches("abc123", "").ShouldBeFalse();
        OperatorTokenFile.Matches("abc123", null).ShouldBeFalse();
        OperatorTokenFile.Matches("", "").ShouldBeFalse();
        await Task.CompletedTask;
    }

    [SupportedOSPlatform("windows")]
    private static void AssertOwnerOnly(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User.ShouldNotBeNull();
        var security = new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        security.AreAccessRulesProtected.ShouldBeTrue();
        security.GetOwner(typeof(SecurityIdentifier)).ShouldBe(user);
        var rules = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        rules.ShouldNotBeEmpty();
        rules.ShouldAllBe(rule => rule.AccessControlType == AccessControlType.Allow && rule.IdentityReference == user);
    }
}
