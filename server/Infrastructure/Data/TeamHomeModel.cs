using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// GitHub #235: teams, memberships and Web Push subscriptions for the team home. A configuration class reached as
/// <c>db.Set&lt;T&gt;()</c>, as <see cref="AskModel"/> is.
/// </summary>
internal static class TeamHomeModel
{
    internal static void Configure(ModelBuilder model)
    {
        model.Entity<Team>(e =>
        {
            e.ToTable("Teams");
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).ValueGeneratedNever();
            e.Property(t => t.Key).IsRequired().HasMaxLength(200);
            e.Property(t => t.Name).IsRequired().HasMaxLength(200);
            e.Property(t => t.Organization).HasMaxLength(100);
            e.Property(t => t.ParentKey).HasMaxLength(200);
            e.Property(t => t.Source).IsRequired().HasMaxLength(16);
            e.HasIndex(t => t.Key).IsUnique();
        });
        model.Entity<TeamMembership>(e =>
        {
            e.ToTable("TeamMemberships");
            e.HasKey(m => m.Id);
            e.Property(m => m.Id).ValueGeneratedNever();
            e.Property(m => m.TeamKey).IsRequired().HasMaxLength(200);
            e.Property(m => m.Login).IsRequired().HasMaxLength(100);
            e.Property(m => m.Role).IsRequired().HasMaxLength(16);
            e.Property(m => m.Override).HasMaxLength(16);
            e.Property(m => m.OverrideBy).HasMaxLength(100);
            e.Property(m => m.OverrideReason).HasMaxLength(500);
            e.Ignore(m => m.IsEffective);
            e.HasIndex(m => new { m.TeamKey, m.Login }).IsUnique();
            e.HasIndex(m => m.Login);
        });
        model.Entity<PushSubscription>(e =>
        {
            e.ToTable("PushSubscriptions");
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.Login).IsRequired().HasMaxLength(100);
            e.Property(s => s.Endpoint).IsRequired().HasMaxLength(2000);
            e.Property(s => s.P256dh).IsRequired().HasMaxLength(200);
            e.Property(s => s.Auth).IsRequired().HasMaxLength(100);
            e.Property(s => s.UserAgent).HasMaxLength(500);
            e.HasIndex(s => s.Endpoint).IsUnique();
            e.HasIndex(s => s.Login);
        });
        model.Entity<PersonSetting>(e =>
        {
            e.ToTable("PersonSettings");
            e.HasKey(s => s.Login);
            e.Property(s => s.Login).HasMaxLength(PersonSetting.LoginMaxLength);
        });
    }
}
