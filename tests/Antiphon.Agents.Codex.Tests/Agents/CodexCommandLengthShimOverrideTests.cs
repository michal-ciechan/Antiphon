using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Agents;

/// <summary>
/// CARD-2521: <see cref="CodexCommandLengthSessionTests"/> honours <c>ANTIPHON_CODEX_EXE</c>. Before, it always launched
/// <c>%APPDATA%\npm\codex.cmd</c>, so a Windows measurement that pointed the override at a scratch 0.177.4 prefix still ran
/// the global 0.170.0 and produced no 0.177.4 evidence. Pure path resolution over a temporary fake npm layout: no CLI runs.
/// </summary>
public sealed class CodexCommandLengthShimOverrideTests
{
    [Test]
    public void Override_naming_the_vendored_exe_resolves_to_its_own_prefix_shim()
    {
        using var layout = new FakeNpmLayout();
        var resolved = CodexCommandLengthSessionTests.ResolveNpmShim(layout.ScratchVendoredExe, layout.AppData);
        resolved.ShouldBe(layout.ScratchShim);
    }

    [Test]
    public void Override_naming_a_shim_is_used_as_given()
    {
        using var layout = new FakeNpmLayout();
        CodexCommandLengthSessionTests.ResolveNpmShim(layout.ScratchShim, layout.AppData).ShouldBe(layout.ScratchShim);
    }

    [Test]
    public void Override_outside_an_npm_prefix_skips_instead_of_using_the_global_shim()
    {
        using var layout = new FakeNpmLayout();
        var loose = Path.Combine(layout.Root, "loose", "codex.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
        File.WriteAllText(loose, "");
        var skip = Should.Throw<SkipTestException>(() => CodexCommandLengthSessionTests.ResolveNpmShim(loose, layout.AppData));
        skip.Message.ShouldContain("ANTIPHON_CODEX_EXE");
    }

    [Test]
    public void No_override_uses_the_appdata_shim()
    {
        using var layout = new FakeNpmLayout();
        CodexCommandLengthSessionTests.ResolveNpmShim(null, layout.AppData).ShouldBe(layout.GlobalShim);
        CodexCommandLengthSessionTests.ResolveNpmShim(" ", layout.AppData).ShouldBe(layout.GlobalShim);
    }

    private sealed class FakeNpmLayout : IDisposable
    {
        public FakeNpmLayout()
        {
            Root = Directory.CreateTempSubdirectory("c2521-npm-").FullName;
            AppData = Path.Combine(Root, "appdata");
            GlobalShim = Shim(Path.Combine(AppData, "npm"));
            var scratch = Path.Combine(Root, "scratch-prefix");
            ScratchShim = Shim(scratch);
            ScratchVendoredExe = Path.Combine(scratch, "node_modules", "@openai", "codex", "node_modules", "@openai",
                "codex-win32-x64", "vendor", "x86_64-pc-windows-msvc", "bin", "codex.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(ScratchVendoredExe)!);
            File.WriteAllText(ScratchVendoredExe, "");
        }

        public string Root { get; }
        public string AppData { get; }
        public string GlobalShim { get; }
        public string ScratchShim { get; }
        public string ScratchVendoredExe { get; }

        private static string Shim(string prefix)
        {
            Directory.CreateDirectory(Path.Combine(prefix, "node_modules", "@openai", "codex", "bin"));
            var shim = Path.Combine(prefix, "codex.cmd");
            File.WriteAllText(shim, "");
            return shim;
        }

        public void Dispose()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
