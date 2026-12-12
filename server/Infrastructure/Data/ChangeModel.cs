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
    }
}
