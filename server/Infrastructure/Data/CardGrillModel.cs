using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #182: grill sessions on cards, their sends and per-person answers, agent pages, card proposals and the inbox. A
/// configuration class rather than another AppDbContext partial (reached as <c>db.Set&lt;T&gt;()</c>): every test that names
/// AppDbContext would otherwise also reference this file in the derived impact index.
/// </summary>
internal static class CardGrillModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<CardGrillSession>(e =>
        {
            e.ToTable("CardGrillSessions");
            e.HasKey(s => s.Id);
            e.Property(s => s.Topic).HasMaxLength(500);
            e.Property(s => s.StateJson).HasColumnType("jsonb");
            e.Property(s => s.Owner).HasMaxLength(200);
            e.Property(s => s.Decider).HasMaxLength(200);
            e.Property(s => s.PeopleJson).HasColumnType("jsonb");
            e.Property(s => s.ReopenedJson).HasColumnType("jsonb");
            e.Property(s => s.FiredCheckpointsJson).HasColumnType("jsonb");
            e.Property(s => s.UpstreamCommit).HasMaxLength(64);
            e.Property(s => s.CreatedBy).HasMaxLength(200);
            e.HasOne<Card>().WithMany().HasForeignKey(s => s.CardId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => new { s.CardId, s.CreatedAt });
        });
        model.Entity<CardGrillEvent>(e =>
        {
            e.ToTable("CardGrillEvents");
            e.HasKey(x => x.Id);
            e.Property(x => x.By).HasMaxLength(200);
            // text, not jsonb: the send line is kept byte for byte as the agent reads it (jsonb would reorder its keys).
            e.Property(x => x.LineJson).HasColumnType("text");
            e.HasOne<CardGrillSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SessionId, x.Seq }).IsUnique();
        });
        model.Entity<CardGrillAnswer>(e =>
        {
            e.ToTable("CardGrillAnswers");
            e.HasKey(a => a.Id);
            e.Property(a => a.QuestionId).HasMaxLength(64);
            e.Property(a => a.By).HasMaxLength(200);
            e.Property(a => a.Kind).HasMaxLength(16);
            e.Property(a => a.AnswerJson).HasColumnType("jsonb");
            e.Property(a => a.Note).HasMaxLength(4000);
            e.HasOne<CardGrillSession>().WithMany().HasForeignKey(a => a.SessionId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(a => new { a.SessionId, a.QuestionId, a.At });
        });
        model.Entity<CardAgentPage>(e =>
        {
            e.ToTable("CardAgentPages");
            e.HasKey(p => p.Id);
            e.Property(p => p.Name).HasMaxLength(100);
            e.Property(p => p.Kind).HasMaxLength(16);
            e.Property(p => p.Title).HasMaxLength(300);
            e.Property(p => p.CreatedBy).HasMaxLength(200);
            e.HasOne<Card>().WithMany().HasForeignKey(p => p.CardId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => new { p.CardId, p.Name, p.Version }).IsUnique();
            e.HasIndex(p => p.SessionId);
        });
        model.Entity<CardChangeProposal>(e =>
        {
            e.ToTable("CardChangeProposals");
            e.HasKey(p => p.Id);
            e.Property(p => p.Status).HasMaxLength(16);
            e.Property(p => p.Checkpoint).HasMaxLength(16);
            e.Property(p => p.ProposedTitle).HasMaxLength(500);
            e.Property(p => p.Reason).HasMaxLength(4000);
            e.Property(p => p.ProposedBy).HasMaxLength(200);
            e.Property(p => p.ResolvedBy).HasMaxLength(200);
            e.Property(p => p.ResolutionNote).HasMaxLength(4000);
            e.HasOne<Card>().WithMany().HasForeignKey(p => p.CardId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => new { p.CardId, p.CreatedAt });
        });
        model.Entity<InboxItem>(e =>
        {
            e.ToTable("InboxItems");
            e.HasKey(i => i.Id);
            e.Property(i => i.Recipient).HasMaxLength(200);
            e.Property(i => i.Kind).HasMaxLength(64);
            e.Property(i => i.Title).HasMaxLength(500);
            e.Property(i => i.Body).HasMaxLength(4000);
            e.Property(i => i.Link).HasMaxLength(1000);
            e.HasIndex(i => new { i.Recipient, i.CreatedAt });
        });
    }
}
