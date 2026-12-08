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
            e.HasIndex(a => new { a.State, a.NextDueAt });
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

        // GitHub #183 phase 2: chat identity links, one-time link codes, deliveries (edit in place) and inbound receipts (dedupe).
        model.Entity<ChatIdentityLink>(e =>
        {
            e.ToTable("ChatIdentityLinks");
            e.HasKey(l => l.Id);
            e.Property(l => l.Id).ValueGeneratedNever();
            e.Property(l => l.Provider).HasMaxLength(32);
            e.Property(l => l.Workspace).HasMaxLength(200);
            e.Property(l => l.ProviderUserId).HasMaxLength(200);
            e.Property(l => l.DisplayName).HasMaxLength(200);
            e.Property(l => l.Login).HasMaxLength(200);
            e.Property(l => l.ConversationId).HasMaxLength(200);
            e.Property(l => l.ReplyHandle).HasMaxLength(400);
            e.Property(l => l.GatewayId).HasMaxLength(100);
            e.Property(l => l.RevokedBy).HasMaxLength(200);
            e.HasIndex(l => new { l.Provider, l.Workspace, l.ProviderUserId }).IsUnique().HasFilter("\"RevokedAt\" IS NULL");
            e.HasIndex(l => l.Login);
        });
        model.Entity<ChatLinkCode>(e =>
        {
            e.ToTable("ChatLinkCodes");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.CodeHash).HasMaxLength(64);
            e.Property(c => c.Login).HasMaxLength(200);
            e.HasIndex(c => c.CodeHash).IsUnique();
        });
        model.Entity<AskDelivery>(e =>
        {
            e.ToTable("AskDeliveries");
            e.HasKey(d => d.Id);
            e.Property(d => d.Id).ValueGeneratedNever();
            e.Property(d => d.Login).HasMaxLength(200);
            e.Property(d => d.Provider).HasMaxLength(32);
            e.Property(d => d.ConversationId).HasMaxLength(200);
            e.Property(d => d.ReplyHandle).HasMaxLength(400);
            e.Property(d => d.ChannelMessageId).HasMaxLength(200);
            e.Property(d => d.SentHash).HasMaxLength(64);
            e.HasOne<Ask>().WithMany().HasForeignKey(d => d.AskId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(d => new { d.AskId, d.Provider, d.ConversationId }).IsUnique();
            e.HasIndex(d => new { d.Provider, d.ConversationId, d.ChannelMessageId });
        });
        model.Entity<AskInboundReceipt>(e =>
        {
            e.ToTable("AskInboundReceipts");
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.Provider).HasMaxLength(32);
            e.Property(r => r.ConversationId).HasMaxLength(200);
            e.Property(r => r.ProviderMessageId).HasMaxLength(200);
            e.Property(r => r.GatewayId).HasMaxLength(100);
            e.Property(r => r.ProviderUserId).HasMaxLength(200);
            e.Property(r => r.Outcome).HasMaxLength(64);
            e.HasIndex(r => new { r.Provider, r.ConversationId, r.ProviderMessageId }).IsUnique();
        });

        // GitHub #183 phase 3: per-person ask preferences (the opt-out of findings sent to PR authors). Logins are stored lower-case.
        model.Entity<AskPreference>(e =>
        {
            e.ToTable("AskPreferences");
            e.HasKey(p => p.Login);
            e.Property(p => p.Login).HasMaxLength(200);
            // Phase 4: quiet hours and digests.
            e.Property(p => p.QuietHours).HasMaxLength(32);
            e.Property(p => p.TimeZone).HasMaxLength(100);
            // The grill's Q5: per-author delivery, cap and minimum severity for findings.
            e.Property(p => p.FindingDelivery).HasMaxLength(16);
            e.Property(p => p.FindingMinSeverity).HasConversion<string>().HasMaxLength(16);
        });
    }
}
