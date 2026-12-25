using System.Globalization;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Antiphon.Nightly;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.TestSupport;

/// <summary>
/// CARD-1842. One [ExpectedDuration] application. Seconds is null when the argument
/// is not a single numeric literal.
/// </summary>
public sealed record ExpectedDurationApplication(string ClassName, string Location, double? Seconds);

/// <summary>
/// CARD-1842. Checks [ExpectedDuration] applications against tests/Shared/expected-duration-roster.json, the
/// projection of scripts/lib/nightly-class-costs.json that `scripts/antiphon export-expected-duration-roster`
/// writes. The roster file itself (its reader, the projection and the export) is
/// Antiphon.Nightly.ExpectedDurationRosterFile in the compiled core; the attribute scan needs Roslyn, so it stays
/// here and the CLI carries no test code.
/// </summary>
public static class ExpectedDurationRoster
{
    public static IReadOnlyList<string> Differences(
        ExpectedDurationRosterDocument roster, ExpectedDurationRosterDocument expected)
    {
        var differences = new List<string>();
        if (!string.Equals(roster.Platform, expected.Platform, StringComparison.Ordinal))
            differences.Add($"platform: roster '{roster.Platform}', cost file '{expected.Platform}'");
        foreach (var name in expected.Classes.Keys.Except(roster.Classes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            differences.Add($"{name}: missing from the roster");
        foreach (var name in roster.Classes.Keys.Except(expected.Classes.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            differences.Add($"{name}: absent from the cost file");
        foreach (var (name, entry) in roster.Classes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (expected.Classes.TryGetValue(name, out var want) && entry != want)
                differences.Add($"{name}: roster {entry}, cost file {want}");
        }

        return differences;
    }

    public static IReadOnlyList<ExpectedDurationApplication> FindApplications(string source, string location)
    {
        var applications = new List<ExpectedDurationApplication>();
        var tree = CSharpSyntaxTree.ParseText(source);
        foreach (var attribute in tree.GetRoot().DescendantNodes().OfType<AttributeSyntax>())
        {
            if (RightmostName(attribute.Name) is not ("ExpectedDuration" or "ExpectedDurationAttribute"))
                continue;
            var line = attribute.GetLocation().GetLineSpan().StartLinePosition.Line + 1;
            applications.Add(new ExpectedDurationApplication(
                EnclosingClassName(attribute), $"{location}:{line}", LiteralSeconds(attribute)));
        }

        return applications;
    }

    public static IReadOnlyList<ExpectedDurationApplication> FindApplications(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        using var image = File.OpenRead(assembly.Location);
        return FindApplications(image, assembly.GetName().Name ?? "assembly");
    }

    /// <summary>
    /// The class-level [ExpectedDuration] rows of an assembly image, read from its metadata (CARD-2737). Loading every
    /// type to ask for its attributes (Assembly.GetTypes over Antiphon.Tests, about 31,000 types) was 4.4 s of the
    /// tree check's 4.9 s at load 37. The attribute is sealed and class-only, so its rows on type definitions are what
    /// GetCustomAttribute found; it is matched by name whether the image defines it or references it.
    /// </summary>
    public static IReadOnlyList<ExpectedDurationApplication> FindApplications(Stream image, string location)
    {
        using var pe = new PEReader(image, PEStreamOptions.LeaveOpen);
        var metadata = pe.GetMetadataReader();
        var applications = new List<ExpectedDurationApplication>();
        foreach (var handle in metadata.CustomAttributes)
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Parent.Kind != HandleKind.TypeDefinition || !IsExpectedDuration(metadata, attribute.Constructor))
                continue;
            // The one constructor takes the seconds: prolog 0x0001, then the double.
            var value = metadata.GetBlobReader(attribute.Value);
            double? seconds = value.ReadUInt16() == 1 && value.RemainingBytes >= sizeof(double) ? value.ReadDouble() : null;
            applications.Add(new ExpectedDurationApplication(
                TypeName(metadata, (TypeDefinitionHandle)attribute.Parent), location, seconds));
        }

        return applications.OrderBy(application => application.ClassName, StringComparer.Ordinal).ToList();
    }

    private static bool IsExpectedDuration(MetadataReader metadata, EntityHandle constructor)
    {
        var (ns, name) = constructor.Kind switch
        {
            HandleKind.MethodDefinition => Named(metadata,
                metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()),
            HandleKind.MemberReference
                when metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent is { Kind: HandleKind.TypeReference } parent
                => Named(metadata, (TypeReferenceHandle)parent),
            _ => (null, null),
        };
        return ns == typeof(ExpectedDurationAttribute).Namespace && name == nameof(ExpectedDurationAttribute);
    }

    private static (string?, string?) Named(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        return (metadata.GetString(type.Namespace), metadata.GetString(type.Name));
    }

    private static (string?, string?) Named(MetadataReader metadata, TypeReferenceHandle handle)
    {
        var type = metadata.GetTypeReference(handle);
        return (metadata.GetString(type.Namespace), metadata.GetString(type.Name));
    }

    // Type.FullName spelling: Namespace.Outer+Inner.
    private static string TypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(type.Name);
        if (!type.GetDeclaringType().IsNil)
            return TypeName(metadata, type.GetDeclaringType()) + "+" + name;
        var ns = metadata.GetString(type.Namespace);
        return ns.Length == 0 ? name : ns + "." + name;
    }

    public static IReadOnlyList<string> Check(
        ExpectedDurationRosterDocument roster, IEnumerable<ExpectedDurationApplication> applications)
    {
        var failures = new List<string>();
        foreach (var application in applications)
        {
            if (application.Seconds is not { } seconds)
            {
                failures.Add($"{application.Location}: [ExpectedDuration] on {application.ClassName} needs one numeric literal seconds argument");
                continue;
            }

            // The packer prices from the cost file and never reads the attribute.
            if (!roster.Classes.TryGetValue(application.ClassName, out var entry))
            {
                failures.Add($"{application.Location}: {application.ClassName} carries [ExpectedDuration({Number(seconds)})] but is absent from {ExpectedDurationRosterFile.RelativePath}");
                continue;
            }

            if (entry.Seconds != seconds)
                failures.Add($"{application.Location}: {application.ClassName} [ExpectedDuration({Number(seconds)})] differs from roster seconds {Number(entry.Seconds)}");
        }

        return failures;
    }

    private static string RightmostName(NameSyntax name) => name switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => name.ToString(),
    };

    private static string EnclosingClassName(AttributeSyntax attribute)
    {
        var types = attribute.Ancestors().OfType<BaseTypeDeclarationSyntax>()
            .Reverse().Select(type => type.Identifier.ValueText).ToList();
        var namespaces = attribute.Ancestors().OfType<BaseNamespaceDeclarationSyntax>()
            .Reverse().Select(ns => ns.Name.ToString()).ToList();
        var type = types.Count == 0 ? "<no type>" : string.Join("+", types);
        return namespaces.Count == 0 ? type : string.Join(".", namespaces) + "." + type;
    }

    private static double? LiteralSeconds(AttributeSyntax attribute)
    {
        if (attribute.ArgumentList is not { Arguments: [var argument] }
            || argument.NameEquals is not null
            || argument.NameColon is not null
            || argument.Expression is not LiteralExpressionSyntax literal
            || !literal.IsKind(SyntaxKind.NumericLiteralExpression))
            return null;
        return Convert.ToDouble(literal.Token.Value, CultureInfo.InvariantCulture);
    }

    private static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
}
