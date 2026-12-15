using Antiphon.Server.Application.Core;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public partial class AppDbContext
{
    private static void ConfigureReviewTriggerModel(ModelBuilder model)
    {
        var repos = model.Entity<ReviewTriggerStore.RepositoryRow>().ToTable("review_repository");
        repos.HasKey(r => r.RepositoryId);
        repos.Property(r => r.Host).HasConversion<string>();
        repos.Property(r => r.Metadata).HasColumnType("jsonb");
        repos.Property(r => r.RepoFile).HasColumnType("jsonb");

        var budgets = model.Entity<ReviewTriggerStore.BudgetRow>().ToTable("review_trigger_budget");
        budgets.HasKey(r => new { r.Scope, r.Key, r.Day });

        var runScopes = model.Entity<ReviewTriggerStore.RunBudgetScopeRow>().ToTable("review_run_budget_scope");
        runScopes.HasKey(r => new { r.RunId, r.Scope, r.Key });
        runScopes.HasIndex(r => new { r.Scope, r.Key });
        runScopes.HasIndex(r => r.CreatedAt);

        var rules = model.Entity<ReviewTriggerStore.RuleRow>().ToTable("review_trigger_rule");
        rules.HasKey(r => r.Id);
        rules.HasIndex(r => new { r.ScopeKind, r.ScopeKey }).IsUnique();
        rules.Property(r => r.ScopeKind).HasConversion<string>();
        rules.Property(r => r.Settings).HasColumnType("jsonb");
        rules.Property(r => r.LockedFields).HasColumnType("jsonb");

        var history = model.Entity<ReviewTriggerStore.RevisionRow>().ToTable("review_trigger_rule_revision");
        history.HasKey(r => new { r.RuleId, r.Revision });
        history.HasOne<ReviewTriggerStore.RuleRow>().WithMany().HasForeignKey(r => r.RuleId);
        history.Property(r => r.Settings).HasColumnType("jsonb");

        var decisions = model.Entity<ReviewTriggerStore.DecisionRow>().ToTable("review_trigger_decision");
        decisions.HasKey(r => r.Id);
        decisions.HasIndex(r => new { r.RepositoryId, r.Pr, r.CreatedAt });
        decisions.HasIndex(r => r.CreatedAt);
        decisions.HasIndex(r => new { r.RepositoryId, r.Pr, r.HeadSha, r.Result }).IsUnique();
        decisions.Property(r => r.Details).HasColumnType("jsonb");

        var overrides = model.Entity<ReviewTriggerStore.OverrideRow>().ToTable("review_trigger_override");
        overrides.HasKey(r => r.Id);
        overrides.HasIndex(r => new { r.RuleScope, r.RuleKey, r.CreatedAt });
        overrides.HasIndex(r => new { r.RepositoryId, r.Pr, r.RemovedAt });
        overrides.HasIndex(r => r.UserLogin);
        overrides.Property(r => r.RuleScope).HasConversion<string>();

        var audit = model.Entity<ReviewTriggerStore.AuditDecisionRow>().ToTable("review_trigger_override_decision");
        audit.HasKey(r => r.Id);
        audit.HasIndex(r => new { r.RepositoryId, r.Pr, r.CreatedAt });
        audit.HasIndex(r => r.CreatedAt);
        audit.HasIndex(r => new { r.RepositoryId, r.Pr, r.HeadSha, r.Result, r.AuditKey }).IsUnique();
        audit.Property(r => r.Decision).HasColumnType("jsonb");

        foreach (var entity in new[] { repos.Metadata, budgets.Metadata, runScopes.Metadata, rules.Metadata, history.Metadata, decisions.Metadata, overrides.Metadata, audit.Metadata })
            foreach (var property in entity.GetProperties())
                property.SetColumnName(property.Name == nameof(ReviewTriggerStore.RepositoryRow.PrEvents7d)
                    ? "pr_events_7d" : System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
    }
}
