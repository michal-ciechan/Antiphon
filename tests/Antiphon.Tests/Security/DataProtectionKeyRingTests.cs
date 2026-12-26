using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Infrastructure.Security;

namespace Antiphon.Tests.Security;

/// <summary>
/// The app-wide data protection key ring's own rules, without either secret store on top: where the ring may
/// live (outside the content root, no link or alias escapes), owner-only custody of the folder, the key files and
/// the certificate's private key, key protection selection and the default folder per platform. Moved out of
/// AgentTuiSecretProtectorTests on 2026-12-01 with the generic rename; the tests that go through the TUI secret
/// protector stay there.
/// </summary>
[Category("Unit")]
public class DataProtectionKeyRingTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void X509_private_key_must_be_outside_content_root_and_key_ring(bool insideKeyRing)
    {
        var root = NewTempPath();
        var keyRingPath = Path.Combine(root, "keys");
        var contentRootPath = Path.Combine(root, "repository");
        var certificatePath = Path.Combine(
            insideKeyRing ? keyRingPath : contentRootPath,
            "key-protection.pfx");
        try
        {
            Directory.CreateDirectory(keyRingPath);
            Directory.CreateDirectory(contentRootPath);
            WriteTestCertificate(certificatePath);
            var settings = CertificateSettings(certificatePath);
            var services = new ServiceCollection();

            DataProtectionKeyRingSetup.Configure(
                services,
                settings,
                CurrentPlatform(),
                keyRingPath,
                contentRootPath).ShouldBeFalse();
        }
        finally
        {
            DeleteTempPath(root);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void Linked_directory_resolving_inside_protected_directory_is_not_outside(
        bool useNotYetCreatedLeaf)
    {
        var root = NewTempPath();
        var protectedDirectory = Path.Combine(root, "repository");
        var actualDirectory = Path.Combine(protectedDirectory, "actual-keys");
        var externalLink = Path.Combine(root, "external-keys-link");
        try
        {
            Directory.CreateDirectory(actualDirectory);
            CreateDirectoryLink(externalLink, actualDirectory);
            var candidatePath = useNotYetCreatedLeaf
                ? Path.Combine(externalLink, "new-key-ring")
                : externalLink;

            DataProtectionKeyRingSetup.IsOutsideDirectory(candidatePath, protectedDirectory)
                .ShouldBeFalse();
        }
        finally
        {
            DeleteDirectoryLink(externalLink);
            DeleteTempPath(root);
        }
    }

    [Test]
    public void File_beneath_linked_directory_resolving_inside_protected_directory_is_not_outside()
    {
        var root = NewTempPath();
        var protectedDirectory = Path.Combine(root, "repository");
        var actualDirectory = Path.Combine(protectedDirectory, "actual-key-location");
        var actualFile = Path.Combine(actualDirectory, "key-protection.pfx");
        var externalLink = Path.Combine(root, "external-key-location");
        try
        {
            Directory.CreateDirectory(actualDirectory);
            WriteTestCertificate(actualFile);
            CreateDirectoryLink(externalLink, actualDirectory);
            var linkedFile = Path.Combine(externalLink, "key-protection.pfx");

            DataProtectionKeyRingSetup.IsOutsideDirectory(linkedFile, protectedDirectory)
                .ShouldBeFalse();
        }
        finally
        {
            DeleteDirectoryLink(externalLink);
            DeleteTempPath(root);
        }
    }

    [Test]
    public void Windows_extended_path_alias_inside_protected_directory_is_not_outside()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = NewTempPath();
        var protectedDirectory = Path.Combine(root, "repository");
        var candidatePath = Path.Combine(protectedDirectory, "keys");
        try
        {
            Directory.CreateDirectory(candidatePath);
            var extendedCandidatePath = $@"\\?\{candidatePath}";

            DataProtectionKeyRingSetup.IsOutsideDirectory(
                    extendedCandidatePath,
                    protectedDirectory)
                .ShouldBeFalse();
        }
        finally
        {
            DeleteTempPath(root);
        }
    }

    [Test]
    public void Windows_extended_path_alias_uses_nearest_existing_parent_for_absent_leaf()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = NewTempPath();
        var protectedDirectory = Path.Combine(root, "repository");
        var absentCandidatePath = Path.Combine(protectedDirectory, "new", "keys");
        try
        {
            Directory.CreateDirectory(protectedDirectory);
            var extendedCandidatePath = $@"\\?\{absentCandidatePath}";

            DataProtectionKeyRingSetup.IsOutsideDirectory(
                    extendedCandidatePath,
                    protectedDirectory)
                .ShouldBeFalse();
        }
        finally
        {
            DeleteTempPath(root);
        }
    }

    [Test]
    public void Windows_volume_guid_alias_inside_protected_directory_is_not_outside()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var root = NewTempPath();
        var protectedDirectory = Path.Combine(root, "repository");
        var candidatePath = Path.Combine(protectedDirectory, "keys");
        try
        {
            Directory.CreateDirectory(candidatePath);
            var volumeRoot = Path.GetPathRoot(candidatePath);
            volumeRoot.ShouldNotBeNullOrWhiteSpace();
            var volumeName = new StringBuilder(1024);
            GetVolumeNameForVolumeMountPointW(
                    volumeRoot,
                    volumeName,
                    checked((uint)volumeName.Capacity))
                .ShouldBeTrue($"Win32 error {Marshal.GetLastWin32Error()}");
            var volumeAlias = Path.Combine(
                volumeName.ToString(),
                candidatePath[volumeRoot.Length..]);

            DataProtectionKeyRingSetup.IsOutsideDirectory(volumeAlias, protectedDirectory)
                .ShouldBeFalse();
        }
        finally
        {
            DeleteTempPath(root);
        }
    }

    [Test]
    public void MacOS_canonical_path_containment_is_case_insensitive()
    {
        DataProtectionKeyRingSetup.IsCanonicalPathOutsideDirectory(
                "/Users/build/Repository/keys",
                "/users/build/repository",
                AgentTuiPlatform.MacOS)
            .ShouldBeFalse();
    }

    [Test]
    public void MacOS_canonical_path_containment_normalizes_equivalent_unicode()
    {
        DataProtectionKeyRingSetup.IsCanonicalPathOutsideDirectory(
                "/Users/build/Re\u0301pository/keys",
                "/Users/build/R\u00E9pository",
                AgentTuiPlatform.MacOS)
            .ShouldBeFalse();
    }

    [Test]
    public void Unknown_key_protection_mode_is_not_ready()
    {
        var root = NewTempPath();
        var keyRingPath = Path.Combine(root, "keys");
        var contentRootPath = Path.Combine(root, "repository");
        try
        {
            Directory.CreateDirectory(contentRootPath);
            var settings = new DataProtectionSettings
            {
                KeyProtection = new DataProtectionKeyProtectionSettings
                {
                    Mode = (DataProtectionKeyProtectionMode)999
                }
            };
            var services = new ServiceCollection();

            DataProtectionKeyRingSetup.Configure(
                services,
                settings,
                CurrentPlatform(),
                keyRingPath,
                contentRootPath).ShouldBeFalse();
        }
        finally
        {
            DeleteTempPath(root);
        }
    }

    [Test]
    public void X509_store_selection_disposes_unselected_candidates()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Antiphon Key Ring Candidate Test",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var source = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddMinutes(10));
        var publicCandidate = X509CertificateLoader.LoadCertificate(
            source.Export(X509ContentType.Cert));
        var privateCandidate = X509CertificateLoader.LoadPkcs12(
            source.Export(X509ContentType.Pfx),
            password: null,
            DataProtectionKeyRingSetup.Pkcs12KeyStorageFlags);
        var candidates = new X509Certificate2Collection
        {
            publicCandidate,
            privateCandidate
        };
        try
        {
            var selected = DataProtectionKeyRingSetup
                .SelectPrivateKeyCertificateAndDisposeOthers(candidates);

            selected.ShouldBeSameAs(privateCandidate);
            publicCandidate.Handle.ShouldBe(IntPtr.Zero);
            privateCandidate.Handle.ShouldNotBe(IntPtr.Zero);
        }
        finally
        {
            publicCandidate.Dispose();
            privateCandidate.Dispose();
        }
    }

    [Test]
    public void Unix_persisted_key_mode_rejects_group_or_other_permissions()
    {
        var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        DataProtectionKeyRingSetup.IsUnixPersistedKeyModeOwnerOnly(ownerOnly)
            .ShouldBeTrue();
        DataProtectionKeyRingSetup.IsUnixPersistedKeyModeOwnerOnly(
                ownerOnly | UnixFileMode.GroupRead)
            .ShouldBeFalse();
        DataProtectionKeyRingSetup.IsUnixPersistedKeyModeOwnerOnly(
                ownerOnly | UnixFileMode.OtherWrite)
            .ShouldBeFalse();
    }

    [Test]
    public void Persisted_key_file_reparse_points_are_rejected()
    {
        DataProtectionKeyRingSetup.IsPersistedXmlFileAttributeSetSafe(FileAttributes.Normal)
            .ShouldBeTrue();
        DataProtectionKeyRingSetup.IsPersistedXmlFileAttributeSetSafe(
                FileAttributes.Normal | FileAttributes.ReparsePoint)
            .ShouldBeFalse();
    }

    [Test]
    [Arguments(
        AgentTuiPlatform.Windows,
        @"C:\Users\operator\AppData\Local",
        null,
        @"C:\Users\operator",
        @"C:\Users\operator\AppData\Local\Antiphon\DataProtection-Keys")]
    [Arguments(
        AgentTuiPlatform.Linux,
        null,
        "/srv/operator-data",
        "/home/operator",
        "/srv/operator-data/antiphon/data-protection-keys")]
    [Arguments(
        AgentTuiPlatform.MacOS,
        null,
        "/Users/operator/xdg",
        "/Users/operator",
        "/Users/operator/xdg/antiphon/data-protection-keys")]
    [Arguments(
        AgentTuiPlatform.Linux,
        null,
        null,
        "/home/operator",
        "/home/operator/.local/share/antiphon/data-protection-keys")]
    [Arguments(
        AgentTuiPlatform.MacOS,
        null,
        "",
        "/Users/operator",
        "/Users/operator/.local/share/antiphon/data-protection-keys")]
    public void Default_key_ring_path_is_resolved_from_supplied_platform_environment(
        AgentTuiPlatform platform,
        string? localApplicationData,
        string? xdgDataHome,
        string homeDirectory,
        string expected)
    {
        var settings = new DataProtectionSettings();
        var environment = new AgentTuiPathEnvironment(
            platform,
            localApplicationData,
            xdgDataHome,
            homeDirectory);

        settings.ResolveKeyRingPath(environment).ShouldBe(expected);
    }

    [Test]
    [Arguments("relative/xdg")]
    [Arguments(" ")]
    public void Non_empty_relative_xdg_data_home_is_rejected(string xdgDataHome)
    {
        var settings = new DataProtectionSettings();
        var environment = new AgentTuiPathEnvironment(
            AgentTuiPlatform.Linux,
            null,
            xdgDataHome,
            "/home/operator");

        var exception = Should.Throw<InvalidOperationException>(() =>
            settings.ResolveKeyRingPath(environment));
        exception.Message.ShouldContain("XDG_DATA_HOME");
    }

    [Test]
    public void Relative_explicit_key_ring_path_is_rejected()
    {
        var settings = new DataProtectionSettings { KeyRingPath = "relative/keys" };
        var environment = new AgentTuiPathEnvironment(
            AgentTuiPlatform.Linux,
            null,
            "/var/lib/operator",
            "/home/operator");

        Should.Throw<InvalidOperationException>(() => settings.ResolveKeyRingPath(environment));
    }

    [Test]
    public void Key_ring_directory_applies_owner_only_permissions_on_the_current_platform()
    {
        var path = NewTempPath();
        var platform = CurrentPlatform();
        try
        {
            DataProtectionKeyRingSetup.EnsureKeyRingDirectory(path, platform).ShouldBeTrue();

            if (OperatingSystem.IsWindows())
            {
                AssertWindowsOwnerOnly(path);
            }
            else
            {
                AssertUnixOwnerOnly(path);
            }
        }
        finally
        {
            DeleteTempPath(path);
        }
    }

    [Test]
    [Arguments(UnixFileMode.UserRead, true)]
    [Arguments(UnixFileMode.UserRead | UnixFileMode.UserWrite, true)]
    [Arguments(UnixFileMode.UserRead | UnixFileMode.GroupRead, false)]
    [Arguments(UnixFileMode.UserWrite, false)]
    public void Unix_private_key_mode_requires_owner_read_and_no_non_owner_permissions(
        UnixFileMode mode,
        bool expected)
    {
        DataProtectionKeyRingSetup.IsUnixPrivateKeyModeOwnerOnly(mode).ShouldBe(expected);
    }

    private static string NewTempPath() =>
        Path.Combine(Path.GetTempPath(), $"antiphon-key-ring-{Guid.NewGuid():N}");

    private static void DeleteTempPath(string path)
    {
        if (Directory.Exists(path))
            Directory.Delete(path, recursive: true);
    }

    private static void WriteTestCertificate(
        string path,
        DateTimeOffset? notBefore = null,
        DateTimeOffset? notAfter = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Antiphon Key Ring Test",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            notBefore ?? DateTimeOffset.UtcNow.AddMinutes(-1),
            notAfter ?? DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx));
    }

    private static DataProtectionSettings CertificateSettings(string certificatePath) => new()
    {
        KeyProtection = new DataProtectionKeyProtectionSettings
        {
            Mode = DataProtectionKeyProtectionMode.X509Certificate,
            CertificatePath = certificatePath
        }
    };

    private static AgentTuiPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
            return AgentTuiPlatform.Windows;
        if (OperatingSystem.IsLinux())
            return AgentTuiPlatform.Linux;
        if (OperatingSystem.IsMacOS())
            return AgentTuiPlatform.MacOS;
        return AgentTuiPlatform.Other;
    }

    private static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }
        catch (IOException) when (OperatingSystem.IsWindows())
        {
            // Windows symbolic links require a privilege that standard CI/service accounts may not
            // have. A junction is also a reparse point and exercises the same canonicalization path.
        }

        var commandInterpreter = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = commandInterpreter,
            Arguments = $"/d /c mklink /J \"{Path.GetFullPath(linkPath)}\" \"{Path.GetFullPath(targetPath)}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Could not start mklink for the junction test.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new IOException(
                $"Could not create the test junction (exit code {process.ExitCode}).");
        }
    }

    private static void DeleteDirectoryLink(string linkPath)
    {
        if (Directory.Exists(linkPath))
            Directory.Delete(linkPath);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string volumeMountPoint,
        StringBuilder volumeName,
        uint bufferLength);

    [SupportedOSPlatform("windows")]
    private static void AssertWindowsOwnerOnly(string path)
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        var user = identity.User;
        user.ShouldNotBeNull();

        var security = new DirectoryInfo(path).GetAccessControl(
            AccessControlSections.Access | AccessControlSections.Owner);
        security.AreAccessRulesProtected.ShouldBeTrue();
        security.GetOwner(typeof(SecurityIdentifier)).ShouldBe(user);
        var rules = security.GetAccessRules(
                includeExplicit: true,
                includeInherited: true,
                targetType: typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();
        rules.ShouldNotBeEmpty();
        rules.ShouldAllBe(rule =>
            rule.AccessControlType == AccessControlType.Allow
            && rule.IdentityReference.Equals(user));
    }

    [UnsupportedOSPlatform("windows")]
    private static void AssertUnixOwnerOnly(string path)
    {
        File.GetUnixFileMode(path).ShouldBe(
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }
}
