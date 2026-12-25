using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>GitHub #113: BYOA (bring your own agent) keys and their request audit (docs/features/014-byoa/reference.md).</summary>
public partial class AppDbContext
{
    public DbSet<ByoaKey> ByoaKeys => Set<ByoaKey>();
    public DbSet<ByoaKeyRequest> ByoaKeyRequests => Set<ByoaKeyRequest>();

    private static void ConfigureByoaModel(ModelBuilder model)
    {
        model.Entity<ByoaKey>(e =>
        {
            e.ToTable("ByoaKeys");
            e.HasKey(k => k.Id);
            e.Property(k => k.Name).IsRequired().HasMaxLength(ByoaKey.NameMaxLength);
            e.Property(k => k.Prefix).IsRequired().HasMaxLength(ByoaKey.PrefixMaxLength);
            e.Property(k => k.KeyHash).IsRequired().HasMaxLength(ByoaKey.KeyHashLength);
            e.Property(k => k.ScopesJson).IsRequired().HasColumnType("jsonb");
            e.Property(k => k.OwnerLogin).IsRequired().HasMaxLength(ByoaKey.LoginMaxLength);
            e.Property(k => k.OwnerIdentity).IsRequired().HasMaxLength(ByoaKey.LoginMaxLength);
            e.Property(k => k.OwnerDisplayName).HasMaxLength(ByoaKey.LoginMaxLength);
            e.Property(k => k.OwnerIssuer).HasMaxLength(ByoaKey.IssuerMaxLength);
            e.Property(k => k.RepositoryKeysJson).HasColumnType("jsonb");
            e.Property(k => k.CreatedAt).IsRequired();
            e.HasIndex(k => k.KeyHash).IsUnique().HasDatabaseName("IX_ByoaKeys_KeyHash");
            e.HasIndex(k => k.Prefix).HasDatabaseName("IX_ByoaKeys_Prefix");
            e.HasIndex(k => new { k.OwnerLogin, k.CreatedAt }).HasDatabaseName("IX_ByoaKeys_OwnerLogin_CreatedAt");
        });

        model.Entity<ByoaKeyRequest>(e =>
        {
            e.ToTable("ByoaKeyRequests");
            e.HasKey(r => r.Id);
            e.Property(r => r.OwnerLogin).IsRequired().HasMaxLength(ByoaKey.LoginMaxLength);
            e.Property(r => r.Method).IsRequired().HasMaxLength(ByoaKeyRequest.MethodMaxLength);
            e.Property(r => r.Path).IsRequired().HasMaxLength(ByoaKeyRequest.PathMaxLength);
            e.Property(r => r.Scope).HasMaxLength(ByoaKeyRequest.ScopeMaxLength);
            e.Property(r => r.Outcome).IsRequired().HasMaxLength(ByoaKeyRequest.OutcomeMaxLength);
            e.Property(r => r.Agent).HasMaxLength(ByoaKeyRequest.AgentMaxLength);
            e.Property(r => r.At).IsRequired();
            e.HasIndex(r => new { r.KeyId, r.At }).HasDatabaseName("IX_ByoaKeyRequests_KeyId_At");
            e.HasIndex(r => new { r.ReviewRunId, r.At })
                .HasFilter("\"ReviewRunId\" IS NOT NULL")
                .HasDatabaseName("IX_ByoaKeyRequests_ReviewRunId_At");
            e.HasOne(r => r.Key)
                .WithMany(k => k.Requests)
                .HasForeignKey(r => r.KeyId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
