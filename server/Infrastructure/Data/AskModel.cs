using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #183: asks, their recipients and threads. A configuration class rather than another AppDbContext partial (reached as
/// <c>db.Set&lt;T&gt;()</c>), as <see cref="CardGrillModel"/> is.
/// </summary>
internal static class AskModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<Ask>(e =>
        {
            e.ToTable("Asks");
            e.HasKey(a => a.Id);
            // Ids are set by the service; a recipient or thread line added to a tracked ask must be inserted, not updated.
            e.Property(a => a.Id).ValueGeneratedNever();
            e.Property(a => a.Version).IsConcurrencyToken();
            e.Property(a => a.Kind).HasMaxLength(64);
            e.Property(a => a.SubjectKind).HasMaxLength(64);
            e.Property(a => a.SubjectId).HasMaxLength(200);
            e.Property(a => a.SubjectLink).HasMaxLength(1000);
            e.Property(a => a.Title).HasMaxLength(500);
            e.Property(a => a.ActionsJson).HasColumnType("jsonb");
            e.Property(a => a.State).HasConversion<string>().HasMaxLength(16);
            e.Property(a => a.AnsweredBy).HasMaxLength(200);
            e.Property(a => a.AnswerActionId).HasMaxLength(200);
            e.Property(a => a.AnswerText).HasMaxLength(4000);
            e.Property(a => a.Escalation).HasMaxLength(200);
            e.Property(a => a.ClosedReason).HasMaxLength(1000);
            e.Property(a => a.DedupeKey).HasMaxLength(400);
            e.Property(a => a.DataJson).HasColumnType("jsonb");
            e.Property(a => a.CreatedBy).HasMaxLength(200);
            e.HasIndex(a => a.DedupeKey).IsUnique();
            e.HasIndex(a => new { a.State, a.ExpiresAt });
            e.HasIndex(a => new { a.SubjectKind, a.SubjectId });
            e.HasMany(a => a.Recipients).WithOne().HasForeignKey(r => r.AskId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(a => a.Thread).WithOne().HasForeignKey(t => t.AskId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<AskRecipient>(e =>
        {
            e.ToTable("AskRecipients");
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.Login).HasMaxLength(200);
            e.Property(r => r.Reason).HasMaxLength(500);
            e.HasIndex(r => new { r.AskId, r.Login }).IsUnique();
            e.HasIndex(r => r.Login);
        });
        model.Entity<AskThreadEntry>(e =>
        {
            e.ToTable("AskThreadEntries");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).ValueGeneratedNever();
            e.Property(t => t.Author).HasMaxLength(200);
            e.Property(t => t.Channel).HasMaxLength(32);
            e.Property(t => t.Kind).HasMaxLength(16);
            e.Property(t => t.Text).HasMaxLength(20_000);
            e.Property(t => t.ActionId).HasMaxLength(200);
            e.HasIndex(t => new { t.AskId, t.Seq }).IsUnique();
            e.HasIndex(t => t.Pending).HasFilter("\"Pending\"");
        });
    }
}
