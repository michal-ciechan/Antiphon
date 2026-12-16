using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #124: <c>Review:Trace:ViewerUrl</c>, the Trace tab's "Open in Phoenix/Langfuse" link. Unset is valid and shows no
/// link; a set value must be an absolute http(s) URL template with exactly the <c>{traceId}</c> placeholder, without user
/// information, and the startup error never repeats the value.
/// </summary>
[Category("Unit")]
public sealed class ReviewTraceViewerSettingsTests
{
    private const string Phoenix = "https://phoenix.example/projects/review/traces/{traceId}";

    [Test]
    [Arguments(null, true)]
    [Arguments("   ", true)]
    [Arguments(Phoenix, true)]
    [Arguments("http://langfuse.example:3000/project/review/traces/{traceId}?timestamp=now", true)]
    [Arguments("https://viewer.example/?trace={traceId}&again={traceId}", true)]
    [Arguments("https://phoenix.example/projects/review/traces", false)]
    [Arguments("https://phoenix.example/traces/{spanId}/{traceId}", false)]
    [Arguments("https://phoenix.example/traces/{TraceId}", false)]
    [Arguments("phoenix.example/traces/{traceId}", false)]
    [Arguments("/traces/{traceId}", false)]
    [Arguments("ftp://phoenix.example/traces/{traceId}", false)]
    [Arguments("javascript:alert('{traceId}')", false)]
    [Arguments("https://user:secret@phoenix.example/traces/{traceId}", false)]
    public void Validator_accepts_only_an_absolute_http_template_with_the_trace_id_placeholder(string? viewerUrl, bool valid)
    {
        var result = new ReviewTraceViewerSettingsValidator().Validate(null, new ReviewTraceViewerSettings { ViewerUrl = viewerUrl });

        result.Succeeded.ShouldBe(valid, result.FailureMessage);
        if (!valid)
        {
            result.FailureMessage.ShouldContain("Review:Trace:ViewerUrl");
            result.FailureMessage.ShouldNotContain("secret");
            result.FailureMessage.ShouldNotContain("phoenix.example");
        }
    }

    [Test]
    public void Default_is_no_viewer_and_valid()
    {
        var settings = new ReviewTraceViewerSettings();

        settings.NormalizedViewerUrl.ShouldBeNull();
        settings.ViewerUrlFor("abc").ShouldBeNull();
        new ReviewTraceViewerSettingsValidator().Validate(null, settings).Succeeded.ShouldBeTrue();
    }

    [Test]
    public void Template_is_trimmed_and_fills_every_placeholder_escaped()
    {
        var settings = new ReviewTraceViewerSettings { ViewerUrl = "  https://viewer.example/t/{traceId}?q={traceId}  " };

        settings.NormalizedViewerUrl.ShouldBe("https://viewer.example/t/{traceId}?q={traceId}");
        settings.ViewerUrlFor("0123456789abcdef0123456789abcdef")
            .ShouldBe("https://viewer.example/t/0123456789abcdef0123456789abcdef?q=0123456789abcdef0123456789abcdef");
        settings.ViewerUrlFor("a b/c").ShouldBe("https://viewer.example/t/a%20b%2Fc?q=a%20b%2Fc");
    }

    [Test]
    public void Section_binds_beside_propagation_and_a_bad_value_fails_options_validation()
    {
        static IOptions<ReviewTraceViewerSettings> Bind(string? viewerUrl)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Review:Trace:ViewerUrl"] = viewerUrl,
                ["Review:Trace:Propagation:Enabled"] = "true",
            }).Build();
            var services = new ServiceCollection();
            services.AddOptions<ReviewTraceViewerSettings>().Bind(configuration.GetSection(ReviewTraceViewerSettings.SectionName));
            services.AddSingleton<IValidateOptions<ReviewTraceViewerSettings>, ReviewTraceViewerSettingsValidator>();
            return services.BuildServiceProvider().GetRequiredService<IOptions<ReviewTraceViewerSettings>>();
        }

        Bind(Phoenix).Value.NormalizedViewerUrl.ShouldBe(Phoenix);
        Bind(null).Value.NormalizedViewerUrl.ShouldBeNull();
        var failure = Should.Throw<OptionsValidationException>(() => Bind("not a url {traceId}").Value);
        failure.Message.ShouldContain("Review:Trace:ViewerUrl");
    }
}
