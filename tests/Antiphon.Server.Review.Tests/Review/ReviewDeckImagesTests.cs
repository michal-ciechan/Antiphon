using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Application.Review.Deck;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #315: the PR body's screenshots become deck image blocks written by code: only files of the PR's own repository (relative
/// paths, blob and raw links on the code host), paired before/after by table column, alt text or the line above, read by the server
/// through the code host (PNG, JPEG, GIF, WebP only) and inlined in the download. The model never writes an address.
/// </summary>
[Category("Unit")]
public sealed class ReviewDeckImagesTests
{
    private const string Repo = "acme/widgets";
    private const string PrUrl = "https://github.example/acme/widgets/pull/7";
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private static readonly string Head = new('b', 40);

    private static readonly string Body = $"""
        Adds the new menu.

        ## Screenshots

        | Before | After |
        | --- | --- |
        | ![old list](https://github.example/acme/widgets/blob/{Sha}/docs/shots/before.png?raw=true) | <img src="https://github.example/acme/widgets/raw/feature/retry/docs/shots/after.png" alt=""> |

        Tracking pixel: ![](https://tracker.example/p.png)
        Other repo: ![x](https://github.example/acme/other/blob/main/a.png)

        **Before**
        ![](docs/shots/menu-old.png)
        """;

    [Test]
    public void C315_the_body_s_repository_images_are_kept_and_paired_by_column_and_the_line_above_and_others_are_dropped()
    {
        var images = ReviewDeckImages.Parse(Body, Repo, PrUrl, out var dropped);

        images.Select(i => (i.Id, i.Pair, i.Caption)).ShouldBe(
        [
            ("img1", "before", "old list"),
            ("img2", "after", "After"),
            ("img3", "before", "menu-old.png"),
        ]);
        images[1].Src.ShouldBe("https://github.example/acme/widgets/raw/feature/retry/docs/shots/after.png");
        dropped.ShouldBe(2, "the tracking pixel on another host and the image of another repository");
        ReviewDeckImages.Parse("no images here", Repo, PrUrl, out _).ShouldBeEmpty();
    }

    [Test]
    public void C315_an_address_maps_to_a_commit_and_path_of_the_same_repository_and_nothing_else_is_read()
    {
        ReviewDeckImages.Candidates($"https://github.example/acme/widgets/blob/{Sha}/docs/shots/before.png?raw=true", Repo, PrUrl, Head)
            .ShouldBe([(Sha, "docs/shots/before.png")]);
        ReviewDeckImages.Candidates("https://github.example/Acme/Widgets/raw/feature/retry/docs/after.png", Repo, PrUrl, Head)
            .ShouldBe([(Head, "retry/docs/after.png"), (Head, "docs/after.png"), (Head, "after.png")], "a branch name may hold slashes");
        ReviewDeckImages.Candidates("./docs/shots/menu-old.png", Repo, PrUrl, Head).ShouldBe([(Head, "docs/shots/menu-old.png")]);
        ReviewDeckImages.Candidates("https://raw.githubusercontent.com/acme/widgets/main/docs/a.png", Repo, "https://github.com/acme/widgets/pull/7", Head)
            .ShouldBe([(Head, "docs/a.png"), (Head, "a.png")]);

        ReviewDeckImages.Candidates("https://raw.githubusercontent.com/acme/widgets/main/docs/a.png", Repo, PrUrl, Head).ShouldBeEmpty("not this code host");
        ReviewDeckImages.Candidates("http://github.example/acme/widgets/blob/main/a.png", Repo, PrUrl, Head).ShouldBeEmpty("not https");
        ReviewDeckImages.Candidates("https://github.example/acme/other/blob/main/a.png", Repo, PrUrl, Head).ShouldBeEmpty("another repository");
        ReviewDeckImages.Candidates("https://tracker.example/p.png", Repo, PrUrl, Head).ShouldBeEmpty();
        ReviewDeckImages.Candidates("docs/../../secrets.png", Repo, PrUrl, Head).ShouldBeEmpty();
        ReviewDeckImages.Candidates("data:image/png;base64,AAAA", Repo, PrUrl, Head).ShouldBeEmpty();
        ReviewDeckImages.Candidates("//github.example/acme/widgets/raw/main/a.png", Repo, PrUrl, Head).ShouldBeEmpty();
        ReviewDeckImages.Candidates("https://github.example/acme/widgets/blob/main/a.png", Repo, null, Head).ShouldBeEmpty("no PR address to compare with");
    }

    [Test]
    public async Task C315_only_png_jpeg_gif_and_webp_within_the_size_cap_are_served()
    {
        ReviewDeckImages.ContentType(Png).ShouldBe("image/png");
        ReviewDeckImages.ContentType(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }).ShouldBe("image/jpeg");
        ReviewDeckImages.ContentType("GIF89a.."u8).ShouldBe("image/gif");
        ReviewDeckImages.ContentType("RIFF\0\0\0\0WEBPVP8 "u8).ShouldBe("image/webp");
        ReviewDeckImages.ContentType("<svg xmlns=\"http://www.w3.org/2000/svg\"><script/></svg>"u8).ShouldBeNull();

        var image = new DeckImageBlock("img1", "https://github.example/acme/widgets/raw/feature/retry/docs/after.png", "", "After", "after");
        var reads = new List<(string, string)>();
        var read = await ReviewDeckImages.ReadAsync(image, Repo, PrUrl, Head, (sha, path, _) =>
        {
            reads.Add((sha, path));
            return Task.FromResult<byte[]?>(path == "docs/after.png" ? Png : null);
        }, CancellationToken.None);
        read.ShouldNotBeNull().ContentType.ShouldBe("image/png");
        reads.ShouldBe([(Head, "retry/docs/after.png"), (Head, "docs/after.png")], "the first candidate that reads is used");

        var tooBig = new byte[ReviewDeckImages.MaxBytes + 1];
        Png.CopyTo(tooBig, 0);
        (await ReviewDeckImages.ReadAsync(image, Repo, PrUrl, Head, (_, _, _) => Task.FromResult<byte[]?>(tooBig), CancellationToken.None)).ShouldBeNull();
        (await ReviewDeckImages.ReadAsync(image, Repo, PrUrl, Head, (_, _, _) => Task.FromResult<byte[]?>("<svg/>"u8.ToArray()), CancellationToken.None))
            .ShouldBeNull();
    }

    [Test]
    public async Task C315_the_reviewer_deck_shows_the_screenshots_after_the_change_side_by_side_and_an_outline_can_place_them()
    {
        var draft = ReviewDeckBuilder.Prepare(Inputs(Body), ReviewFileClassifier.Default);
        draft.Images.Count.ShouldBe(3);
        draft.ImagesDropped.ShouldBe(2);
        var result = await ReviewDeckBuilder.AssembleAsync(draft, Answer, Read, CancellationToken.None);

        result.Story.Slides.Select(s => s.Kicker).Take(3).ShouldBe(["The change", ReviewDeckBuilder.ImagesKicker, "Call path"]);
        var shots = result.Story.Slides[1];
        (shots.Title, shots.Layout).ShouldBe(("Before and after", "two-even"));
        shots.Columns.Select(c => c.OfType<DeckImageBlock>().Select(i => i.Id).ToList()).ShouldBe([["img1", "img3"], ["img2"]]);
        ReviewDeckBuilder.SectionOf(shots).ShouldBeNull("code writes it");
        result.Problems.ShouldContain($"{ReviewDeckBuilder.ImagesKicker}: 2 image(s) of the PR body left out: their files are not in {Repo}.");
        ReviewDeckSchema.Validate(JsonSerializer.SerializeToElement(result.Story, ReviewWalk.Json)).ShouldBeEmpty();
        var json = JsonSerializer.Serialize(result.Story, ReviewWalk.Json);
        json.ShouldContain("\"type\":\"image\"", Case.Sensitive);

        var plain = await ReviewDeckBuilder.AssembleAsync(ReviewDeckBuilder.Prepare(Inputs("No screenshots."), ReviewFileClassifier.Default), Answer, Read,
            CancellationToken.None);
        plain.Story.Slides.ShouldNotContain(s => s.Kicker == ReviewDeckBuilder.ImagesKicker);

        var deck = new ReviewDeckPolicySettings
        {
            Outlines = new() { [ReviewDeckKinds.Reviewer] = [new() { Slide = "images" }, new() { Slide = "change", Files = false }] },
        };
        var outlined = ReviewDeckBuilder.Prepare(Inputs(Body), ReviewFileClassifier.Default, prompt: ReviewDeckPrompts.Resolve(ReviewDeckKinds.Reviewer, deck: deck));
        (await ReviewDeckBuilder.AssembleAsync(outlined, Answer, Read, CancellationToken.None)).Story.Slides.Select(s => s.Kicker)
            .ShouldBe([ReviewDeckBuilder.ImagesKicker, "The change"]);
    }

    [Test]
    public void C315_the_download_inlines_the_screenshots_as_data_uris_and_shows_the_caption_of_one_it_could_not_read()
    {
        var deck = new ReviewDeck
        {
            Title = "acme/widgets#7",
            StoryJson = """{"version":1,"pr":{"title":"t"},"slides":[{"kicker":"Screenshots","title":"t","layout":"single","columns":[[""" +
                """{"type":"image","id":"img1","src":"docs/a.png","alt":"","caption":"After","pair":"after"}]]}]}""",
            HunksJson = """{"version":1,"files":[],"hunks":[]}""",
        };
        var html = ReviewDeckHtml.Render(deck, new Dictionary<string, string> { ["img1"] = "data:image/png;base64,iVBORw0KGgo=" });

        html.ShouldContain("""<script type="application/json" id="images">{"img1":"data:image/png;base64,iVBORw0KGgo""", Case.Sensitive);
        html.ShouldContain("b.type==='image'", Case.Sensitive);
        html.ShouldContain("src.indexOf('data:image/')===0", Case.Sensitive);
        ReviewDeckHtml.Render(deck).ShouldContain("""<script type="application/json" id="images">{}</script>""", Case.Sensitive);
    }

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];

    private const string Diff = """
        diff --git a/src/Retry.cs b/src/Retry.cs
        --- a/src/Retry.cs
        +++ b/src/Retry.cs
        @@ -10,4 +10,5 @@ public sealed class RetryController
             public IActionResult Retry(string id)
             {
        -        return _retries.Run(id);
        +        var limit = overrides?.MaxAttempts ?? 3;
        +        return _retries.Run(id, limit);
             }
        """;

    private static Task<string?> Read(string path, CancellationToken ct) =>
        Task.FromResult<string?>(string.Join("\n", Enumerable.Range(1, 60).Select(i => $"line {i}")));

    private static ReviewDeckInputs Inputs(string body) => new("GitHub", Repo, 7, "New menu", new string('a', 40), Head, "dana", PrUrl, body, Diff,
        [new CodeHostChangedFile("src/Retry.cs", CodeHostFileStatus.Modified, 2, 1)], null, null, [], "S", null, null);

    private const string Answer = """
        {"summary":{"headline":"New menu","why":"Users asked","whyLabel":"documented","points":[],"risk":{"level":"low","reason":"small"}},
         "flows":[{"title":"Menu","nodes":[{"id":"api","label":"GET /menu","state":"same"}],"edges":[]}],
         "asks":[],"questions":[],"rollout":[{"text":"Ships as is","label":"inferred"}],"contracts":[]}
        """;
}
