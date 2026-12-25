using Antiphon.Server.Application.Review.Cache;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #294 follow-up: the review engine version stays the same when a deployed build stamps its commit into the assembly's
/// informational version (which changes its module version id), and changes when the engine's code, a string literal of the same
/// length, an initialised array or an embedded template changes.
/// </summary>
[Category("Unit")]
public sealed class ReviewEngineVersionTests
{
    private const string Code = """
        [assembly: System.Reflection.AssemblyInformationalVersion("1.0.0+REVISION")]
        public static class Engine
        {
            public static string Prompt() => "Review the change: PROMPT";
            public static System.ReadOnlySpan<byte> Weights => new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, WEIGHT };
            public static int Pack(int n) => n * 2;
        }
        """;

    [Test]
    public void A_deployed_commit_stamp_keeps_the_version_and_an_engine_change_moves_it()
    {
        var unknown = Compile(revision: "unknown");
        var deployed = Compile(revision: "0123456789abcdef0123456789abcdef01234567");
        Mvid(unknown).ShouldNotBe(Mvid(deployed), "the stamp changes the module version id");
        Version(deployed).ShouldBe(Version(unknown));
        Version(unknown).Length.ShouldBe(12);

        Version(Compile(prompt: "range")).ShouldNotBe(Version(unknown), "a string literal of the same length");
        Version(Compile(weight: "12")).ShouldNotBe(Version(unknown), "an initialised array");
        Version(Compile(code: Code.Replace("n * 2", "n * 3"))).ShouldNotBe(Version(unknown), "a method body");
        Version(Compile(template: "two")).ShouldNotBe(Version(unknown), "an embedded template");

        ReviewEngineVersion.Current.ShouldBe(ReviewEngineVersion.Of(typeof(ReviewEngineVersion).Assembly));
        ReviewEngineVersion.Current.ShouldMatch("^[0-9a-f]{12}$");
    }

    private static byte[] Compile(string revision = "unknown", string prompt = "patch", string weight = "11", string template = "one",
        string? code = null)
    {
        var source = (code ?? Code).Replace("REVISION", revision).Replace("PROMPT", prompt).Replace("WEIGHT", weight);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is "System.Private.CoreLib.dll" or "System.Runtime.dll")
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("Engine", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, deterministic: true, allowUnsafe: true));
        using var image = new MemoryStream();
        var templateBytes = System.Text.Encoding.UTF8.GetBytes("workflow: " + template);
        var result = compilation.Emit(image, manifestResources:
            [new ResourceDescription("Engine.pr-review.yaml", () => new MemoryStream(templateBytes), isPublic: true)]);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        return image.ToArray();
    }

    private static string Version(byte[] image) => ReviewEngineVersion.Of(new MemoryStream(image));

    private static Guid Mvid(byte[] image)
    {
        using var pe = new System.Reflection.PortableExecutable.PEReader(new MemoryStream(image));
        var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
        return md.GetGuid(md.GetModuleDefinition().Mvid);
    }
}
