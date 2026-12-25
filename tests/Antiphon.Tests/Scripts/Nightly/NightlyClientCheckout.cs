namespace Antiphon.Tests.Scripts.Nightly;

/// <summary>
/// CARD-2728: a checkout of its own for an in-process nightly tests run (NightlyTests.Run), so the run's client install
/// reads and writes this folder's client/node_modules and install stamp, never the real checkout's. It holds the policy's
/// test projects (the run's project universe check, as NightlyTestsWorld's clone does), the toolchain floor files and a
/// client whose installed tree matches its lock, so it passes on a checkout without an installed client. It has no
/// tests/expected-platform-skips.json, so the run skips the end-of-run skip roster scan, which needs the test sources.
/// </summary>
internal static class NightlyClientCheckout
{
    public const string Name = "client-checkout";

    /// <summary>The checkout under parent, created on first use.</summary>
    public static string Create(string parent)
    {
        var checkout = Path.Combine(parent, Name);
        if (Directory.Exists(checkout)) return checkout;
        NightlyTestsWorld.CopyPolicyProjects(checkout);
        // The toolchain preflight's floors (ToolchainFloor), so the run reports them as it does in the real checkout.
        Directory.CreateDirectory(Path.Combine(checkout, "docker"));
        foreach (var file in new[] { "global.json", Path.Combine("docker", "git-minimum-version.sh") })
            File.Copy(Path.Combine(NightlyPlanCases.Repo, file), Path.Combine(checkout, file));
        var client = Path.Combine(checkout, "client");
        ClientInstallReuseTests.WriteClient(client);
        ClientInstallReuseTests.WriteInstalled(client);
        return checkout;
    }
}
