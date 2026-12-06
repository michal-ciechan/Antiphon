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

    [Test]
    public void Test_and_build_services_require_docker_init()
    {
        var failures = CheckRepository(DockerStackDocuments.RepoRoot);
        failures.ShouldBeEmpty(string.Join('\n', failures));
    }

    private static string[] CheckRepository(string root)
    {
        var paths = Directory.EnumerateFiles(root, "docker-compose*.yml")
            .Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToArray();
        return RequiredServices.Keys.Except(paths, StringComparer.Ordinal)
            .Select(file => $"{file} services expected a Compose file, observed missing")
            .Concat(paths.SelectMany(file => Check(file, File.ReadAllText(Path.Combine(root, file)))))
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
            using var git = new RcInputInventory.GitReader(root);
            git.Run("init", "--quiet");
            Directory.CreateDirectory(Path.Combine(root, "scripts", "x"));
            File.WriteAllText(Path.Combine(root, Runner), "services: { session-runner: { init: true }, build-slots: { init: true } }");
            File.WriteAllText(Path.Combine(root, TempRunner), "services: { session-runner: {} }");
            File.WriteAllText(Path.Combine(root, Tests), "services: { tests: { init: true } }");
            foreach (var file in files)
                File.WriteAllText(Path.Combine(root, file), launch, Encoding.UTF8);
            git.Run(["-c", "core.safecrlf=false", "add", "--", Runner, TempRunner, Tests, ..files]);
            File.WriteAllText(Path.Combine(root, "scripts/x/compose.untracked.yaml"), launch);
            File.WriteAllText(Path.Combine(root, "scripts/x/compose-not-a-file.txt"), launch);
            git.Run("add", "--", "scripts/x/compose-not-a-file.txt");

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
        Check(TempRunner, yaml).ShouldBe([InheritedInitRequired(TempRunner, "session-runner")]);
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
        Check(NewStack, yaml).ShouldBe([InheritedInitRequired(NewStack, "new-host")]);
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

    private static IReadOnlyList<string> Check(string file, string text)
    {
        var yaml = new YamlStream();
        try
        {
            using var reader = new StringReader(text);
            yaml.Load(reader);
        }
        catch (YamlException error)
        {
            return [$"{file} services expected valid Compose YAML, observed invalid YAML at {error.Start}"];
        }

        var servicesNode = yaml.Documents.Count == 1 && yaml.Documents[0].RootNode is YamlMappingNode root
            ? Get(root, "services")
            : null;
        if (servicesNode is not YamlMappingNode services)
            return [$"{file} services expected a mapping, observed {Describe(servicesNode)}"];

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
            if (required.Length == 0 && !IsTestOrBuildHost(settings))
                continue;

            var init = Get(settings, "init");
            if (init is null && file == TempRunner)
                continue; // The staged temp project composes this overlay with the checked base runner.
            if (init is not YamlScalarNode scalar || !IsBoolean(scalar, "true", "True", "TRUE"))
                failures.Add(InitRequired(file, service, Describe(init)));
        }
        return failures;
    }

    private static bool IsTestOrBuildHost(YamlMappingNode settings) =>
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
            || (words is ["dotnet", "exec", var assembly, ..] && assembly.EndsWith(".Tests.dll", StringComparison.Ordinal));
    }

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

    private static string InheritedInitRequired(string file, string service) =>
        InitRequired(file, service, "missing; declare init: true directly on the service; inheritance via <<:/extends is not accepted for test hosts");
}
