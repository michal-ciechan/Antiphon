using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #264: database overrides of configuration keys and their history.</summary>
public partial class AppDbContext
{
    public DbSet<SettingOverride> SettingOverrides => Set<SettingOverride>();
    public DbSet<SettingOverrideRevision> SettingOverrideRevisions => Set<SettingOverrideRevision>();

    private static void ConfigureSettingsModel(ModelBuilder model)
    {
        model.Entity<SettingOverride>(e =>
        {
            e.ToTable("SettingOverrides");
            e.HasKey(o => o.Id);
            e.Property(o => o.Scope).HasMaxLength(120);
            e.Property(o => o.Key).HasMaxLength(300);
            e.Property(o => o.Value).HasMaxLength(4000);
            e.Property(o => o.UpdatedBy).HasMaxLength(200);
            e.Property(o => o.Reason).HasMaxLength(1000);
            e.HasIndex(o => new { o.Scope, o.Key }).IsUnique();
        });
        model.Entity<SettingOverrideRevision>(e =>
        {
            e.ToTable("SettingOverrideRevisions");
            e.HasKey(r => new { r.OverrideId, r.Revision });
            e.Property(r => r.Value).HasMaxLength(4000);
            e.Property(r => r.UpdatedBy).HasMaxLength(200);
            e.Property(r => r.Reason).HasMaxLength(1000);
            e.HasOne<SettingOverride>().WithMany().HasForeignKey(r => r.OverrideId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
