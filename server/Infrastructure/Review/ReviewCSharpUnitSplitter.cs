using Antiphon.Server.Application.Interfaces;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Server.Infrastructure.Review;

internal sealed class ReviewCSharpUnitSplitter : IReviewUnitSplitter
{
    public bool Supports(string path) => Path.GetExtension(path).Equals(".cs", StringComparison.OrdinalIgnoreCase);

    public IReadOnlyList<ReviewUnitSpan> Split(string path, string text, int preferredMaxChars, CancellationToken ct)
        => Parse(path, text, preferredMaxChars, ct).Spans;

    public ReviewUnitParse Parse(string path, string text, int preferredMaxChars, CancellationToken ct)
    {
        var tree = CSharpSyntaxTree.ParseText(text, cancellationToken: ct);
        if (tree.GetDiagnostics(ct).Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            return new([], [], []);
        var root = tree.GetCompilationUnitRoot(ct);

        var units = new List<ReviewUnitSpan>();
        void Add(string kind, string name, int start, int end) => units.Add(new(kind, name, start, end));
        void Visit(SyntaxList<MemberDeclarationSyntax> members, string parent)
        {
            for (var i = 0; i < members.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var member = members[i];
                switch (member)
                {
                    case BaseNamespaceDeclarationSyntax scope:
                        Visit(scope.Members, parent);
                        break;
                    case TypeDeclarationSyntax type:
                        var name = parent + type.Identifier.ValueText;
                        var end = type.OpenBraceToken.RawKind == 0 || type.OpenBraceToken.IsMissing ? type.Span.End : type.OpenBraceToken.Span.End;
                        Add("type", name, type.SpanStart, end);
                        Visit(type.Members, name + ".");
                        break;
                    case EnumDeclarationSyntax enumeration:
                        Add("enum", parent + enumeration.Identifier.ValueText, member.SpanStart, member.Span.End);
                        break;
                    case BaseFieldDeclarationSyntax field:
                        var firstField = field.Declaration.Variables[0].Identifier.ValueText;
                        while (i + 1 < members.Count && members[i + 1] is BaseFieldDeclarationSyntax)
                            i++;
                        Add("fields", parent + firstField, member.SpanStart, members[i].Span.End);
                        break;
                    default:
                        Add("member", parent + MemberName(member), member.SpanStart, member.Span.End);
                        break;
                }
            }
        }

        Visit(root.Members, "");
        var imports = root.DescendantNodes().OfType<UsingDirectiveSyntax>()
            .Select(directive => directive.NamespaceOrType.ToString().Replace("global::", "", StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal).ToArray();
        var namespaces = root.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>()
            .Select(scope => string.Join(".", scope.AncestorsAndSelf().OfType<BaseNamespaceDeclarationSyntax>()
                .Reverse().Select(part => part.Name.ToString()))).Distinct(StringComparer.Ordinal).ToArray();
        return new(units, imports, namespaces);
    }

    private static string MemberName(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => method.Identifier.ValueText,
        ConstructorDeclarationSyntax constructor => constructor.Identifier.ValueText,
        PropertyDeclarationSyntax property => property.Identifier.ValueText,
        EventDeclarationSyntax @event => @event.Identifier.ValueText,
        DelegateDeclarationSyntax @delegate => @delegate.Identifier.ValueText,
        IndexerDeclarationSyntax => "this",
        _ => member.Kind().ToString(),
    };
}
