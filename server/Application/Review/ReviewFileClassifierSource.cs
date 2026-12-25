using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2494: the file classifier for the current <c>Review:Files</c>. <see cref="ReviewFileClassifier"/> resolves through this
/// source, so every reader (all take it from the service provider per walk or per call) gets the classifier built from the settings
/// in effect. <c>Review:Files</c> is a live section: <c>IOptions&lt;ReviewFileSettings&gt;.Value</c> follows the options monitor and
/// returns the same object until the settings change, so the classifier is rebuilt only then. A change that fails its validation
/// keeps the last good settings (<c>LiveOptions</c>), and with them the last good classifier.
/// </summary>
public sealed class ReviewFileClassifierSource(IOptions<ReviewFileSettings> settings)
{
    private Built? _built;

    public ReviewFileClassifier Current
    {
        get
        {
            var value = settings.Value;
            var built = Volatile.Read(ref _built);
            if (built is not null && ReferenceEquals(built.Settings, value))
                return built.Classifier;
            built = new Built(value, new ReviewFileClassifier(value));
            Volatile.Write(ref _built, built);
            return built.Classifier;
        }
    }

    /// <summary>Registers the source and serves <see cref="ReviewFileClassifier"/> from it on every resolve.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<ReviewFileClassifierSource>();
        services.AddTransient(sp => sp.GetRequiredService<ReviewFileClassifierSource>().Current);
    }

    private sealed record Built(ReviewFileSettings Settings, ReviewFileClassifier Classifier);
}
