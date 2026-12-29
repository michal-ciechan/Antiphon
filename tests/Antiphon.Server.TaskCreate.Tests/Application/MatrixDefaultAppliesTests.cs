using System.Data.Common;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The matrix default's stamp predicate (AgentTaskService.MatrixDefaultApplies), a pure function: the Unit half of
/// MatrixDefaultComplexityCreateTests, whose cases create tasks against a database. It was a Unit method of that Integration
/// class until 2026-12-26; the lane categories are per class (TestLaneCategoryAnalyzer).
/// </summary>
[Category("Unit")]
public sealed class MatrixDefaultAppliesTests
{
    [Test]
    [Arguments("plain", true)]
    [Arguments("Check", false)]
    [Arguments("Orchestrator", false)]
    [Arguments("agent", false)]
    [Arguments("kind", false)]
    [Arguments("level", false)]
    [Arguments("model", false)]
    [Arguments("ignore", false)]
    [Arguments("follow-up", false)]
    public void The_stamp_predicate_excludes_specialists_orchestrators_agents_explicit_asks_and_ignore_model_disabled(string variant, bool expected)
    {
        var request = new CreateAgentTaskRequest("plan", Role: AgentTaskRole.Plan);
        request = variant switch
        {
            "Check" => request with { Role = AgentTaskRole.Check },
            "Orchestrator" => request with { Kind = AgentTaskKind.Orchestrator },
            "agent" => request with { AgentId = Guid.NewGuid() },
            "kind" => request with { AgentKind = AgentKind.Codex },
            "level" => request with { ModelLevel = AgentModelLevel.High },
            "model" => request with { Model = ModelAlias.Gpt62Astra },
            "ignore" => request with { IgnoreModelDisabled = true },
            "plain" or "follow-up" => request,
            _ => throw new ArgumentOutOfRangeException(nameof(variant)),
        };
        AgentTaskService.MatrixDefaultApplies(request, variant == "follow-up").ShouldBe(expected);
    }
}
