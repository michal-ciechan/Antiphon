using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly;

// One unprivileged session-testing container. No DinD entrypoint, mounts, existing
// package cache, network or host shell. Use the pin's SDK policy and tool versions.
internal static class ReleaseImageProbe
{
    private static readonly Dictionary<string, string> Pins = new()
    {
        ["git"] = "GIT_VERSION", ["codex"] = "CODEX_VERSION", ["claude"] = "CLAUDE_CODE_VERSION",
        ["grok"] = "GROK_VERSION", ["jq"] = "JQ_VERSION",
    };

    internal static string Script(string source)
    {
        var sdk = Convert.ToBase64String(File.ReadAllBytes(Path.Combine(source, "global.json")));
        return $$"""
            set -euo pipefail
            trap 'echo "PROBE_FAILED $step"' ERR
            step=setup
            cd "$(mktemp -d)"
            export HOME="$PWD" DOTNET_CLI_HOME="$PWD" NUGET_PACKAGES="$PWD/packages" NUGET_SCRATCH="$PWD/scratch"
            export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE=true DISABLE_AUTOUPDATER=1
            echo '{{sdk}}' | base64 -d > global.json
            for tool in git codex claude grok jq node pwsh docker dotnet; do
              step="version-$tool"
              version=$("$tool" --version)
              echo "PROBE $tool $version"
            done
            echo '<configuration><packageSources><clear/></packageSources><fallbackPackageFolders><clear/></fallbackPackageFolders></configuration>' > NuGet.Config
            for tfm in net9.0 net10.0; do
              mkdir "$tfm"
              cat > "$tfm/Offline.csproj" <<XML
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>$tfm</TargetFramework><UseAppHost>true</UseAppHost><NuGetAudit>false</NuGetAudit></PropertyGroup>
              <ItemGroup><FrameworkReference Include="Microsoft.AspNetCore.App" /></ItemGroup>
            </Project>
            XML
              echo 'System.Console.WriteLine(new Microsoft.AspNetCore.Http.DefaultHttpContext().Response.StatusCode);' > "$tfm/Program.cs"
              step="$tfm-restore"
              dotnet restore "$tfm/Offline.csproj" --configfile NuGet.Config --no-http-cache -maxcpucount:1
              step="$tfm-build"
              dotnet build "$tfm/Offline.csproj" --no-restore -maxcpucount:1
              step="$tfm-run"
              test "$("$tfm/bin/Debug/$tfm/Offline")" = 200
              echo "PROBE $tfm passed"
            done
            """.ReplaceLineEndings("\n");
    }

    internal static string Missing(Dictionary<string, string> checks)
    {
        foreach (var key in Pins.Keys.Concat(["node", "pwsh", "docker", "dotnet", "net9.0", "net10.0"]))
            if (!checks.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value) ||
                (key.StartsWith("net", StringComparison.Ordinal) && value != "passed")) return key;
        return null;
    }

    internal static void Grade(string source, string output, Dictionary<string, string> checks)
    {
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!line.StartsWith("PROBE ", StringComparison.Ordinal)) continue;
            var parts = line.Split(' ', 3);
            if (parts.Length != 3 || !checks.TryAdd(parts[1], parts[2])) throw new NightlyRefusal("output");
        }
        if (Missing(checks) is string missing) throw new NightlyRefusal("missing-" + missing);
        var file = File.ReadAllLines(Path.Combine(source, CodexImageQualification.Dockerfile));
        foreach (var (tool, arg) in Pins)
        {
            var prefix = "ARG " + arg + "=";
            var pin = file.Single(line => line.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
            if (Regex.Match(checks[tool], @"\d+\.\d+\.\d+").Value != pin) throw new NightlyRefusal("version-" + tool);
        }
        if (!checks["dotnet"].StartsWith("10.", StringComparison.Ordinal)) throw new NightlyRefusal("version-dotnet");
        if (!checks["node"].StartsWith("v22.", StringComparison.Ordinal)) throw new NightlyRefusal("version-node");
        if (!checks["pwsh"].StartsWith("PowerShell 7.", StringComparison.Ordinal)) throw new NightlyRefusal("version-pwsh");
        if (!checks["docker"].StartsWith("Docker version ", StringComparison.Ordinal)) throw new NightlyRefusal("version-docker");
    }
}
