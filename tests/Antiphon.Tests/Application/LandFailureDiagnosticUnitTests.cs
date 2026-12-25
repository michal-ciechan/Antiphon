using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="LandFailureDiagnostic"/>'s persistence half through <see cref="LandFailurePersistence"/> (CARD-1729
/// Phase 9): the save-failure recognition and the entry summary without a database. LandFailureDiagnosticTests keeps
/// the code and redaction cases; Phase9LandFailurePersistenceTests raises real conflicts on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class LandFailureDiagnosticUnitTests
{
    [Test]
    public async Task A_concurrency_failure_with_no_land_entries_summarises_as_unknown()
    {
        await Task.CompletedTask;
        var conflict = new DbUpdateConcurrencyException("conflict", []);
        LandFailureDiagnostic.CaptureConcurrency(conflict).ShouldBe("entity=unknown");
        LandFailurePersistence.CaptureConcurrency(conflict).ShouldBe("entity=unknown");
    }

    [Test]
    public async Task Other_exceptions_have_no_summary_and_keep_their_codes()
    {
        await Task.CompletedTask;
        Exception[] others = [new DbUpdateException("save"), new IOException("io"), new InvalidOperationException("x")];
        foreach (var other in others)
        {
            LandFailureDiagnostic.CaptureConcurrency(other).ShouldBeNull();
            LandFailurePersistence.IsConcurrencyConflict(other).ShouldBeFalse();
        }
        LandFailurePersistence.IsSaveFailure(others[0]).ShouldBeTrue();
        LandFailurePersistence.IsSaveFailure(others[1]).ShouldBeFalse();
        LandFailureDiagnostic.Classify(others[0]).ShouldBe(LandFailureDiagnostic.PersistenceFailed);
        LandFailureDiagnostic.Classify(new DbUpdateConcurrencyException("c", [])).ShouldBe(LandFailureDiagnostic.ConcurrencyConflict);
    }

    [Test]
    public async Task Source_state_and_publication_outrank_the_save_failure_codes()
    {
        await Task.CompletedTask;
        LandFailureDiagnostic.Classify(new DbUpdateConcurrencyException("c", []), afterPublication: true)
            .ShouldBe(LandFailureDiagnostic.InterruptedAfterPublication);
        LandFailureDiagnostic.Classify(new LandSourceResolutionConflictException()).ShouldBe(LandFailureDiagnostic.SourceStateChanged);
    }
}
