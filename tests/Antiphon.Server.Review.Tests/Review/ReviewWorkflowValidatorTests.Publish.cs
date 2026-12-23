using Antiphon.Checkpoints;
using Antiphon.Server.Application.Review.Workflows;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

public partial class ReviewWorkflowValidatorTests
{
    [Test]
    public void C2110_S1_unit_Declared_publish_roles_and_input_shape_are_validated()
    {
        var graph = ReviewWorkflowYaml.LoadDefault();
        var invalid = new (string Label, object? Inputs)[]
        {
            ("scalar", "collate"),
            ("null", null),
            ("number", new object[] { "collate", 42 }),
            ("blank", new[] { "collate", "verify", " " }),
            ("duplicate", new[] { "collate", "collate", "verify" }),
            ("case", new[] { "Collate", "verify" }),
            ("self", new[] { "collate", "verify", "publish" }),
            ("unknown", new[] { "collate", "verify", "missing" }),
            ("fan-out child", new[] { "collate", "verify", "reviewer" }),
            ("wrong contract", new[] { "collate", "verify", "group" }),
            ("too many", Enumerable.Repeat("verify", 9).ToArray()),
            ("missing verify", new[] { "collate", "categorise" }),
        };

        ReviewWorkflowValidator.Validate(WithParams(graph, "inputs", new[] { "select", "verify", "categorise", "collate" }))
            .Valid.ShouldBeTrue();
        var observations = invalid.Select(arm => (arm.Label,
            Validation: ReviewWorkflowValidator.Validate(WithParams(graph, "inputs", arm.Inputs)))).ToList();
        foreach (var (label, validation) in observations)
            AssertField(validation, "invalid-input", "inputs", label);

        var alternate = graph with { Nodes = [.. graph.Nodes, graph.Node("verify")! with { Id = "verify-alternate" }] };
        var ambiguous = WithParams(alternate, "inputs", new[] { "collate", "verify", "verify-alternate" });
        AssertField(ReviewWorkflowValidator.Validate(ambiguous), "invalid-input", "inputs", "ambiguous verify");
    }

    [Test]
    public void C2110_S1_unit_Required_inputs_dominate_publish_on_admitted_paths()
    {
        var graph = WithParams(ReviewWorkflowYaml.LoadDefault(), "inputs", new[] { "collate", "verify", "categorise" });
        var defaultBypass = ChangeEdge(graph, "review", "collate", "verify");
        var labelledBypass = graph with { Edges = [.. graph.Edges, new("delta", "publish", "full", null, null, null)] };
        var overflowBypass = ChangeEdge(graph, "human-review", "merge-gate", "publish") with
        {
            Edges = ChangeEdge(graph, "human-review", "merge-gate", "publish").Edges
                .Select(e => e.From == "intake" ? e with { MaxIterations = 1, Overflow = "human-review" } : e).ToList(),
        };
        var cycleOnly = graph with
        {
            Edges = graph.Edges.Select(e => (e.From, e.To) switch
            {
                ("collate", "verify") => e with { To = "publish" },
                ("await-fixes", "intake") => e with { To = "verify" },
                _ => e,
            }).ToList(),
        };
        var optionalBypass = graph with { Edges = [.. graph.Edges, new("delta", "select", "full", null, null, null)] };
        var anotherCollate = ChangeEdge(graph, "collate", "verify", "other-collate");
        anotherCollate = anotherCollate with
        {
            Nodes = [.. anotherCollate.Nodes, graph.Node("collate")! with { Id = "other-collate" }],
            Edges = [.. anotherCollate.Edges, new("other-collate", "verify", null, null, null, null)],
        };

        ReviewWorkflowValidator.Validate(graph).Valid.ShouldBeTrue("a return to intake starts a new iteration");
        ReviewWorkflowValidator.Validate(optionalBypass).Valid.ShouldBeTrue("optional context may be bypassed");
        var cases = new[] { defaultBypass, labelledBypass, overflowBypass, cycleOnly, anotherCollate };
        foreach (var (definition, index) in cases.Select((value, index) => (value, index)))
        {
            var label = $"path case {index}";
            var structure = ReviewWorkflowValidator.ValidateStructure(definition);
            structure.Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Error).Select(d => d.Code)
                .ShouldBe(["unavailable-input"], label);
            AssertField(structure, "unavailable-input", "inputs", label);

            var admission = ReviewWorkflowValidator.Validate(definition);
            admission.Valid.ShouldBeFalse(label);
            admission.Diagnostics.Count(d => d.Code == "unavailable-input" && d.Field == "inputs"
                && d.Severity == WorkflowDiagnosticSeverity.Error && d.NodeIds.SequenceEqual(["publish"]))
                .ShouldBe(1, label);
        }
    }

    [Test]
    public void C2110_S1_unit_Publish_template_requires_one_valid_coverage_slot()
    {
        var graph = ReviewWorkflowYaml.LoadDefault();
        var invalid = new (string Label, object? Template)[]
        {
            ("zero coverage", "{{verification}}"),
            ("two coverage slots", "{{defaultBody}}\n{{findings}}"),
            ("section inline", "Findings: {{findings}}"),
            ("unknown", "{{findings}}\n{{privateBody}}"),
            ("malformed", "{{findings}}\n{{round"),
            ("unbound", "{{findings}}\n{{selectedChecks}}"),
            ("wrong type", new[] { "{{findings}}" }),
            ("oversized UTF-8", "{{findings}}\n" + new string('é', 4096)),
        };

        ReviewWorkflowValidator.Validate(WithParams(graph, "summaryTemplate", "# Round {{round}}\n\n{{findings}}"))
            .Valid.ShouldBeTrue();
        var bound = WithParams(graph, "inputs", new[] { "collate", "verify", "select" });
        ReviewWorkflowValidator.Validate(WithParams(bound, "summaryTemplate", "{{defaultBody}}\n\n{{selectedChecks}}"))
            .Valid.ShouldBeTrue();
        var observations = invalid.Select(arm => (arm.Label,
            Validation: ReviewWorkflowValidator.Validate(WithParams(graph, "summaryTemplate", arm.Template)))).ToList();
        foreach (var (label, validation) in observations)
            AssertField(validation, "invalid-summary-template", "summaryTemplate", label);
    }

    [Test]
    public void C2110_S2_unit_Publish_prompt_input_must_name_a_declared_output()
    {
        var graph = WithCompose(ReviewWorkflowYaml.LoadDefault(), new Dictionary<string, object?> { ["summary"] = "string", ["risk"] = "string" });
        foreach (var inputs in new string[][] { ["collate", "verify", "compose"], ["collate", "verify", "compose.risk"] })
        {
            var bound = WithParams(graph, "inputs", inputs);
            ReviewWorkflowValidator.Validate(bound).Diagnostics.Where(d => d.Severity == WorkflowDiagnosticSeverity.Error)
                .ShouldBeEmpty(string.Join(",", inputs));
            ReviewWorkflowValidator.Validate(WithParams(bound, "summaryTemplate", "{{defaultBody}}\n\n{{composedText}}"))
                .Valid.ShouldBeTrue("a bound Prompt makes the composedText slot available");
        }

        var unknownKey = WithParams(graph, "inputs", new[] { "collate", "verify", "compose.headline" });
        var noSummary = WithParams(WithCompose(ReviewWorkflowYaml.LoadDefault(), new Dictionary<string, object?> { ["risk"] = "string" }),
            "inputs", new[] { "collate", "verify", "compose" });
        AssertField(ReviewWorkflowValidator.Validate(unknownKey), "unknown-prompt-output", "inputs", "undeclared key");
        AssertField(ReviewWorkflowValidator.Validate(noSummary), "unknown-prompt-output", "inputs", "bare ID without a summary field");
        AssertField(ReviewWorkflowValidator.Validate(WithParams(graph, "summaryTemplate", "{{defaultBody}}\n\n{{composedText}}")),
            "invalid-summary-template", "summaryTemplate", "unbound composedText slot");
    }

    [Test]
    public void C2110_worked_example_validates_with_and_without_the_prompt_node()
    {
        // The operator guide's worked example (getting-started.md, "Writing a PR overview with a Prompt node").
        var path = Path.Combine(RepoPaths.FindRoot(AppContext.BaseDirectory),
            "docs", "features", "012-review-engine", "examples", "pr-review-with-overview.yaml");
        var example = ReviewWorkflowYaml.Parse(File.ReadAllText(path));
        var withPrompt = ReviewWorkflowValidator.Validate(example);
        withPrompt.Diagnostics.ShouldBeEmpty(string.Join("; ", withPrompt.Diagnostics.Select(d => d.Message)));
        var compose = example.Node("compose-summary").ShouldNotBeNull();
        compose.Kind.ShouldBe(Antiphon.Server.Domain.Enums.ReviewNodeKind.Prompt);
        compose.StringParam("chain").ShouldBe("completions-cheap");
        compose.StringParam("onFailure").ShouldBe("continue");
        compose.ListParam("inputs").ShouldContain("verify");
        example.Node("publish")!.ListParam("inputs").ShouldContain("compose-summary");
        example.Node("publish")!.StringParam("summaryTemplate")!.ShouldContain("{{composedText}}");

        // Remove the Prompt node, its edges, its Publish input and its slot: the legacy graph remains.
        var publish = example.Node("publish")!;
        var legacyPublish = publish with
        {
            Params = new Dictionary<string, object?>(publish.Params)
            {
                ["inputs"] = publish.ListParam("inputs").Where(id => id != "compose-summary").Cast<object?>().ToList(),
                ["summaryTemplate"] = string.Join("\n", publish.StringParam("summaryTemplate")!.Split('\n')
                    .Where(line => line.Trim() != "{{composedText}}")),
            },
        };
        var legacy = example with
        {
            Nodes = example.Nodes.Where(n => n.Id != "compose-summary").Select(n => n.Id == "publish" ? legacyPublish : n).ToList(),
            Edges = example.Edges.Where(e => e.To != "compose-summary")
                .Select(e => e.From == "compose-summary" ? e with { From = "verify" } : e).ToList(),
            Sections = example.Sections.Select(s => s with { NodeIds = s.NodeIds.Where(id => id != "compose-summary").ToList() }).ToList(),
        };
        var withoutPrompt = ReviewWorkflowValidator.Validate(legacy);
        withoutPrompt.Diagnostics.ShouldBeEmpty(string.Join("; ", withoutPrompt.Diagnostics.Select(d => d.Message)));

        // Apart from Publish's declared inputs and template, the stripped example is the embedded default. GitHub #365: the example has
        // no simple-change[lane] edge, since compose-summary reads categorise, which a lane skips; the step validates without it.
        var embedded = ReviewWorkflowYaml.LoadDefault();
        legacy.Nodes.Select(n => (n.Id, n.Kind, n.Run)).ShouldBe(embedded.Nodes.Select(n => (n.Id, n.Kind, n.Run)));
        legacy.Edges.Select(e => (e.From, e.To, e.Label, e.MaxIterations, e.Overflow))
            .ShouldBe(embedded.Edges.Where(e => !(e.From == "simple-change" && e.Label == "lane"))
                .Select(e => (e.From, e.To, e.Label, e.MaxIterations, e.Overflow)), ignoreOrder: true);
        legacy.Sections.Select(s => (s.Id, string.Join(",", s.NodeIds)))
            .ShouldBe(embedded.Sections.Select(s => (s.Id, string.Join(",", s.NodeIds))));
    }

    private static WorkflowDefinition WithCompose(WorkflowDefinition graph, Dictionary<string, object?> schema)
    {
        var prompt = new WorkflowNode("compose", Antiphon.Server.Domain.Enums.ReviewNodeKind.Prompt, null, "Writes a short overview.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["inputs"] = new List<object?> { "verify" },
                ["onFailure"] = "continue",
                ["outputSchema"] = schema,
                ["prompt"] = "Summarise {{input.verify}}.",
            });
        var edges = graph.Edges.Where(e => (e.From, e.To) != ("verify", "publish"))
            .Concat([new("verify", "compose", null, null, null, null), new("compose", "publish", null, null, null, null)]).ToList();
        return graph with { Nodes = [.. graph.Nodes, prompt], Edges = edges };
    }

    private static WorkflowDefinition WithParams(WorkflowDefinition graph, string name, object? value) => graph with
    {
        Nodes = graph.Nodes.Select(n => n.Id == "publish"
            ? n with { Params = new Dictionary<string, object?>(n.Params) { [name] = value } }
            : n).ToList(),
    };

    private static WorkflowDefinition ChangeEdge(WorkflowDefinition graph, string from, string to, string target) => graph with
    {
        Edges = graph.Edges.Select(e => (e.From, e.To) == (from, to) ? e with { To = target } : e).ToList(),
    };

    private static void AssertField(WorkflowValidation validation, string code, string field, string arm)
    {
        validation.Valid.ShouldBeFalse(arm);
        var error = validation.Diagnostics.SingleOrDefault(d => d.Code == code);
        error.ShouldNotBeNull(arm);
        error.Severity.ShouldBe(WorkflowDiagnosticSeverity.Error, arm);
        error.NodeIds.ShouldBe(["publish"], arm);
        error.Field.ShouldBe(field, arm);
    }
}
