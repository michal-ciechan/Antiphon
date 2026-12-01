using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Security;

/// <summary>
/// The key ring settings moved from AgentTui:* to DataProtection:* on 2026-12-01 (operator steer). The old keys
/// merge into the new ones in one place, DataProtectionSettingsBinder: the new key wins, an old key alone is used
/// and reported, equal values are fine, different values are refused.
/// </summary>
[Category("Unit")]
public class DataProtectionSettingsBinderTests
{
    [Test]
    public void Only_new_keys_set_bind_every_setting_and_report_nothing()
    {
        var resolution = Resolve(new()
        {
            ["DataProtection:KeyRingPath"] = @"X:\AntiphonDataProtection\keys",
            ["DataProtection:KeyProtection:Mode"] = "X509Certificate",
            ["DataProtection:KeyProtection:CertificatePath"] = @"X:\mounted-secrets\protection.pem",
            ["DataProtection:KeyProtection:CertificatePrivateKeyPath"] = @"X:\mounted-secrets\protection-key.pem",
            ["DataProtection:KeyProtection:CertificateThumbprint"] = "0123456789ABCDEF",
            ["DataProtection:KeyProtection:CertificateStoreName"] = "Root",
            ["DataProtection:KeyProtection:CertificateStoreLocation"] = "LocalMachine",
        });

        var settings = resolution.Settings;
        settings.KeyRingPath.ShouldBe(@"X:\AntiphonDataProtection\keys");
        settings.KeyProtection.Mode.ShouldBe(DataProtectionKeyProtectionMode.X509Certificate);
        settings.KeyProtection.CertificatePath.ShouldBe(@"X:\mounted-secrets\protection.pem");
        settings.KeyProtection.CertificatePrivateKeyPath.ShouldBe(@"X:\mounted-secrets\protection-key.pem");
        settings.KeyProtection.CertificateThumbprint.ShouldBe("0123456789ABCDEF");
        settings.KeyProtection.CertificateStoreName.ShouldBe("Root");
        settings.KeyProtection.CertificateStoreLocation.ShouldBe("LocalMachine");
        resolution.DeprecatedKeysUsed.ShouldBeEmpty();
        resolution.Conflicts.ShouldBeEmpty();
        resolution.ConflictReason.ShouldBeNull();
    }

    [Test]
    public void Only_old_keys_set_are_used_and_each_one_is_reported_with_its_replacement()
    {
        var resolution = Resolve(new()
        {
            ["AgentTui:KeyRingPath"] = "/state/keyring",
            ["AgentTui:KeyProtection:Mode"] = "X509Certificate",
            ["AgentTui:KeyProtection:CertificatePath"] = "/state/keyring-cert/cert.pem",
            ["AgentTui:KeyProtection:CertificatePrivateKeyPath"] = "/state/keyring-cert/key.pem",
            // The other AgentTui settings are not key ring settings and are not touched.
            ["AgentTui:ProbeTimeoutSeconds"] = "10",
        });

        resolution.Settings.KeyRingPath.ShouldBe("/state/keyring");
        resolution.Settings.KeyProtection.Mode.ShouldBe(DataProtectionKeyProtectionMode.X509Certificate);
        resolution.Settings.KeyProtection.CertificatePath.ShouldBe("/state/keyring-cert/cert.pem");
        resolution.Settings.KeyProtection.CertificatePrivateKeyPath.ShouldBe("/state/keyring-cert/key.pem");
        resolution.DeprecatedKeysUsed.ShouldBe(
        [
            new DataProtectionKeyAlias("AgentTui:KeyRingPath", "DataProtection:KeyRingPath"),
            new DataProtectionKeyAlias("AgentTui:KeyProtection:Mode", "DataProtection:KeyProtection:Mode"),
            new DataProtectionKeyAlias("AgentTui:KeyProtection:CertificatePath", "DataProtection:KeyProtection:CertificatePath"),
            new DataProtectionKeyAlias(
                "AgentTui:KeyProtection:CertificatePrivateKeyPath", "DataProtection:KeyProtection:CertificatePrivateKeyPath"),
        ]);
        resolution.Conflicts.ShouldBeEmpty();
    }

    [Test]
    public void Both_keys_set_to_the_same_value_are_fine_and_not_reported()
    {
        var resolution = Resolve(new()
        {
            ["DataProtection:KeyRingPath"] = "/state/keyring",
            ["AgentTui:KeyRingPath"] = "/state/keyring",
            ["DataProtection:KeyProtection:Mode"] = "X509Certificate",
            ["AgentTui:KeyProtection:Mode"] = "x509certificate",
        });

        resolution.Settings.KeyRingPath.ShouldBe("/state/keyring");
        resolution.Settings.KeyProtection.Mode.ShouldBe(DataProtectionKeyProtectionMode.X509Certificate);
        resolution.DeprecatedKeysUsed.ShouldBeEmpty();
        resolution.Conflicts.ShouldBeEmpty();
        resolution.ConflictReason.ShouldBeNull();
    }

    [Test]
    public void Both_keys_set_to_different_values_are_refused_naming_both_keys()
    {
        var resolution = Resolve(new()
        {
            ["DataProtection:KeyRingPath"] = "/state/keyring",
            ["AgentTui:KeyRingPath"] = "/state/old-keyring",
            ["DataProtection:KeyProtection:CertificatePath"] = "/state/keyring-cert/cert.pem",
            ["AgentTui:KeyProtection:CertificatePath"] = "/state/keyring-cert/CERT.pem",
        });

        resolution.Conflicts.ShouldBe(
        [
            new DataProtectionKeyAlias("AgentTui:KeyRingPath", "DataProtection:KeyRingPath"),
            new DataProtectionKeyAlias("AgentTui:KeyProtection:CertificatePath", "DataProtection:KeyProtection:CertificatePath"),
        ]);
        var reason = resolution.ConflictReason.ShouldNotBeNull();
        reason.ShouldContain("DataProtection:KeyRingPath");
        reason.ShouldContain("AgentTui:KeyRingPath");
        reason.ShouldContain("DataProtection:KeyProtection:CertificatePath");
        reason.ShouldContain("AgentTui:KeyProtection:CertificatePath");
        resolution.DeprecatedKeysUsed.ShouldBeEmpty();
    }

    [Test]
    public void Neither_key_set_gives_the_defaults()
    {
        // appsettings.json carries the DataProtection section with empty values: empty means not set, so an
        // operator's old AgentTui key still applies instead of conflicting with a shipped default.
        var resolution = Resolve(new()
        {
            ["DataProtection:KeyRingPath"] = "",
            ["DataProtection:KeyProtection:Mode"] = "",
            ["DataProtection:KeyProtection:CertificateStoreName"] = " ",
        });

        var settings = resolution.Settings;
        settings.KeyRingPath.ShouldBe(string.Empty);
        settings.KeyProtection.Mode.ShouldBe(DataProtectionKeyProtectionMode.Auto);
        settings.KeyProtection.CertificatePath.ShouldBe(string.Empty);
        settings.KeyProtection.CertificatePrivateKeyPath.ShouldBe(string.Empty);
        settings.KeyProtection.CertificateThumbprint.ShouldBe(string.Empty);
        settings.KeyProtection.CertificateStoreName.ShouldBe("My");
        settings.KeyProtection.CertificateStoreLocation.ShouldBe("CurrentUser");
        resolution.DeprecatedKeysUsed.ShouldBeEmpty();
        resolution.Conflicts.ShouldBeEmpty();
    }

    [Test]
    public void An_empty_new_key_does_not_hide_an_old_key()
    {
        var resolution = Resolve(new()
        {
            ["DataProtection:KeyProtection:Mode"] = "",
            ["AgentTui:KeyProtection:Mode"] = "DpapiLocalMachine",
        });

        resolution.Settings.KeyProtection.Mode.ShouldBe(DataProtectionKeyProtectionMode.DpapiLocalMachine);
        resolution.DeprecatedKeysUsed.ShouldHaveSingleItem().NewKey.ShouldBe("DataProtection:KeyProtection:Mode");
        resolution.Conflicts.ShouldBeEmpty();
    }

    [Test]
    public void Every_alias_maps_an_AgentTui_key_ring_key_to_the_same_key_under_DataProtection()
    {
        DataProtectionSettingsBinder.Aliases.Select(alias => alias.OldKey).ShouldBe(
        [
            "AgentTui:KeyRingPath",
            "AgentTui:KeyProtection:Mode",
            "AgentTui:KeyProtection:CertificatePath",
            "AgentTui:KeyProtection:CertificatePrivateKeyPath",
            "AgentTui:KeyProtection:CertificateThumbprint",
            "AgentTui:KeyProtection:CertificateStoreName",
            "AgentTui:KeyProtection:CertificateStoreLocation",
        ]);
        DataProtectionSettingsBinder.Aliases.ShouldAllBe(alias =>
            alias.NewKey == "DataProtection:" + alias.OldKey.Substring("AgentTui:".Length));
    }

    [Test]
    public void Key_ring_settings_carry_no_credential_values()
    {
        var forbiddenCredentialProperties = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ApiKey", "Credential", "Password", "Secret", "Token", "Value"
        };
        typeof(DataProtectionSettings).GetProperties()
            .Concat(typeof(DataProtectionKeyProtectionSettings).GetProperties())
            .Select(property => property.Name)
            .Where(forbiddenCredentialProperties.Contains)
            .ShouldBeEmpty();
    }

    private static DataProtectionSettingsResolution Resolve(Dictionary<string, string?> values) =>
        DataProtectionSettingsBinder.Resolve(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
}
