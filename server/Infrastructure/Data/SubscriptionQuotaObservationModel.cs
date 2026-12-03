using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

internal static class SubscriptionQuotaObservationModel
{
    internal static void ConfigureSubscriptionQuotaObservations(this ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SubscriptionQuotaObservation>(entity =>
        {
            entity.ToTable("SubscriptionQuotaObservations");
            entity.HasKey(s => new { s.BindingId, s.Generation, s.SlotAt })
                .HasName(SubscriptionQuotaObservationStore.PrimaryKey);
            entity.HasIndex(s => s.SlotAt);
            entity.Property(s => s.Bucket).HasMaxLength(16);
        });
    }
}
