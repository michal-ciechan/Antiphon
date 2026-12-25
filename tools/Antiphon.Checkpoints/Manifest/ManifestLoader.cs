using Antiphon.HostCleanup.Checkpoints;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Antiphon.Checkpoints;

public static class ManifestLoader
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    private static readonly ISerializer Serializer = new SerializerBuilder()
        .WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    public static CheckpointManifest LoadYaml(string yaml, string worktreeRoot, bool validate = true)
    {
        CheckpointManifest manifest;
        try
        {
            var stream = new YamlDotNet.RepresentationModel.YamlStream();
            stream.Load(new StringReader(yaml));
            ValidateConditionalReferences(stream);
            if (stream.Documents.FirstOrDefault()?.RootNode is YamlDotNet.RepresentationModel.YamlMappingNode root
                && root.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("timeouts"), out var timeouts)
                && timeouts is YamlDotNet.RepresentationModel.YamlMappingNode mapping
                && mapping.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("hardWallMinutes"), out var scalar)
                && (scalar is not YamlDotNet.RepresentationModel.YamlScalarNode value
                    || !int.TryParse(value.Value, out var minutes) || minutes <= 0))
                throw new ManifestValidationException("hardWallMinutes", "hardWallMinutes must be a positive integer when present");
            manifest = Deserializer.Deserialize<CheckpointManifest>(yaml) ?? throw new ManifestValidationException("yaml", "empty manifest");
        }
        catch (ManifestValidationException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new ManifestValidationException("yaml", "malformed manifest: " + ex.Message);
        }

        manifest.Build ??= new BuildDefaults();
        manifest.Parallel ??= new ParallelDefaults();
        manifest.Timeouts ??= new TimeoutDefaults();
        manifest.Rerun ??= new RerunDefaults();
        manifest.Baseline ??= new BaselineDefaults();
        manifest.Builds ??= [];
        manifest.Checkpoints ??= [];
        // outputPath repeats the build's name; it is no path since 2026-12-21, so a manifest may leave it out.
        foreach (var build in manifest.Builds.Where(build => string.IsNullOrEmpty(build.OutputPath) && !string.IsNullOrWhiteSpace(build.Id)))
            build.OutputPath = build.Id + "/";
        manifest.Rerun.KnownFlaky ??= [];
        manifest.Build.Properties ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(manifest.ResultsRoot))
            manifest.ResultsRoot = ".antiphon/checkpoints";
        if (string.IsNullOrWhiteSpace(manifest.Build.Slots))
            manifest.Build.Slots = "auto";
        if (manifest.Build.SlotWaitMinutes <= 0)
            manifest.Build.SlotWaitMinutes = 45;
        if (manifest.Timeouts.RowMinutes <= 0)
            manifest.Timeouts.RowMinutes = 15;
        if (manifest.Timeouts.TotalMinutes <= 0)
            manifest.Timeouts.TotalMinutes = 90;

        if (validate)
            ManifestValidator.Validate(manifest, worktreeRoot);
        return manifest;
    }

    public static CheckpointManifest LoadFile(string path, string worktreeRoot, bool validate = true, CheckpointCleanupContext? context = null, CancellationToken cancellationToken = default) =>
        LoadYaml(ReceiptFile.ReadText(context ?? CheckpointCleanupDefaults.Context, path, cancellationToken), worktreeRoot, validate);

    public static string ToYaml(CheckpointManifest manifest) => Serializer.Serialize(manifest);

    // Inspect the supplied node before deserialization/coercion/normalization. In particular,
    // a null key must never become an absent opt-in through IgnoreUnmatchedProperties.
    private static void ValidateConditionalReferences(YamlDotNet.RepresentationModel.YamlStream stream)
    {
        if (stream.Documents.FirstOrDefault()?.RootNode is not YamlDotNet.RepresentationModel.YamlMappingNode root
            || !root.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("checkpoints"), out var rows)
            || rows is not YamlDotNet.RepresentationModel.YamlSequenceNode sequence)
            return;
        foreach (var node in sequence.Children.OfType<YamlDotNet.RepresentationModel.YamlMappingNode>())
        {
            if (!node.Children.TryGetValue(new YamlDotNet.RepresentationModel.YamlScalarNode("conditionalSkips"), out var value))
                continue;
            if (value is not YamlDotNet.RepresentationModel.YamlScalarNode scalar
                || (!scalar.Tag.IsEmpty && scalar.Tag.Value != "tag:yaml.org,2002:str")
                || !ConditionalSkipContract.IsValidId(scalar.Value))
                throw new ManifestValidationException("conditionalSkips", "conditionalSkips must be a single nonempty contract ID");
        }
    }
}
