// Test-source reads for the expected-skip scans (NightlyExpectedSkips), and the source-gap check itself
// (Get-NightlyExpectedSkipSourceGaps when it was PowerShell).
//
// ReadText is File.ReadAllText through ReadThroughFileSystem.Shared (src/Antiphon.IO.ReadThrough), the process's one
// read-through cache, which every other reader in the process (the gate scan, the C# index, the test hosts' checkout
// reads) shares. A kept text is reused only while the file keeps the length and last-write time it had when read, and
// a text is kept only when that write time was already more than 3 s (RacySeconds) old at read time (git's
// racy-clean rule): any later rewrite stamps a newer time, so an edit that keeps the length cannot be missed. A nightly
// run scans the same tree several times (each in-process invocation of nightly-tests.ps1, and the source-gap,
// reason-gap and class-map walks of each); only the first read of each file pays for the I/O.
//
// The source-gap check reads only the files git grep (scripts/lib/SourceGrep.cs) finds a roster class name in, 16 at a
// time, instead of walking all of tests/ (about 4,400 files) until every name is found: a name no file holds (a stale
// roster entry) used to read the whole tree, which cost about two minutes of Defender first-open scans on a cold checkout.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using Antiphon.IO.ReadThrough;
using Antiphon.SourceSearch;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Antiphon.Nightly
{
    public static class NightlyTestSources
    {
        // The racy-clean window, the same as ReadThroughOptions.SettleTime's default (the assembly digest cache in
        // NightlyCore uses it too).
        public const double RacySeconds = 3;

        /// <summary>File.ReadAllText(path), reusing an earlier read while the file is provably unchanged.</summary>
        public static string ReadText(string path) => ReadThroughFileSystem.Shared.File.ReadAllText(path);

        /// <summary>
        /// Roster identities with no matching qualified [Test] method in the test source tree.
        /// </summary>
        public static string[] ExpectedSkipSourceGaps(string testsRoot, string[] tests)
        {
            if (tests == null || tests.Length == 0) return Array.Empty<string>();
            var identities = tests.Select(test => test ?? "").ToArray();
            if (!Directory.Exists(testsRoot)) return identities;
            var declarations = identities.Select(DeclarationIdentity).ToArray();
            var missing = new HashSet<string>(declarations, StringComparer.Ordinal);
            var classNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var identity in missing)
            {
                var methodDot = identity.LastIndexOf('.');
                if (methodDot <= 0) continue;
                var classStart = Math.Max(identity.LastIndexOf('.', methodDot - 1), identity.LastIndexOf('+', methodDot - 1)) + 1;
                var arity = identity.IndexOf('`', classStart, methodDot - classStart);
                classNames.Add(identity.Substring(classStart, (arity < 0 ? methodDot : arity) - classStart));
            }
            var files = SourceGrep.FilesContaining("git", testsRoot, SourceGrep.CSharpFiles, classNames);
            var texts = ReadThroughFileSystem.Shared.ReadAll(files);
            foreach (var text in texts)
            {
                if (missing.Count == 0) break;
                // git grep saw the name; the text read now decides (the file may have changed since).
                if (!classNames.Any(candidate => text.Contains(candidate, StringComparison.Ordinal))) continue;
                foreach (var type in CSharpSyntaxTree.ParseText(text).GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>())
                {
                    if (!classNames.Contains(type.Identifier.ValueText)) continue;
                    var namespacePrefix = string.Concat(type.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().Reverse()
                        .Select(ns => string.Concat(ns.Name.DescendantTokens().Select(token => token.ValueText)) + "."));
                    var qualifiedClass = namespacePrefix + string.Join("+", type.AncestorsAndSelf()
                        .OfType<TypeDeclarationSyntax>().Reverse().Select(MetadataName));
                    foreach (var method in type.Members.OfType<MethodDeclarationSyntax>())
                    {
                        if (method.AttributeLists.SelectMany(list => list.Attributes)
                            .Any(attribute => attribute.Name.GetLastToken().ValueText is "Test" or "TestAttribute"))
                            missing.Remove(qualifiedClass + "." + method.Identifier.ValueText);
                    }
                }
            }
            return identities.Where((_, i) => missing.Contains(declarations[i])).ToArray();
        }

        private static string MetadataName(TypeDeclarationSyntax type)
        {
            var name = type.Identifier.ValueText;
            var arity = type.TypeParameterList?.Parameters.Count ?? 0;
            return arity == 0 ? name : name + "`" + arity.ToString(CultureInfo.InvariantCulture);
        }

        // TUnit's TRX uses Type.FullName. A constructed generic class includes its
        // argument types, but the source census checks the generic declaration.
        private static string DeclarationIdentity(string identity)
        {
            var methodDot = identity.LastIndexOf('.');
            var arguments = identity.IndexOf('[');
            if (arguments > 0 && arguments < methodDot && identity[methodDot - 1] == ']'
                && TypeName.TryParse(identity.AsSpan(0, methodDot), out var type)
                && type.AssemblyName == null && type.IsConstructedGenericType && HasValidGenericArguments(type))
                return identity.Substring(0, arguments) + identity.Substring(methodDot);
            return identity;
        }

        private static bool HasValidGenericArguments(TypeName type)
        {
            var arguments = type.GetGenericArguments();
            return TryGetArity(type.GetGenericTypeDefinition(), out var arity) && arguments.Length == arity
                && arguments.All(argument => !argument.IsByRef && !argument.IsPointer && IsClosedType(argument));
        }

        private static bool IsClosedType(TypeName type)
        {
            if (type.IsArray || type.IsPointer) return IsClosedType(type.GetElementType());
            if (type.IsByRef) return false;
            if (type.IsConstructedGenericType) return HasValidGenericArguments(type);
            return TryGetArity(type, out var arity) && arity == 0;
        }

        private static bool TryGetArity(TypeName type, out int arity)
        {
            arity = 0;
            // Reflection's name parser also accepts embedded spaces in names; source types do not have them.
            if (type.FullName.Any(char.IsWhiteSpace)) return false;
            // Each metadata name declares its own parameters. The argument list supplies those of all declaring types too.
            for (var part = type; part != null; part = part.IsNested ? part.DeclaringType : null)
            {
                var name = part.Name;
                var marker = name.LastIndexOf('`');
                if (marker < 0) continue;
                if (marker == 0 || !int.TryParse(name.AsSpan(marker + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count)
                    || count <= 0 || count > int.MaxValue - arity) return false;
                arity += count;
            }
            return true;
        }
    }
}
