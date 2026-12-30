using Antiphon.Yaml;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Server.Application.Services;

/// <summary>Server entry point for bounded repository YAML, including alias expansion (CARD-2222).</summary>
public static class SafeYaml
{
    public const int DefaultMaxDepth = BoundedYaml.DefaultMaxDepth;
    public const int DefaultMaxNodes = BoundedYaml.DefaultMaxNodes;

    public static YamlStream Load(string text, int maxDepth = DefaultMaxDepth, int maxNodes = DefaultMaxNodes) =>
        BoundedYaml.Load(text, maxDepth, maxNodes);

    public static void Check(string text, int maxDepth = DefaultMaxDepth, int maxNodes = DefaultMaxNodes) =>
        BoundedYaml.Check(text, maxDepth, maxNodes);
}
