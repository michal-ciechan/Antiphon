using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Antiphon.Nightly;
using Antiphon.Tests.Agents;
using Antiphon.Tests.Application;
using Antiphon.Tests.Infrastructure;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Shouldly;
using TUnit.Core;
using SkipTestException = TUnit.Core.Exceptions.SkipTestException;
using Entry = Antiphon.Tests.Scripts.WindowsUnitSkipRoster.Entry;

namespace Antiphon.Tests.Scripts;

[Timeout(600_000)]
[Category("Unit")]
public sealed class WindowsUnitPlatformAdmissionTests
{
    private static readonly XNamespace Trx = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010";
    internal const string ChildFilter = "/*/*/(HostJqPrerequisiteScriptTests*)|(JqRunnerImageContractTests*)|(JqRunnerImageContractInvariantTests*)|(GrokSha256PinTests*)|(CodexRootExecContractTests*)|(CodexRootExecContractInvariantTests*)|(GitMinimumVersionGuardTests*)|(ChannelOutboundStorageTests*)/*";

    [Test]
    public void C1210_Guard_matches_native_platform()
    {
        foreach (var entry in WindowsUnitSkipRoster.Native.DistinctBy(entry => entry.Class))
        {
            var type = typeof(WindowsUnitPlatformAdmissionTests).Assembly.GetType(entry.Namespace + "." + entry.Class);
            type.ShouldNotBeNull("c1210-exact-reason: " + entry.Class);
            var field = type.GetField("NativeLinuxReason", BindingFlags.Static | BindingFlags.NonPublic);
            field.ShouldNotBeNull("c1210-exact-reason: " + entry.Class);
            field.GetRawConstantValue().ShouldBe(entry.Reason, "c1210-exact-reason: " + entry.Class);
            Exception? observed = null;
            try { NativeLinuxGate.Require((string)field.GetRawConstantValue()!); }
            catch (Exception exception) { observed = exception; }
            if (OperatingSystem.IsLinux()) observed.ShouldBeNull("c1210-native-admission");
            else
            {
                observed.ShouldNotBeNull("c1210-native-admission");
                observed.GetType().ShouldBe(typeof(SkipTestException), "c1210-native-admission");
                observed.Message.ShouldBe(entry.Reason + " [requires:linux]", "c1210-exact-reason");
            }
        }
    }

    internal static string[] WindowsShapedHostObservations()
    {
        var selected = new HashSet<string>(StringComparer.Ordinal);
        foreach (System.Text.RegularExpressions.Match match in System.Text.RegularExpressions.Regex.Matches(ChildFilter, @"\(([A-Za-z0-9_]+)\*\)"))
            selected.Add(match.Groups[1].Value);
        var observed = new List<string>();
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;
        foreach (var type in typeof(WindowsUnitPlatformAdmissionTests).Assembly.GetTypes())
        {
            if (!selected.Contains(type.Name)) continue;
            var classSkip = type.GetCustomAttributes(typeof(Antiphon.TestSupport.NativeLinuxOnlyAttribute), inherit: false).Length > 0;
            foreach (var method in type.GetMethods(flags))
            {
                if (method.GetCustomAttributes(typeof(TestAttribute), inherit: false).Length == 0) continue;
                var methodSkip = method.GetCustomAttributes(typeof(Antiphon.TestSupport.NativeLinuxOnlyAttribute), inherit: false).Length > 0;
                if (!classSkip && !methodSkip) continue;
                var cases = method.GetCustomAttributes(inherit: false).Count(attribute => attribute.GetType().Name == "ArgumentsAttribute");
                if (cases == 0) cases = 1;
                var identity = type.Namespace + "." + type.Name + "." + method.Name;
                for (var index = 0; index < cases; index++) observed.Add(identity);
            }
        }
        return observed.Order(StringComparer.Ordinal).ToArray();
    }

    private sealed record Observation(string Identity, string Outcome, string Reason);

    private static void Audit(XDocument document, Entry[] hosts, Entry[] portable, Entry[] conditional, int exit)
    {
        var root = document.Root;
        (root?.Name == Trx + "TestRun").ShouldBeTrue("c1210-trx-root");
        var definitionSections = root!.Elements(Trx + "TestDefinitions").ToArray();
        definitionSections.Length.ShouldBe(1, "c1210-definition");
        var resultSections = root.Elements(Trx + "Results").ToArray();
        resultSections.Length.ShouldBe(1, "c1210-host-roster");
        var definitions = definitionSections[0].Elements(Trx + "UnitTest").ToArray();
        var results = resultSections[0].Elements(Trx + "UnitTestResult").ToArray();
        var observations = new List<Observation>();
        foreach (var result in results)
        {
            var id = (string?)result.Attribute("testId");
            string.IsNullOrEmpty(id).ShouldBeFalse("c1210-definition");
            var matches = definitions.Where(definition => (string?)definition.Attribute("id") == id).ToArray();
            matches.Length.ShouldBe(1, "c1210-definition");
            var methods = matches[0].Elements(Trx + "TestMethod").ToArray();
            methods.Length.ShouldBe(1, "c1210-method");
            var className = (string?)methods[0].Attribute("className");
            var methodName = (string?)methods[0].Attribute("name");
            (!string.IsNullOrEmpty(className) && !string.IsNullOrEmpty(methodName)).ShouldBeTrue("c1210-method");
            var traces = result.Elements(Trx + "Output").Elements(Trx + "DebugTrace").ToArray();
            observations.Add(new Observation(className + "." + methodName, (string?)result.Attribute("outcome") ?? "",
                traces.Length == 1 ? traces[0].Value : "<missing-or-ambiguous>"));
        }
        var expected = hosts.Concat(portable).Concat(conditional).ToArray();
        observations.All(item => expected.Any(entry => entry.Identity == item.Identity)).ShouldBeTrue("c1210-host-roster: identity");
        foreach (var (entries, label) in new[] { (hosts, "c1210-host-roster"), (portable, "c1210-portable-roster"), (conditional, "c1210-conditional-roster") })
        {
            observations.Where(item => entries.Any(entry => entry.Identity == item.Identity)).Select(item => item.Identity).Order(StringComparer.Ordinal).ToArray()
                .ShouldBe(entries.SelectMany(entry => Enumerable.Repeat(entry.Identity, entry.Results)).Order(StringComparer.Ordinal).ToArray(), label);
        }
        foreach (var item in observations)
        {
            var host = hosts.SingleOrDefault(entry => entry.Identity == item.Identity);
            var capability = conditional.SingleOrDefault(entry => entry.Identity == item.Identity);
            if (host is not null)
            {
                item.Outcome.ShouldBe("NotExecuted", "c1210-host-roster");
                item.Reason.ShouldBe("Skipped: " + host.Reason + " [requires:linux]", "c1210-result-reason");
            }
            else if (capability is not null)
            {
                (item.Outcome is "Passed" or "NotExecuted").ShouldBeTrue("c1210-conditional-roster");
                if (item.Outcome == "NotExecuted") item.Reason.ShouldBe("Skipped: " + capability.Reason, "c1210-result-reason");
            }
            else item.Outcome.ShouldBe("Passed", "c1210-portable-roster");
        }
        var summaries = root.Elements(Trx + "ResultSummary").ToArray();
        summaries.Length.ShouldBe(1, "c1210-counters");
        var counters = summaries[0].Elements(Trx + "Counters").ToArray();
        counters.Length.ShouldBe(1, "c1210-counters");
        foreach (var (name, value) in new[] { ("total", observations.Count), ("executed", observations.Count(item => item.Outcome != "NotExecuted")),
                     ("passed", observations.Count(item => item.Outcome == "Passed")), ("failed", 0), ("notExecuted", observations.Count(item => item.Outcome == "NotExecuted")) })
            ((string?)counters[0].Attribute(name)).ShouldBe(value.ToString(System.Globalization.CultureInfo.InvariantCulture), "c1210-counters: " + name);
        exit.ShouldBe(0, "c1210-child-exit");
    }

    [Test]
    public void C1210_Audit_rejects_empty_or_incomplete_outcomes()
    {
        Entry[] capabilities = [new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "C1059_Source_reads_reject_file_links", 1,
            "CARD-1210: file-link controls require symbolic-link creation privilege on Windows; capability unavailable."),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Output_rename_and_link_swap_after_inspection_seals_the_opened_file", 1,
            "CARD-1210: file-link controls require symbolic-link creation privilege on Windows; capability unavailable.")];
        Entry[] storagePortable =
        [
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "C1059_Source_reads_require_captured_roots_without_traversal", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "C1059_Source_reads_reject_directory_links", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "C1059_Source_length_is_checked_before_reading_with_a_finite_budget", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "C1059_Source_reads_refuse_nonregular_files_without_blocking", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Failed_staging_never_exposes_a_partial_snapshot", 5, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Frozen_reply_and_input_bytes_survive_source_mutation", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Oversized_reply_never_exposes_snapshot_directory", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Exactly_fourteen_mebibytes_of_original_bytes_can_be_staged", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Serialized_limit_counts_unicode_metadata_and_base64_at_exact_boundary", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Near_default_wire_cap_accepts_exact_serialized_size_and_refuses_one_more_byte", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Converted_files_are_sealed_with_original_sources_and_frozen_routing", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Manifested_zip_sources_are_expanded_from_attached_bytes", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Source_zip_expansion_accepts_exact_budget_and_refuses_one_extra_byte", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Inline_and_zip_sources_share_the_expanded_budget", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Attachment_source_url_does_not_supply_worker_input", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Source_zip_manifest_rejects_unsafe_or_ambiguous_members", 9, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Worker_created_sealed_reply_cannot_bypass_manifest_validation_on_recovery", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Output_manifest_cannot_override_frozen_routing", 1, ""),
            new("Antiphon.Tests.Application", "ChannelOutboundStorageTests", "Complete_source_stamp_requires_every_manifested_attachment", 1, ""),
        ];
        WindowsUnitSkipRoster.Conditional.ShouldBe(capabilities, "c1210-conditional-roster: frozen identities and reasons");
        WindowsUnitSkipRoster.StoragePortable.ShouldBe(storagePortable, "c1210-portable-roster: frozen storage identities");
        FileLink.PrivilegeReason.ShouldBe(capabilities[0].Reason, "c1210-filelink-exact-reason");
        ChildFilter.ShouldBe("/*/*/(HostJqPrerequisiteScriptTests*)|(JqRunnerImageContractTests*)|(JqRunnerImageContractInvariantTests*)|(GrokSha256PinTests*)|(CodexRootExecContractTests*)|(CodexRootExecContractInvariantTests*)|(GitMinimumVersionGuardTests*)|(ChannelOutboundStorageTests*)/*",
            "c1210-child-storage-selection");
        foreach (var (conditional, skipped) in new[] { (Array.Empty<Entry>(), false), (capabilities, false), (capabilities, true) })
        {
            var portable = conditional.Length == 0 ? WindowsUnitSkipRoster.Portable : WindowsUnitSkipRoster.Portable.Concat(storagePortable).ToArray();
            var valid = ValidDocument(portable, conditional, skipped);
            Audit(valid, WindowsUnitSkipRoster.Native, portable, conditional, 0);
            void Reject(Action<XDocument> damage, string label, string vector)
            {
                var changed = new XDocument(valid);
                damage(changed);
                var failure = Should.Throw<ShouldAssertException>(() => Audit(changed, WindowsUnitSkipRoster.Native,
                    portable, conditional, 0), "c1210-negative: " + vector);
                failure.Message.ShouldContain(label, Case.Sensitive, "c1210-negative: " + vector);
            }
            XElement Host(XDocument doc) => doc.Descendants(Trx + "UnitTestResult").First();
            XElement Portable(XDocument doc) => doc.Descendants(Trx + "UnitTestResult").First(result => (string?)result.Attribute("testId") == "portable-0");
            Reject(doc => doc.Root!.Name = Trx + "Other", "c1210-trx-root", "trx-root");
            Reject(doc => doc.Root!.Name = XNamespace.None + "TestRun", "c1210-trx-root", "trx-namespace");
            Reject(doc => doc.Descendants(Trx + "UnitTest").First().Remove(), "c1210-definition", "missing-definition");
            Reject(doc => { var def = doc.Descendants(Trx + "UnitTest").First(); def.AddAfterSelf(new XElement(def)); }, "c1210-definition", "definition");
            Reject(doc => Host(doc).SetAttributeValue("testId", "unknown"), "c1210-definition", "unknown-testId");
            Reject(doc => doc.Descendants(Trx + "TestMethod").First().Remove(), "c1210-method", "method");
            Reject(doc => { var method = doc.Descendants(Trx + "TestMethod").First(); method.AddAfterSelf(new XElement(method)); }, "c1210-method", "duplicate-method");
            foreach (var attribute in new[] { "className", "name" })
            {
                Reject(doc => doc.Descendants(Trx + "TestMethod").First().SetAttributeValue(attribute, "Wrong"), "c1210-host-roster", "identity");
                Reject(doc => doc.Descendants(Trx + "TestMethod").First().SetAttributeValue(attribute, ""), "c1210-method", "empty-method");
            }
            Reject(doc => Host(doc).Remove(), "c1210-host-roster", "missing-host");
            Reject(doc => Host(doc).AddAfterSelf(new XElement(Host(doc))), "c1210-host-roster", "host-multiplicity");
            Reject(doc => Host(doc).SetAttributeValue("outcome", "Passed"), "c1210-host-roster", "host-passed");
            foreach (var reason in new[] { "", "Skipped: wrong" })
                Reject(doc => Host(doc).Descendants(Trx + "DebugTrace").Single().Value = reason, "c1210-result-reason", "result-reason");
            Reject(doc => Host(doc).Descendants(Trx + "DebugTrace").Single().Remove(), "c1210-result-reason", "missing-reason");
            Reject(doc => { var trace = Host(doc).Descendants(Trx + "DebugTrace").Single(); trace.AddAfterSelf(new XElement(trace)); }, "c1210-result-reason", "duplicate-reason");
            Reject(doc => Portable(doc).Remove(), "c1210-portable-roster", "portable");
            foreach (var outcome in new[] { "Failed", "NotExecuted" })
                Reject(doc => Portable(doc).SetAttributeValue("outcome", outcome), "c1210-portable-roster", "portable-" + outcome);
            foreach (var counter in new[] { "total", "executed", "passed", "failed", "notExecuted" })
                Reject(doc => doc.Descendants(Trx + "Counters").Single().SetAttributeValue(counter, "999"), "c1210-counters", "counters-" + counter);
            if (conditional.Length > 0)
            {
                Reject(doc => doc.Descendants(Trx + "UnitTestResult").Last().SetAttributeValue("outcome", "Failed"), "c1210-conditional-roster", "conditional");
                if (skipped) Reject(doc => doc.Descendants(Trx + "DebugTrace").Last().Value = "Skipped: wrong", "c1210-result-reason", "conditional-reason");
            }
            Should.Throw<ShouldAssertException>(() => Audit(valid, WindowsUnitSkipRoster.Native, portable,
                conditional, 1), "c1210-negative: child-exit").Message.ShouldContain("c1210-child-exit");
        }
        AssertLaunchVectors();
    }

    private static XDocument ValidDocument(Entry[] portable, Entry[] conditional, bool skipped)
    {
        var results = new List<XElement>();
        var definitions = new List<XElement>();
        foreach (var (entries, prefix, outcome) in new[] { (WindowsUnitSkipRoster.Native, "host", "NotExecuted"),
                     (portable, "portable", "Passed"), (conditional, "conditional", skipped ? "NotExecuted" : "Passed") })
        {
            var index = 0;
            foreach (var entry in entries)
            for (var row = 0; row < entry.Results; row++)
            {
                var id = prefix + "-" + index++;
                definitions.Add(new XElement(Trx + "UnitTest", new XAttribute("id", id), new XElement(Trx + "TestMethod",
                    new XAttribute("className", entry.Namespace + "." + entry.Class), new XAttribute("name", entry.Method))));
                results.Add(new XElement(Trx + "UnitTestResult", new XAttribute("testId", id), new XAttribute("outcome", outcome),
                    outcome == "NotExecuted" ? new XElement(Trx + "Output", new XElement(Trx + "DebugTrace", "Skipped: " + entry.Reason + (prefix == "host" ? " [requires:linux]" : ""))) : null));
            }
        }
        // Counters follow the roster. Native results are NotExecuted. Portable results are Passed.
        // A skipped conditional result is NotExecuted; a present conditional result is Passed.
        var nativeResults = WindowsUnitSkipRoster.Native.Sum(entry => entry.Results);
        var portableResults = portable.Sum(entry => entry.Results);
        var conditionalResults = conditional.Sum(entry => entry.Results);
        var passed = portableResults + (skipped ? 0 : conditionalResults);
        var notExecuted = nativeResults + (skipped ? conditionalResults : 0);
        var total = nativeResults + portableResults + conditionalResults;
        return new XDocument(new XElement(Trx + "TestRun", new XElement(Trx + "Results", results),
            new XElement(Trx + "TestDefinitions", definitions), new XElement(Trx + "ResultSummary", new XElement(Trx + "Counters",
                new XAttribute("total", total), new XAttribute("executed", passed), new XAttribute("passed", passed),
                new XAttribute("failed", 0), new XAttribute("notExecuted", notExecuted)))));
    }

    private sealed record LaunchSpec(bool DllExists, bool SourceVerified, Dictionary<string, string?> Environment);

    private static LaunchSpec PrepareChildLaunch(bool dllExists, bool sourceVerified, IDictionary<string, string?> inherited)
    {
        var environment = new Dictionary<string, string?>(inherited, StringComparer.OrdinalIgnoreCase);
        foreach (var key in environment.Keys.Where(key => key.StartsWith("ANTIPHON_C", StringComparison.OrdinalIgnoreCase)
                     && key.EndsWith("_WORKER", StringComparison.OrdinalIgnoreCase)
                     || key.StartsWith("C885_", StringComparison.OrdinalIgnoreCase)
                     || key.Equals("ANTIPHON_CHECKPOINT_NONCE", StringComparison.OrdinalIgnoreCase)).ToArray())
            environment.Remove(key);
        environment[ProductionRunnerGuard.BaseUrlEnvVar] = ProductionRunnerGuard.DeadRunnerBaseUrl;
        environment[ProductionRunnerGuard.CheckInterpreterEnvVar] = "false";
        return new LaunchSpec(dllExists, sourceVerified, environment);
    }

    private static void ValidateLaunch(LaunchSpec launch)
    {
        launch.DllExists.ShouldBeTrue("c1210-child-dll");
        launch.SourceVerified.ShouldBeTrue("c1210-child-source-stamp");
        launch.Environment.Keys.Any(key => key.StartsWith("ANTIPHON_C", StringComparison.OrdinalIgnoreCase)
            && key.EndsWith("_WORKER", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse("c1210-child-worker");
        launch.Environment.Keys.Any(key => key.StartsWith("C885_", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse("c1210-child-repeat");
        launch.Environment.ContainsKey("ANTIPHON_CHECKPOINT_NONCE").ShouldBeFalse("c1210-child-nonce");
        launch.Environment[ProductionRunnerGuard.BaseUrlEnvVar].ShouldBe("http://127.0.0.1:1", "c1210-child-runner");
        launch.Environment[ProductionRunnerGuard.CheckInterpreterEnvVar].ShouldBe("false", "c1210-child-interpreter");
    }

    private static void AssertLaunchVectors()
    {
        var inherited = new Dictionary<string, string?>
        {
            ["ANTIPHON_C1050_WORKER"] = "1", ["antiphon_c1210_worker"] = "1", ["C885_REPEAT"] = "5",
            ["ANTIPHON_CHECKPOINT_NONCE"] = "inherited", [ProductionRunnerGuard.BaseUrlEnvVar] = "http://127.0.0.1:17204",
            [ProductionRunnerGuard.CheckInterpreterEnvVar] = "true", ["C1210_KEEP"] = "sentinel",
        };
        var safe = PrepareChildLaunch(true, true, inherited);
        foreach (var key in new[] { "ANTIPHON_C1050_WORKER", "antiphon_c1210_worker" })
            safe.Environment.ContainsKey(key).ShouldBeFalse("c1210-negative: child-worker");
        safe.Environment.ContainsKey("C885_REPEAT").ShouldBeFalse("c1210-negative: child-repeat");
        safe.Environment.ContainsKey("ANTIPHON_CHECKPOINT_NONCE").ShouldBeFalse("c1210-negative: child-nonce");
        safe.Environment[ProductionRunnerGuard.BaseUrlEnvVar].ShouldBe("http://127.0.0.1:1", "c1210-negative: child-runner");
        safe.Environment[ProductionRunnerGuard.CheckInterpreterEnvVar].ShouldBe("false", "c1210-negative: child-interpreter");
        ValidateLaunch(safe);
        AssertSourceStampVectors();
        safe.Environment["C1210_KEEP"].ShouldBe("sentinel", "c1210-child-environment-preserved");
        foreach (var (spec, label) in new[] { (PrepareChildLaunch(false, true, inherited), "c1210-child-dll"),
                     (PrepareChildLaunch(true, false, inherited), "c1210-child-source-stamp") })
            Should.Throw<ShouldAssertException>(() => ValidateLaunch(spec), "c1210-negative: " + label).Message.ShouldContain(label);
        foreach (var (key, value, label) in new[] { ("ANTIPHON_C1210_WORKER", "1", "c1210-child-worker"),
                     ("C885_REPEAT", "5", "c1210-child-repeat"), ("ANTIPHON_CHECKPOINT_NONCE", "inherited", "c1210-child-nonce"),
                     (ProductionRunnerGuard.BaseUrlEnvVar, "http://127.0.0.1:17204", "c1210-child-runner"),
                     (ProductionRunnerGuard.CheckInterpreterEnvVar, "true", "c1210-child-interpreter") })
        {
            var changed = new Dictionary<string, string?>(safe.Environment, StringComparer.OrdinalIgnoreCase) { [key] = value };
            Should.Throw<ShouldAssertException>(() => ValidateLaunch(safe with { Environment = changed }), "c1210-negative: " + label)
                .Message.ShouldContain(label);
        }
    }

    private static void AssertSourceStampVectors()
    {
        var root = Directory.CreateTempSubdirectory("c1210-stamp-").FullName;
        try
        {
            // The build record lives in the project's standard obj/ and binds the entry assembly the build left under bin/
            // (operator, 2026-12-21: warm builds in the standard output); a project folder without a csproj names it.
            var expected = new Antiphon.Checkpoints.CheckpointBuildBinding
            {
                RepositoryRoot = root, Project = Path.Combine(root, "tests"), OutputPath = Path.Combine(root, "tests", "obj"),
                Commit = new string('a', 40), Fingerprint = "literal-clean-fingerprint", SourceState = "clean", Properties = [],
            };
            var assembly = Path.Combine(root, "tests", "bin", "Debug", "net9.0", "tests.dll");
            Directory.CreateDirectory(Path.GetDirectoryName(assembly)!);
            Directory.CreateDirectory(expected.OutputPath);
            File.WriteAllText(assembly, "built");
            expected.Check().ShouldBe("unknown", "c1210-negative: source-stamp-missing");
            Should.Throw<ShouldAssertException>(() => ValidateLaunch(PrepareChildLaunch(true, expected.Check() == "verified",
                new Dictionary<string, string?>())), "c1210-negative: source-stamp").Message.ShouldContain("c1210-child-source-stamp");
            expected.Write().ShouldBeNull("c1210-source-stamp-write");
            expected.Check().ShouldBe("verified", "c1210-source-stamp-healthy");
            File.AppendAllText(assembly, " again");
            expected.Check().ShouldBe("mismatch", "c1210-negative: source-stamp-assembly-changed");
            foreach (var (field, value) in new[] { ("version", "1"), ("repositoryRoot", "\"wrong\""), ("project", "\"wrong\""),
                         ("outputPath", "\"wrong\""), ("commit", "\"wrong\""), ("fingerprint", "\"wrong\""),
                         ("sourceState", "\"dirty\""), ("properties", "[\"UseAppHost=false\"]") })
            {
                expected.Write();
                var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(expected.PathName))!;
                json[field] = System.Text.Json.Nodes.JsonNode.Parse(value);
                File.WriteAllText(expected.PathName, json.ToJsonString());
                expected.Check().ShouldBe("mismatch", "c1210-negative: source-stamp-" + field);
                Should.Throw<ShouldAssertException>(() => ValidateLaunch(PrepareChildLaunch(true, expected.Check() == "verified",
                    new Dictionary<string, string?>())), "c1210-negative: source-stamp").Message.ShouldContain("c1210-child-source-stamp");
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Test, ParallelLimiter<ProcessSpawnLimit>]
    public async Task C1210_Windows_linux_only_outcomes_are_exact(CancellationToken cancellationToken)
    {
        WindowsUnitSkipRoster.SkipOnLinux(nameof(WindowsUnitPlatformAdmissionTests), nameof(C1210_Windows_linux_only_outcomes_are_exact));
        var assembly = typeof(WindowsUnitPlatformAdmissionTests).Assembly;
        var assemblyPath = assembly.Location;
        var psi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = DockerStackDocuments.RepoRoot,
        };
        var root = Path.Combine(DockerStackDocuments.RepoRoot, ".antiphon", "c1210-audit", Guid.NewGuid().ToString("N"));
        foreach (var argument in new[] { "exec", assemblyPath, "--treenode-filter", ChildFilter, "--report-trx", "--report-trx-filename", "raw.trx",
                     "--results-directory", root, "--output", "Detailed" }) psi.ArgumentList.Add(argument);
        string[] expected = ["exec", typeof(WindowsUnitPlatformAdmissionTests).Assembly.Location, "--treenode-filter",
            ChildFilter, "--report-trx", "--report-trx-filename", "raw.trx", "--results-directory", root, "--output", "Detailed"];
        psi.FileName.ShouldBe("dotnet", "c1210-child-host");
        psi.UseShellExecute.ShouldBeFalse("c1210-child-shell");
        psi.ArgumentList.ShouldBe(expected, Case.Sensitive, "c1210-child-arguments");
        var executable = psi.FileName;
        var argv = psi.ArgumentList.ToArray();
        executable.ShouldBe("dotnet", "c1210-receipt-host");
        argv.ShouldBe(expected, "c1210-receipt-arguments");

        var source = Antiphon.Checkpoints.SourceSnapshot.CaptureHead(DockerStackDocuments.RepoRoot);
        source.DirtyFiles.ShouldBe(0, "c1210-child-source-stamp: clean source");
        source.CaptureStatus.ShouldBe("known", "c1210-child-source-stamp");
        var binding = OuterRowBuildStamp.EnsureForBuildOutput(DockerStackDocuments.RepoRoot, source);
        var launch = PrepareChildLaunch(Path.IsPathFullyQualified(assemblyPath) && File.Exists(assemblyPath),
            binding.Check() == "verified", psi.Environment);
        ValidateLaunch(launch);
        psi.Environment.Clear();
        foreach (var pair in launch.Environment) psi.Environment[pair.Key] = pair.Value;
        Directory.CreateDirectory(root);
        var stamp = Path.Combine(root, "checkpoint-build-source.json");
        File.Copy(binding.PathName, stamp);
        var assemblyHash = Hash(assemblyPath);
        var stampHash = Hash(stamp);
        var started = DateTimeOffset.UtcNow;
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try { await process.WaitForExitAsync(deadline.Token); }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(root, "stdout.log"), await stdout, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(root, "stderr.log"), await stderr, CancellationToken.None);
            var raw = Path.Combine(root, "raw.trx");
            await File.WriteAllTextAsync(Path.Combine(root, "child.json"), JsonSerializer.Serialize(new
            {
                executable, argv, pid = process.Id, started, ended = DateTimeOffset.UtcNow,
                exit = process.ExitCode, assemblyPath, assemblySha256 = assemblyHash,
                mvid = assembly.ManifestModule.ModuleVersionId, stampSha256 = stampHash,
                rawTrxSha256 = File.Exists(raw) ? Hash(raw) : null, source.Commit,
            }), CancellationToken.None);
            Console.WriteLine("C1210 audit artifacts=" + root);
        }
        Hash(assemblyPath).ShouldBe(assemblyHash, "c1210-child-assembly");
        Hash(binding.PathName).ShouldBe(stampHash, "c1210-child-source-stamp");
        File.Exists(Path.Combine(root, "raw.trx")).ShouldBeTrue("c1210-trx-root: child receipt");
        Audit(XDocument.Load(Path.Combine(root, "raw.trx")), WindowsUnitSkipRoster.Native,
            WindowsUnitSkipRoster.Portable.Concat(WindowsUnitSkipRoster.StoragePortable).ToArray(),
            WindowsUnitSkipRoster.Conditional, process.ExitCode);
    }

    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
