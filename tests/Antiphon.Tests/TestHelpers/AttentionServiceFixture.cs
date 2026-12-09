using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;

namespace Antiphon.Tests.Application;

internal static class AttentionServiceFixture
{
    internal static AttentionService BuildService(
        ISessionRunnerClient runner,
        int staleAfterDays = 7,
        IWorkspaceProgressProbe? workspaceProgress = null,
        TimeProvider? timeProvider = null,
        AppDbContext? db = null,
        ILogger<AttentionService>? logger = null,
        DelegationSettings? delegation = null)
    {
        var context = db ?? new AppDbContext(TestDbFixture.CreateDbContextOptions());
        return new(context, new AttentionStore(context), runner, Options.Create(new SupervisionSettings()),
                Options.Create(delegation ?? new DelegationSettings()), timeProvider ?? TimeProvider.System,
                logger ?? NullLogger<AttentionService>.Instance,
                workspaceProgress: workspaceProgress,
                cardTransitions: Options.Create(new CardWorkTransitionSettings { StaleAfterDays = staleAfterDays }));
    }
}
