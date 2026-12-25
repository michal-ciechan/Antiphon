using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

namespace Antiphon.AppHost;

internal static class DesktopClientResource
{
    internal static IResourceBuilder<ExecutableResource> AddDesktopClient(
        this IDistributedApplicationBuilder builder, string workingDirectory, int? port)
    {
        // npm lifecycle scripts use cmd.exe on Windows, where a long inherited PATH is discarded.
        var client = OperatingSystem.IsWindows()
            ? builder.AddExecutable("client", ClientNodeExecutable.Resolve(Environment.GetEnvironmentVariable("PATH")), workingDirectory, "scripts/serve.mjs")
            : builder.AddNpmApp("client", workingDirectory, "serve");
        return client.WithEnvironment("BROWSER", "none").WithHttpEndpoint(port: port, env: "VITE_PORT");
    }
}
