using System.Text;
using Antiphon.Nightly;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace Antiphon.Tests.Invariants;

[Category("RepositoryInvariant")]
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ComposeTestHostInitInvariantTests
{
    private const string Runner = "docker-compose.server2-runner.yml";
    private const string TempRunner = "docker-compose.server2-runner.temp.yml";
    private const string Tests = "docker-compose.test.yml";
    private const string NewStack = "docker-compose.fixture.yml";
    private static readonly Dictionary<string, string[]> RequiredServices = new(StringComparer.Ordinal)
    {
        [Runner] = ["session-runner", "build-slots"],
        [TempRunner] = ["session-runner"],
        [Tests] = ["tests"],
    };
    private static readonly Lazy<HashSet<string>> RegisteredTestAssemblies = new(() =>
    {
        var root = DockerStackDocuments.RepoRoot;
        var suites = NightlyPolicy.Read(root, NightlyPolicy.PolicyPath(root)).Object.Suites;
        return suites.Values.Where(suite => !string.IsNullOrWhiteSpace(suite.Assembly))
            .Select(suite => suite.Assembly + ".dll").ToHashSet(StringComparer.Ordinal);
    });

    [Test]
    public void Test_and_build_services_require_docker_init()
    {
        var failures = CheckRepository(DockerStackDocuments.RepoRoot);
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    private static string[] CheckRepository(string root)
    {
        var paths = TestSelectionGit.Run(root,
            ["ls-files", "-z", "--deduplicate", "--",
                ":(glob)**/docker-compose*.yml", ":(glob)**/docker-compose*.yaml",
                ":(glob)**/compose*.yml", ":(glob)**/compose*.yaml",
                ":(glob)**/*.compose.yml", ":(glob)**/*.compose.yaml"])
            .Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal).ToArray();
        var documents = paths.ToDictionary(file => file,
            file => Parse(file, File.ReadAllText(Path.Combine(root, file))), StringComparer.Ordinal);
        return RequiredServices.Keys.Except(paths, StringComparer.Ordinal)
            .Select(file => $"{file} services expected a Compose file, observed missing")
            .Concat(paths.SelectMany(file => Check(file, root, documents)))
            .ToArray();
    }

    [Test]
    public void Nested_tracked_compose_files_are_checked()
    {
        const string launch = "services:\r\n  new-host:\r\n    command: [dotnet, test]\r\n";
        var files = new[]
        {
            "scripts/x/compose.yaml", "scripts/x/compose.build.yml",
            "scripts/x/docker-compose.stack.yaml", "scripts/x/docker-compose.stack.yml",
            "scripts/x/stack.compose.yaml", "scripts/x/stack.compose.yml",
        };
        var root = Directory.CreateTempSubdirectory("c2090-compose-").FullName;
        try
        {
            TestSelectionGit.Run(root, ["init", "--quiet"]);
            Directory.CreateDirectory(Path.Combine(root, "scripts", "x"));
            File.WriteAllText(Path.Combine(root, Runner), "services: { session-runner: { init: true }, build-slots: { init: true } }");
            File.WriteAllText(Path.Combine(root, TempRunner), "services: { session-runner: {} }");
            File.WriteAllText(Path.Combine(root, Tests), "services: { tests: { init: true } }");
            foreach (var file in files)
                File.WriteAllText(Path.Combine(root, file), launch, Encoding.UTF8);
            File.WriteAllText(Path.Combine(root, "scripts/x/compose.untracked.yaml"), launch);
            File.WriteAllText(Path.Combine(root, "scripts/x/compose-not-a-file.txt"), launch);
            TestSelectionGit.Run(root,
                ["-c", "core.safecrlf=false", "add", "--", Runner, TempRunner, Tests, "scripts/x/compose-not-a-file.txt", ..files]);

            CheckRepository(root).ShouldBe(files.Order(StringComparer.Ordinal)
                .Select(file => InitRequired(file, "new-host", "missing")));
            foreach (var file in files)
                File.WriteAllText(Path.Combine(root, file), launch + "    init: true\r\n", Encoding.UTF8);
            CheckRepository(root).ShouldBeEmpty();
        }
        finally
        {
            ReadOnlyDirectory.Delete(root);
        }
    }

    [Test]
    [Arguments("", "missing")]
    [Arguments("init: false", "false")]
    [Arguments("init: true", "")]
    [Arguments("init: \"true\"", "string")]
    [Arguments("init: !!str true", "string")]
    [Arguments("init: [true]", "sequence")]
    public void Declared_test_host_requires_boolean_true(string init, string observed)
    {
        var settings = init.Length == 0 ? "{}" : "{ " + init + " }";
        var failures = Check(Tests, "services:\n  tests: " + settings);
        if (observed.Length == 0)
            failures.ShouldBeEmpty();
        else
            failures.ShouldBe([InitRequired(Tests, "tests", observed)]);
    }

    [Test]
    [Arguments("services: []", "services expected a mapping, observed sequence")]
    [Arguments("services: {}", "services.tests expected a mapping, observed missing")]
    [Arguments("services: { tests: [] }", "services.tests expected a mapping, observed sequence")]
    public void Required_services_must_have_mappings(string yaml, string diagnostic)
    {
        Check(Tests, yaml).ShouldBe([$"{Tests} {diagnostic}"]);
    }

    [Test]
    public void Only_base_runner_state_setup_is_exempt()
    {
        Check(Runner, """
            services:
              session-runner: { init: true }
              build-slots: { init: true }
              state-init: { entrypoint: ["/bin/sh", "/stack/init-state.sh"] }
            """).ShouldBeEmpty();
        Check(Tests, """
            services:
              tests: { init: true }
              state-init: { entrypoint: ["/bin/sh", "/stack/init-state.sh"] }
            """).ShouldBe([InitRequired(Tests, "state-init", "missing")]);
    }

    [Test]
    [Arguments("{}", "")]
    [Arguments("{ init: true }", "")]
    [Arguments("{ init: false }", "false")]
    public void Temp_runner_can_inherit_but_cannot_disable_init(string settings, string observed)
    {
        var failures = Check(TempRunner, "services:\n  session-runner: " + settings);
        if (observed.Length == 0)
            failures.ShouldBeEmpty();
        else
            failures.ShouldBe([InitRequired(TempRunner, "session-runner", observed)]);
    }

    [Test]
    public void Temp_runner_rejects_unclassified_services()
    {
        Check(TempRunner, """
            services:
              session-runner: {}
              build-slots: { init: true }
            """).ShouldBe([$"{TempRunner} services.build-slots requires classification before it can join the temp overlay"]);
    }

    [Test]
    [Arguments("false")]
    [Arguments("true")]
    public void Temp_runner_requires_direct_init_when_merging_yaml_defaults(string inheritedInit)
    {
        var yaml = $$"""
            x-defaults: &defaults { init: {{inheritedInit}} }
            services:
              session-runner:
                <<: *defaults
            """;
        Check(TempRunner, yaml).ShouldBe([DirectInitRequired(TempRunner, "session-runner")]);
        Check(TempRunner, yaml + "\n    init: true").ShouldBeEmpty();
    }

    [Test]
    [Arguments("<<: [*host]")]
    [Arguments("extends: { service: template }")]
    public void Inherited_launcher_requires_its_own_init(string inheritance)
    {
        var yaml = $$"""
            services:
              template: &host { command: [dotnet, test], init: true }
              new-host:
                {{inheritance}}
            """;
        Check(NewStack, yaml).ShouldBe([DirectInitRequired(NewStack, "new-host")]);
        Check(NewStack, yaml + "\n    init: true").ShouldBeEmpty();
    }

    [Test]
    [Arguments("", "missing")]
    [Arguments("\n    init: false", "false")]
    [Arguments("\n    init: true", "")]
    public void Scalar_extends_requires_its_own_init(string init, string observed)
    {
        var yaml = """
            services:
              template: { command: [dotnet, test], init: true }
              new-host:
                extends: template
            """ + init;
        var failures = Check(NewStack, yaml);
        if (observed == "missing")
            failures.ShouldBe([DirectInitRequired(NewStack, "new-host")]);
        else if (observed == "false")
            failures.ShouldBe([InitRequired(NewStack, "new-host", "false")]);
        else
            failures.ShouldBeEmpty();
    }

    [Test]
    [Arguments("")]
    [Arguments("!override ")]
    [Arguments("!reset ")]
    [Arguments("!custom ")]
    public void Only_untagged_temp_overlay_can_omit_init(string tag)
    {
        var yaml = "services:\n  session-runner: " + tag;
        var failures = Check(TempRunner, yaml + "{ image: example }");
        if (tag.Length == 0)
            failures.ShouldBeEmpty();
        else
            failures.ShouldBe([DirectInitRequired(TempRunner, "session-runner")]);
        Check(TempRunner, yaml + "{ image: example, init: true }").ShouldBeEmpty();
    }

    [Test]
    public void Unavailable_cross_file_template_requires_direct_init()
    {
        const string yaml = """
            services:
              new-host:
                extends: { file: missing.yml, service: x }
            """;
        Check(NewStack, yaml).ShouldBe([DirectInitRequired(NewStack, "new-host")]);
        Check(NewStack, yaml + "\n    init: true").ShouldBeEmpty();
    }

    [Test]
    [Arguments("command: [dotnet, exec, Antiphon.Tests.Invariants.dll]")]
    [Arguments("entrypoint: dotnet exec ./out/Antiphon.Tests.Invariants.dll")]
    public void Registered_test_assembly_requires_init(string launch)
    {
        var yaml = $$"""
            services:
              new-host:
                image: mcr.microsoft.com/dotnet/sdk:9.0
                {{launch}}
            """;
        Check(NewStack, yaml).ShouldBe([InitRequired(NewStack, "new-host", "missing")]);
        Check(NewStack, yaml + "\n    init: true").ShouldBeEmpty();
    }

    [Test]
    public void Unregistered_assembly_does_not_require_init()
    {
        Check(NewStack, """
            services:
              other: { image: "mcr.microsoft.com/dotnet/sdk:9.0", command: [dotnet, exec, Other.dll] }
            """).ShouldBeEmpty();
    }

    [Test]
    public void New_service_in_test_stack_requires_init()
    {
        Check(Tests, """
            services:
              tests: { init: true }
              new-service: { image: example }
            """).ShouldBe([InitRequired(Tests, "new-service", "missing")]);
    }

    [Test]
    [Arguments("image: antiphon-server2/session-testing:fixture")]
    [Arguments("build: { target: test-runner }")]
    [Arguments("build: { target: session-testing }")]
    [Arguments("command: [dotnet, test]")]
    [Arguments("command: dotnet build")]
    [Arguments("command: dotnet run --project tests/Example")]
    [Arguments("command: [dotnet, exec, Example.Tests.dll]")]
    [Arguments("profiles: [broker]")]
    public void New_launch_declaration_requires_init(string declaration)
    {
        var yaml = "services:\n  new-host:\n    " + declaration;
        Check(NewStack, yaml).ShouldBe([InitRequired(NewStack, "new-host", "missing")]);
        Check(NewStack, yaml + "\n    init: true").ShouldBeEmpty();
    }

    [Test]
    public void Runtime_dependencies_and_delivery_fixtures_are_outside_the_launch_rule()
    {
        Check(NewStack, """
            services:
              postgres: { image: "postgres:16", command: [postgres, "-c", "log_statement=all"] }
              observer: { build: { target: delivery-fixture }, entrypoint: [dotnet, Fixture.dll, observe] }
            """).ShouldBeEmpty();
    }

    private sealed record ComposeDocument(YamlMappingNode? Services, string? Failure);

    private static ComposeDocument Parse(string file, string text)
    {
        var yaml = new YamlStream();
        try
        {
            using var reader = new StringReader(text);
            yaml.Load(reader);
        }
        catch (YamlException error)
        {
            return new(null, $"{file} services expected valid Compose YAML, observed invalid YAML at {error.Start}");
        }

        var servicesNode = yaml.Documents.Count == 1 && yaml.Documents[0].RootNode is YamlMappingNode root
            ? Get(root, "services")
            : null;
        return servicesNode is YamlMappingNode services
            ? new(services, null)
            : new(null, $"{file} services expected a mapping, observed {Describe(servicesNode)}");
    }

    private static IReadOnlyList<string> Check(string file, string text) =>
        Check(file, DockerStackDocuments.RepoRoot,
            new Dictionary<string, ComposeDocument>(StringComparer.Ordinal) { [file] = Parse(file, text) });

    private static IReadOnlyList<string> Check(string file, string root, IReadOnlyDictionary<string, ComposeDocument> documents)
    {
        var (services, failure) = documents[file];
        if (services is null)
            return [failure!];

        var required = RequiredServices.GetValueOrDefault(file) ?? [];
        var failures = new List<string>();
        foreach (var service in required.Where(service => Get(services, service) is null))
            failures.Add($"{file} services.{service} expected a mapping, observed missing");

        foreach (var (key, value) in services.Children)
        {
            if (key is not YamlScalarNode { Value: { Length: > 0 } service })
            {
                failures.Add($"{file} services expected a service name, observed {Describe(key)}");
                continue;
            }
            if (value is not YamlMappingNode settings)
            {
                failures.Add($"{file} services.{service} expected a mapping, observed {Describe(value)}");
                continue;
            }

            // The base runner's state-init is a one-shot ownership setup.
            if (file == Runner && service == "state-init")
                continue;
            if (file == TempRunner && service != "session-runner")
            {
                failures.Add($"{file} services.{service} requires classification before it can join the temp overlay");
                continue;
            }
            if (required.Length == 0 && !IsTestOrBuildHost(file, settings, root, documents))
                continue;

            var (initKey, init) = settings.Children.FirstOrDefault(entry => entry.Key is YamlScalarNode { Value: "init" });
            if (init is null)
            {
                if (!settings.Tag.IsEmpty || Get(settings, "<<") is not null
                    || Get(settings, "extends") is not null || IsAlias(key, settings))
                    failures.Add(DirectInitRequired(file, service));
                else if (file != TempRunner)
                    failures.Add(InitRequired(file, service, "missing"));
                // A plain staged overlay composes with the separately checked base runner.
            }
            else if (init is not YamlScalarNode scalar || !IsBoolean(scalar, "true", "True", "TRUE"))
                failures.Add(InitRequired(file, service, Describe(init)));
            else if (IsAlias(key, settings) || IsAlias(initKey, init))
                failures.Add(InitRequired(file, service, "alias; declare init: true directly on the service"));
        }
        return failures;
    }

    private static bool IsTestOrBuildHost(string file, YamlMappingNode settings, string root,
        IReadOnlyDictionary<string, ComposeDocument> documents)
    {
        // Walk references for launch signatures only. The service's own init is checked separately.
        var pending = new Stack<(string File, YamlMappingNode Settings)>();
        var seen = new HashSet<YamlMappingNode>(ReferenceEqualityComparer.Instance);
        pending.Push((file, settings));
        while (pending.TryPop(out var item))
        {
            if (!seen.Add(item.Settings))
                continue;
            if (HasLaunchSignature(item.Settings))
                return true;

            switch (Get(item.Settings, "<<"))
            {
                case YamlMappingNode merged:
                    pending.Push((item.File, merged));
                    break;
                case YamlSequenceNode sequence:
                    foreach (var mapping in sequence.Children.OfType<YamlMappingNode>())
                        pending.Push((item.File, mapping));
                    break;
            }

            var extends = Get(item.Settings, "extends");
            if (extends is null)
                continue;

            var baseFile = item.File;
            YamlNode? serviceNode = extends;
            if (extends is YamlMappingNode extendsMapping)
            {
                serviceNode = Get(extendsMapping, "service");
                if (Get(extendsMapping, "file") is { } fileNode)
                {
                    if (fileNode is not YamlScalarNode { Value: { Length: > 0 } reference })
                        return true;
                    var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(item.File) ?? "", reference), root);
                    baseFile = Path.GetRelativePath(root, path).Replace('\\', '/');
                }
            }

            // An unavailable template could provide a launch signature. Require direct init in that case.
            if (serviceNode is not YamlScalarNode { Value: { Length: > 0 } baseService }
                || documents.GetValueOrDefault(baseFile)?.Services is not { } baseServices
                || Get(baseServices, baseService) is not YamlMappingNode baseSettings)
                return true;
            if (RequiredServices.ContainsKey(baseFile) && (baseFile != Runner || baseService != "state-init"))
                return true;
            pending.Push((baseFile, baseSettings));
        }
        return false;
    }

    private static bool HasLaunchSignature(YamlMappingNode settings) =>
        Get(settings, "image") is YamlScalarNode { Value: { } image }
            && image.StartsWith("antiphon-server2/session-testing:", StringComparison.Ordinal)
        || Get(settings, "build") is YamlMappingNode build
            && Get(build, "target") is YamlScalarNode { Value: "test-runner" or "session-testing" }
        || Get(settings, "profiles") is YamlSequenceNode profiles
            && profiles.Children.OfType<YamlScalarNode>().Any(profile => profile.Value == "broker")
        || IsTestOrBuildCommand(Get(settings, "command"))
        || IsTestOrBuildCommand(Get(settings, "entrypoint"));

    private static bool IsTestOrBuildCommand(YamlNode? node)
    {
        var words = node switch
        {
            YamlScalarNode { Value: { } command } => command.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries),
            YamlSequenceNode command => command.Children.Select(word => (word as YamlScalarNode)?.Value ?? "").ToArray(),
            _ => [],
        };
        return words is ["dotnet", "test" or "build", ..]
            || (words is ["dotnet", "run", "--project", var project, ..] && project.StartsWith("tests/", StringComparison.Ordinal))
            || (words is ["dotnet", "exec", var assembly, ..] && IsTestAssembly(assembly));
    }

    private static bool IsTestAssembly(string assembly)
    {
        var file = assembly[(Math.Max(assembly.LastIndexOf('/'), assembly.LastIndexOf('\\')) + 1)..];
        return file.EndsWith(".Tests.dll", StringComparison.Ordinal) || RegisteredTestAssemblies.Value.Contains(file);
    }

    // YamlDotNet resolves an alias to the earlier declaration and preserves that declaration's marks.
    private static bool IsAlias(YamlNode key, YamlNode value) => value.Start.Index < key.Start.Index;

    private static YamlNode? Get(YamlMappingNode map, string key) =>
        map.Children.TryGetValue(new YamlScalarNode(key), out var node) ? node : null;

    private static bool IsBoolean(YamlScalarNode scalar, string lower, string title, string upper) =>
        (scalar.Tag == "tag:yaml.org,2002:bool" || (scalar.Tag.IsEmpty && scalar.Style == ScalarStyle.Plain))
        && (scalar.Value == lower || scalar.Value == title || scalar.Value == upper);

    private static string Describe(YamlNode? node) => node switch
    {
        null => "missing",
        YamlScalarNode scalar when IsBoolean(scalar, "false", "False", "FALSE") => "false",
        YamlScalarNode scalar when scalar.Tag == "tag:yaml.org,2002:str" || scalar.Style != ScalarStyle.Plain => "string",
        YamlScalarNode => "non-boolean scalar",
        YamlMappingNode => "mapping",
        YamlSequenceNode => "sequence",
        _ => node.NodeType.ToString(),
    };

    private static string InitRequired(string file, string service, string observed) =>
        $"C2090_COMPOSE_INIT_REQUIRED {file} services.{service}.init expected init: true, observed {observed}";

    private static string DirectInitRequired(string file, string service) =>
        InitRequired(file, service, "missing; declare init: true directly on the service");
}
