using Antiphon.Review.Artifacts.Postgres;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Configuration;
using Antiphon.Server.Infrastructure.Review;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// CARD-2494: <c>Review:Files</c> and the <c>Review:Artifacts</c> size and retention limits apply without a restart. The classifier is
/// rebuilt when <c>Review:Files</c> changes (a change that fails its validation keeps the last good classifier); the artifact stores
/// read their limits per use and keep the storage path they started with.
/// </summary>
[Category("Unit")]
public sealed class ReviewFileAndArtifactLiveSettingsTests
{
    [Test]
    public void A_review_files_change_rebuilds_the_classifier_and_a_change_that_fails_validation_keeps_the_last_good_one()
    {
        // The database override layer, as the server adds it: a reload that fails validation is caught there, never thrown.
        var overrides = new DatabaseSettingsSource(enabled: false);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection().Add(overrides).Build();
        var services = new ServiceCollection().AddLogging();
        services.AddOptions<ReviewFileSettings>().Bind(configuration.GetSection(ReviewFileSettings.SectionName));
        services.AddSingleton<IValidateOptions<ReviewFileSettings>, ReviewFileSettingsValidator>();
        services.AddLiveOptions<ReviewFileSettings>();
        ReviewFileClassifierSource.Register(services);
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        const string path = "tools/gen/out.txt";

        provider.GetRequiredService<ReviewFileClassifier>().Classify(path).ShouldBe(ReviewFileClass.Production, "no glob matches it yet");

        const string first = "Review:Files:Classes:Generated:ExtraGlobs:0";
        const string second = "Review:Files:Classes:Generated:ExtraGlobs:1";
        overrides.Provider.Apply([new SettingOverrideRow(first, "tools/gen/**")]).ShouldBeTrue();
        provider.GetRequiredService<ReviewFileClassifier>().Classify(path).ShouldBe(ReviewFileClass.Generated,
            "the classifier is rebuilt from the changed Review:Files");
        using (var scope = provider.CreateScope())
            scope.ServiceProvider.GetRequiredService<ReviewFileClassifier>().Classify(path).ShouldBe(ReviewFileClass.Generated,
                "a walk's scope resolves the same current classifier");

        overrides.Provider.Apply([new SettingOverrideRow(first, "tools/gen/**"), new SettingOverrideRow(second, "/abs/**")]).ShouldBeTrue();
        overrides.Provider.ListenerError.ShouldNotBeNull().ShouldContain("starts with '/'");
        var kept = provider.GetRequiredService<ReviewFileClassifier>();
        kept.Classify(path).ShouldBe(ReviewFileClass.Generated, "a change that fails its validation keeps the last good classifier");
        kept.GlobsFor(ReviewFileClass.Generated).ShouldNotContain("/abs/**");

        overrides.Provider.Apply([new SettingOverrideRow(first, "tools/gen/**"), new SettingOverrideRow(second, "abs/**")]).ShouldBeTrue();
        provider.GetRequiredService<ReviewFileClassifier>().Classify("abs/x.cs").ShouldBe(ReviewFileClass.Generated,
            "the fixed change applies");
    }

    [Test]
    public async Task The_file_store_takes_its_size_and_retention_limits_live_and_keeps_its_path()
    {
        var root = Directory.CreateTempSubdirectory();
        var elsewhere = Directory.CreateTempSubdirectory();
        try
        {
            var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
            var settings = new ReviewArtifactSettings { Path = root.FullName, MaxBytes = 8192, RetentionDays = 30 };
            var store = new FileReviewArtifactStore(Options.Create(settings), clock, NullLogger<FileReviewArtifactStore>.Instance);
            var location = Location(clock);
            var ct = CancellationToken.None;
            var text = new string('x', 3000);

            await store.WriteAsync(location, 1, "input", text, ct);
            (await store.ReadAsync(location, 1, "input", ct)).ShouldBe(text);

            settings.MaxBytes = 1024;
            store.MaxBytes.ShouldBe(1024, "Review:Artifacts:MaxBytes is read per use");
            await store.WriteAsync(location, 2, "input", text, ct);
            (await store.ReadAsync(location, 2, "input", ct)).ShouldNotBeNull().ShouldEndWith("[artifact truncated]");

            clock.Advance(TimeSpan.FromDays(2));
            (await store.ListAsync(location, ct)).Count.ShouldBe(2, "within 30 days");
            settings.RetentionDays = 1;
            (await store.ListAsync(location, ct)).ShouldBeEmpty("Review:Artifacts:RetentionDays is read per use");
            (await store.ReadAsync(location, 1, "input", ct)).ShouldBeNull();

            settings.Path = elsewhere.FullName;
            await store.WriteAsync(location, 3, "input", "kept path", ct);
            Directory.EnumerateFiles(elsewhere.FullName, "*", SearchOption.AllDirectories).ShouldBeEmpty(
                "Review:Artifacts:Path stays the one the store started with");
            Directory.EnumerateFiles(root.FullName, "3-input.txt.gz", SearchOption.AllDirectories).ShouldHaveSingleItem();
        }
        finally
        {
            root.Delete(recursive: true);
            elsewhere.Delete(recursive: true);
        }
    }

    [Test]
    public void The_postgres_store_takes_its_size_limit_from_the_live_settings()
    {
        var started = new ReviewArtifactSettings { MaxBytes = 4096 };
        var live = new ReviewArtifactSettings { MaxBytes = 2048 };
        var store = new PostgresReviewArtifactStore(() => throw new InvalidOperationException("no database in this test"), started,
            TimeProvider.System, NullLogger<PostgresReviewArtifactStore>.Instance, () => live);

        store.MaxBytes.ShouldBe(2048, "the live Review:Artifacts:MaxBytes, not the one the store started with");
        live.MaxBytes = 100_000;
        store.MaxBytes.ShouldBe(100_000);
        live.MaxBytes = 10_000_000;
        store.MaxBytes.ShouldBe(256 * 1024, "the store's own row cap still applies");
    }

    private static ReviewArtifactLocation Location(TimeProvider clock) =>
        new(Guid.NewGuid(), Guid.NewGuid(), 1, clock.GetUtcNow().UtcDateTime, clock.GetUtcNow().UtcDateTime, "owner/repo", 2494,
            "review", "security");
}
