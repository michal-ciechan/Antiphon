// CARD-2810: the platform markers of a compiled test assembly. The metadata is read, nothing is loaded or run, so the
// markers are those of the build that the run tests. Plain C#. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Antiphon.Nightly
{
    /// <summary>
    /// The [Test] methods that an attribute on the method or its class binds to one platform, as "Namespace.Class.Method".
    /// Linux: [NativeLinuxOnly], as LinuxOnlyCensus reads it; Windows: [WindowsOnly]. A plain [LinuxOnly] is a property for
    /// filters and skips nothing: its test runs on Windows too.
    /// </summary>
    public sealed class LinuxTestsMarkers
    {
        private const string MarkerNamespace = "Antiphon.TestSupport";

        public HashSet<string> LinuxOnly { get; } = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> WindowsOnly { get; } = new HashSet<string>(StringComparer.Ordinal);

        public static LinuxTestsMarkers Read(string assemblyPath)
        {
            try
            {
                using var file = new PEReader(File.OpenRead(assemblyPath));
                var metadata = file.GetMetadataReader();
                var markers = new LinuxTestsMarkers();
                foreach (var handle in metadata.TypeDefinitions) markers.Add(metadata, handle);
                return markers;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is BadImageFormatException || e is InvalidOperationException)
            {
                throw new NightlyRefusal("the markers of " + assemblyPath + " could not be read: " + e.Message);
            }
        }

        // With [InheritsTests] a class also has the tests of its base classes in this assembly; class markers are not inherited.
        private void Add(MetadataReader metadata, TypeDefinitionHandle handle)
        {
            var type = metadata.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.Abstract) != 0) return;
            var ofClass = Attributes(metadata, type.GetCustomAttributes());
            var name = Name(metadata, handle);
            var inherits = ofClass.Contains("TUnit.Core.InheritsTestsAttribute");
            while (true)
            {
                foreach (var method in type.GetMethods().Select(metadata.GetMethodDefinition))
                {
                    var attributes = Attributes(metadata, method.GetCustomAttributes());
                    if (!attributes.Contains("TUnit.Core.TestAttribute")) continue;
                    attributes.UnionWith(ofClass);
                    var test = name + "." + metadata.GetString(method.Name);
                    if (attributes.Contains(MarkerNamespace + ".NativeLinuxOnlyAttribute")) LinuxOnly.Add(test);
                    if (attributes.Contains(MarkerNamespace + ".WindowsOnlyAttribute")) WindowsOnly.Add(test);
                }
                if (!inherits || type.BaseType.Kind != HandleKind.TypeDefinition) return;
                type = metadata.GetTypeDefinition((TypeDefinitionHandle)type.BaseType);
            }
        }

        private static HashSet<string> Attributes(MetadataReader metadata, CustomAttributeHandleCollection handles)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var handle in handles)
            {
                var constructor = metadata.GetCustomAttribute(handle).Constructor;
                var type = constructor.Kind == HandleKind.MethodDefinition
                    ? metadata.GetMethodDefinition((MethodDefinitionHandle)constructor).GetDeclaringType()
                    : metadata.GetMemberReference((MemberReferenceHandle)constructor).Parent;
                if (type.Kind == HandleKind.TypeDefinition) names.Add(Name(metadata, (TypeDefinitionHandle)type));
                else if (type.Kind == HandleKind.TypeReference)
                {
                    var reference = metadata.GetTypeReference((TypeReferenceHandle)type);
                    names.Add(metadata.GetString(reference.Namespace) + "." + metadata.GetString(reference.Name));
                }
            }
            return names;
        }

        private static string Name(MetadataReader metadata, TypeDefinitionHandle handle)
        {
            var type = metadata.GetTypeDefinition(handle);
            var name = metadata.GetString(type.Name);
            var outer = type.GetDeclaringType();
            if (!outer.IsNil) return Name(metadata, outer) + "+" + name;
            return type.Namespace.IsNil ? name : metadata.GetString(type.Namespace) + "." + name;
        }
    }
}
