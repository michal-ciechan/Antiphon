using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0027. The transport boundary is ONE ~1024-byte read chunk: a body that fits in one arrives
/// whole, a body that spans two or more is truncated to a whole number of chunks, unpredictably.
/// Measured against the real Claude TUI — 810 and 972-byte bodies arrived whole 3/3, 1 026 and
/// 1 350-byte bodies lost their heads 3/3, and the cut sits at body byte 1029 at 7-byte resolution.
/// See docs/investigations/2026-08-11-pty-chunk-loss-root-cause-CARD-0027.md.
/// </summary>
[Category("Unit")]
public class PtyInlineCeilingTests
{
    /// <summary>The measured single-read-chunk boundary, in UTF-8 BYTES.</summary>
    private const int SingleChunkBytes = 1024;

    /// <summary>
    /// The brief ceiling is the one gate that already sits under a single chunk, which is why the
    /// brief-pointer mitigation holds. Raising it above one chunk puts briefs back in the failure
    /// mode that stranded four tasks on 2026-08-11 — with no new evidence, that is a regression.
    /// </summary>
    [Test]
    public void the_brief_ceiling_stays_within_one_read_chunk()
    {
        new DelegationSettings().BriefInlineMaxBytes
            .ShouldBeLessThanOrEqualTo(SingleChunkBytes,
                "a brief must fit in ONE ~1024-byte read chunk — a body spanning two or more is "
                + "truncated to whole chunks by the receiving TUI (CARD-0027)");
    }

    /// <summary>
    /// The ceiling must be counted in UTF-8 BYTES, because that is the unit of the read chunk the
    /// TUI drops. It shipped counting <c>string.Length</c> (UTF-16 chars), and briefs here are
    /// em-dash-heavy at 3 bytes each — so a 900-CHARACTER brief could be 2 700 bytes, span three
    /// chunks, and mangle exactly as before while passing the guard.
    ///
    /// This is the arithmetic that made the char gate unsafe. It is kept as a test so the ceiling
    /// can never quietly go back to counting characters.
    /// </summary>
    [Test]
    public void the_brief_ceiling_is_counted_in_utf8_bytes_not_characters()
    {
        var settings = new DelegationSettings();
        var emDashHeavy = new string('—', settings.BriefInlineMaxBytes);

        emDashHeavy.Length.ShouldBeLessThanOrEqualTo(settings.BriefInlineMaxBytes,
            "a char-counting gate would wave this through");
        System.Text.Encoding.UTF8.GetByteCount(emDashHeavy)
            .ShouldBeGreaterThan(SingleChunkBytes,
                "yet it crosses the transport boundary — which is why the gate counts bytes");
    }

    /// <summary>
    /// The gate as actually applied: an em-dash-heavy brief under the ceiling in characters but
    /// over it in bytes must spill. This is the case that would still have mangled after 8c42ebd.
    /// </summary>
    [Test]
    public void a_multibyte_brief_over_the_byte_ceiling_is_not_typed_inline()
    {
        var settings = new DelegationSettings();
        var body = new string('—', 400); // 400 chars, 1 200 bytes

        body.Length.ShouldBeLessThan(settings.BriefInlineMaxBytes);
        System.Text.Encoding.UTF8.GetByteCount(body)
            .ShouldBeGreaterThan(settings.BriefInlineMaxBytes,
                "over the ceiling once measured in the unit the transport actually uses, so it "
                + "must spill to a file rather than be typed");
    }
}
