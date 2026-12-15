using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Review;

/// <summary>
/// CARD-2494: the file classifier for the current <c>Review:Files</c>. <see cref="ReviewFileClassifier"/> resolves through this
/// source, so every reader (all take it from the service provider per walk or per call) gets the classifier built from the settings
/// in effect. <c>Review:Files</c> is a live section: <c>IOptions&lt;ReviewFileSettings&gt;.Value</c> follows the options monitor.
/// </summary>
public sealed class ReviewFileClassifierSource(IOptions<ReviewFileSettings> settings)
{
    private ReviewFileClassifier? _built;

    public ReviewFileClassifier Current => _built ??= new ReviewFileClassifier(settings.Value);

    /// <summary>Registers the source and serves <see cref="ReviewFileClassifier"/> from it.</summary>
    public static void Register(IServiceCollection services)
    {
        services.AddSingleton<ReviewFileClassifierSource>();
        services.AddSingleton(sp => sp.GetRequiredService<ReviewFileClassifierSource>().Current);
    }
}
