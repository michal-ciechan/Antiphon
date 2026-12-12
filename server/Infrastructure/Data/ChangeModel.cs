using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #236: change links and fix requests, reached as <c>db.Set&lt;T&gt;()</c> (the <see cref="TeamHomeModel"/> pattern).</summary>
internal static class ChangeModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<ChangeLink>(e =>
        {
            e.ToTable("ChangeLinks");
            e.HasKey(l => l.Id);
            e.Property(l => l.Id).ValueGeneratedNever();
            e.Property(l => l.Host).HasConversion<string>().HasMaxLength(32);
            e.Property(l => l.Repo).IsRequired().HasMaxLength(300);
            e.Property(l => l.HeadRef).IsRequired().HasMaxLength(500);
            e.Property(l => l.Url).HasMaxLength(1000);
            e.Property(l => l.OwnerLogin).HasMaxLength(100);
            e.Property(l => l.Source).IsRequired().HasMaxLength(16);
            e.HasIndex(l => new { l.Repo, l.PrNumber }).IsUnique();
            e.HasIndex(l => l.AgentTaskId);
            e.HasIndex(l => l.CardId);
            e.HasIndex(l => l.OwnerLogin);
        });
        model.Entity<ChangeFix>(e =>
        {
            e.ToTable("ChangeFixes");
            e.HasKey(f => f.Id);
            e.Property(f => f.Id).ValueGeneratedNever();
            e.Property(f => f.Repo).IsRequired().HasMaxLength(300);
            e.Property(f => f.HeadSha).IsRequired().HasMaxLength(64);
            e.Property(f => f.StartedBy).IsRequired().HasMaxLength(100);
            e.Property(f => f.Reason).IsRequired().HasMaxLength(1000);
            e.Property(f => f.Mode).IsRequired().HasMaxLength(16);
            e.HasIndex(f => new { f.RunId, f.CreatedAt });
            e.HasIndex(f => f.AgentTaskId);
        });

        // GitHub #237: a change's pinned flow, its architecture reviews and plan section comments.
        model.Entity<ChangeFlow>(e =>
        {
            e.ToTable("ChangeFlows");
            e.HasKey(f => f.Id);
            e.Property(f => f.Id).ValueGeneratedNever();
            e.Property(f => f.Host).HasConversion<string>().HasMaxLength(32);
            e.Property(f => f.Repo).IsRequired().HasMaxLength(300);
            e.Property(f => f.Title).IsRequired().HasMaxLength(500);
            e.Property(f => f.Url).HasMaxLength(1000);
            e.Property(f => f.OwnerLogin).HasMaxLength(100);
            e.Property(f => f.FlowName).IsRequired().HasMaxLength(64);
            e.Property(f => f.Layer).IsRequired().HasMaxLength(16);
            e.Property(f => f.Location).IsRequired().HasMaxLength(500);
            e.Property(f => f.Revision).IsRequired().HasMaxLength(32);
            e.Property(f => f.Sha).HasMaxLength(64);
            e.Property(f => f.DefinitionJson).IsRequired();
            e.Property(f => f.Source).IsRequired().HasMaxLength(16);
            e.Property(f => f.Reason).IsRequired().HasMaxLength(1000);
            e.Property(f => f.OverrideFlow).HasMaxLength(64);
            e.Property(f => f.OverrideBy).HasMaxLength(100);
            e.Property(f => f.PrState).HasMaxLength(16);
            e.Property(f => f.CurrentStage).HasMaxLength(64);
            e.Property(f => f.CurrentState).HasMaxLength(16);
            e.Property(f => f.WaitingOn).HasMaxLength(300);
            e.HasIndex(f => new { f.Repo, f.PrNumber }).IsUnique().HasFilter("\"PrNumber\" IS NOT NULL");
            e.HasIndex(f => f.CardId).IsUnique().HasFilter("\"CardId\" IS NOT NULL AND \"PrNumber\" IS NULL");
            e.HasIndex(f => new { f.Active, f.FlowName });
            e.HasIndex(f => f.OwnerLogin);
        });
        model.Entity<ArchitectureReview>(e =>
        {
            e.ToTable("ArchitectureReviews");
            e.HasKey(a => a.Id);
            e.Property(a => a.Id).ValueGeneratedNever();
            e.Property(a => a.Repo).IsRequired().HasMaxLength(300);
            e.Property(a => a.StageId).IsRequired().HasMaxLength(64);
            e.Property(a => a.Reviewer).IsRequired().HasMaxLength(16);
            e.Property(a => a.Actor).IsRequired().HasMaxLength(100);
            e.Property(a => a.Decision).IsRequired().HasMaxLength(32);
            e.Property(a => a.Reason).IsRequired().HasMaxLength(1000);
            e.Property(a => a.Summary).HasMaxLength(4000);
            e.Property(a => a.PlanPath).HasMaxLength(500);
            e.Property(a => a.PlanRevision).HasMaxLength(64);
            e.HasIndex(a => new { a.Repo, a.PrNumber });
            e.HasIndex(a => a.CardId);
        });
        model.Entity<PlanComment>(e =>
        {
            e.ToTable("PlanComments");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.Root).IsRequired().HasMaxLength(1000);
            e.Property(c => c.File).IsRequired().HasMaxLength(500);
            e.Property(c => c.Section).IsRequired().HasMaxLength(300);
            e.Property(c => c.Revision).HasMaxLength(64);
            e.Property(c => c.Body).IsRequired().HasMaxLength(8000);
            e.Property(c => c.Author).IsRequired().HasMaxLength(100);
            e.Property(c => c.State).IsRequired().HasMaxLength(16);
            e.HasIndex(c => new { c.Root, c.File, c.CreatedAt });
        });

        // GitHub #238: screens runs, their screenshots and region comments.
        model.Entity<ScreensRun>(e =>
        {
            e.ToTable("ScreensRuns");
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).ValueGeneratedNever();
            e.Property(r => r.Host).HasConversion<string>().HasMaxLength(32);
            e.Property(r => r.Repo).IsRequired().HasMaxLength(300);
            e.Property(r => r.HeadSha).IsRequired().HasMaxLength(64);
            e.Property(r => r.BaseSha).IsRequired().HasMaxLength(64);
            e.Property(r => r.HeadRef).IsRequired().HasMaxLength(500);
            e.Property(r => r.Status).IsRequired().HasMaxLength(16);
            e.Property(r => r.Reason).HasMaxLength(1000);
            e.Property(r => r.Note).HasMaxLength(8000);
            e.Property(r => r.NoteBy).HasMaxLength(16);
            e.Property(r => r.ArtifactsPath).HasMaxLength(1000);
            e.Property(r => r.StorybookPath).HasMaxLength(300);
            e.Property(r => r.Log).HasMaxLength(8000);
            e.HasIndex(r => new { r.Repo, r.PrNumber, r.HeadSha }).IsUnique();
            e.HasIndex(r => new { r.Status, r.CreatedAt });
        });

        model.Entity<ScreenShot>(e =>
        {
            e.ToTable("ScreenShots");
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.StoryId).IsRequired().HasMaxLength(300);
            e.Property(s => s.Title).IsRequired().HasMaxLength(300);
            e.Property(s => s.Name).IsRequired().HasMaxLength(300);
            e.Property(s => s.File).HasMaxLength(500);
            e.Property(s => s.Why).HasMaxLength(500);
            e.Property(s => s.Viewport).IsRequired().HasMaxLength(40);
            e.Property(s => s.Before).HasMaxLength(500);
            e.Property(s => s.After).HasMaxLength(500);
            e.Property(s => s.Diff).HasMaxLength(500);
            e.HasIndex(s => s.RunId);
        });

        model.Entity<ScreenComment>(e =>
        {
            e.ToTable("ScreenComments");
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).ValueGeneratedNever();
            e.Property(c => c.Repo).IsRequired().HasMaxLength(300);
            e.Property(c => c.StoryId).IsRequired().HasMaxLength(300);
            e.Property(c => c.Viewport).IsRequired().HasMaxLength(40);
            e.Property(c => c.Side).IsRequired().HasMaxLength(16);
            e.Property(c => c.Body).IsRequired().HasMaxLength(4000);
            e.Property(c => c.Author).IsRequired().HasMaxLength(100);
            e.Property(c => c.State).IsRequired().HasMaxLength(16);
            e.Property(c => c.SentTo).HasMaxLength(16);
            e.HasIndex(c => new { c.Repo, c.PrNumber, c.CreatedAt });
        });
    }
}
