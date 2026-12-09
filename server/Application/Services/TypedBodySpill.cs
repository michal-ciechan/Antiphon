using System.Text;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Origin-agnostic spill-to-file for bodies that would otherwise be typed whole into a pty
/// (CARD-0025). Delegation already has <c>FitBriefForTyping</c> / <c>FitRefinementForTyping</c> —
/// those stay; this is the helper for Channel/UI/System/spawn, which have no task id to hang a
/// brief pointer on.
///
/// <para>Under the caller-supplied byte ceiling the original is returned and no file is written.
/// Over it, the original is written to the request's absolute path and a short pointer naming
/// the cwd-relative path is what the caller types. A filesystem failure returns the original
/// so the caller keeps today's type-anyway + oversize-incident behaviour.</para>
/// </summary>
internal static class TypedBodySpill
{
    public const string PointerHeadline = "YOUR MESSAGE IS NOT IN THIS MESSAGE.";

    /// <summary>
    /// Claude Code collapses a bracketed paste above 800 UTF-16 units or above two newlines.
    /// Two is the tall-terminal bound of <c>clamp(rows - 10, 0, 2)</c>. The server does not
    /// read the live height (CARD-2133).
    /// </summary>
    internal static bool ClaudeChannelCollapses(string? marked)
    {
        var text = (marked ?? string.Empty).ReplaceLineEndings("\n");
        if (text.Length > 800)
            return true;
        var newlines = 0;
        foreach (var unit in text)
        {
            if (unit == '\n' && ++newlines > 2)
                return true;
        }
        return false;
    }

    internal static bool CarriesChannelMarker(string? body, string? channelMarker) =>
        HasChannelMarker(channelMarker) || HasChannelMarker(body);

    internal static string ClaudeChannelReference(Guid head) =>
        $"[antiphon-channel:{head:N}] {PointerHeadline} Read {InboxRelativePath(head.ToString("D"))} in full before you do anything else.";

    /// <summary>
    /// A Claude channel paste that should have been spilled could not be. Callers type nothing.
    /// </summary>
    internal sealed class ClaudeChannelSpillRefusedException : Exception
    {
        public ClaudeChannelSpillRefusedException(string message, Exception? inner = null)
            : base(message, inner)
        {
        }
    }

    private static bool HasChannelMarker(string? text) =>
        text is not null && text.Contains("[antiphon-channel:", StringComparison.Ordinal);

    public readonly record struct Request(
        string Body,
        int CeilingBytes,
        string? AbsoluteSpillPath,
        string? RelativeSpillPath = null,
        AgentKind AgentKind = AgentKind.ClaudeCode,
        string? EnvelopePrefix = null,
        string? ApiFallback = null,
        ILogger? Logger = null,
        string? ChannelMarker = null);

    public readonly record struct Result(string ToType, bool Spilled)
    {
        public static Result Inline(string body) => new(body, Spilled: false);
    }

    public static Result Fit(Request request)
    {
        var body = request.Body ?? string.Empty;
        if (Encoding.UTF8.GetByteCount(body) <= request.CeilingBytes)
            return Result.Inline(body);

        string? written = null;
        if (!string.IsNullOrWhiteSpace(request.AbsoluteSpillPath))
        {
            try
            {
                var dir = Path.GetDirectoryName(request.AbsoluteSpillPath);
                if (!string.IsNullOrWhiteSpace(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(request.AbsoluteSpillPath, body);
                written = request.AbsoluteSpillPath;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                request.Logger?.LogWarning(
                    ex, "Could not write the spill file at {Path}; typing the original body",
                    request.AbsoluteSpillPath);
            }
        }

        if (written is null)
        {
            if (!string.IsNullOrWhiteSpace(request.ApiFallback))
                return PointerResult(request, body, request.ApiFallback);
            return Result.Inline(body);
        }

        var relative = string.IsNullOrWhiteSpace(request.RelativeSpillPath)
            ? written
            : request.RelativeSpillPath;
        return PointerResult(request, body, relative);
    }

    private static Result PointerResult(Request request, string body, string where)
    {
        var pointer = BuildPointer(body, body.Length, where, request.AgentKind,
            request.EnvelopePrefix, request.ChannelMarker);
        if (request.ChannelMarker is not null && Encoding.UTF8.GetByteCount(pointer) > request.CeilingBytes)
            throw new Exceptions.ValidationException(nameof(request.Body),
                "The marked channel spill pointer exceeds this transport's single-write ceiling.");
        return new Result(pointer, Spilled: true);
    }

    /// <summary>
    /// The <c>[Telegram "Family" — Mike 14:32]</c> header on a channel-enveloped body, or null
    /// when the body is not an envelope. Used so a spilled Channel pointer still orients the
    /// agent on provider/chat/author without carrying the (oversize) text.
    /// </summary>
    public static string? TryReadChannelEnvelope(string? body)
    {
        if (body is not null) body = ChannelPromptCorrelation.WithoutOuterMarker(body);
        if (string.IsNullOrEmpty(body) || body[0] != '[')
            return null;

        var lineEnd = body.AsSpan().IndexOfAny('\r', '\n');
        var line = lineEnd < 0 ? body : body[..lineEnd];
        var close = line.IndexOf(']');
        return close > 0 ? line[..(close + 1)] : null;
    }

    public static string InboxRelativePath(string fileStem) =>
        $".antiphon/inbox/{fileStem}.md";

    public static string InboxAbsolutePath(string cwd, string fileStem) =>
        Path.Combine(cwd, ".antiphon", "inbox", fileStem + ".md");

    /// <summary>
    /// The <c>[antiphon-task:id]</c> token that opens <paramref name="body"/>, or null.
    /// A marker quoted later in the body does not ride the pointer: attribution is the
    /// opening line of the spilled prompt, which is what the queue replaced.
    /// </summary>
    internal static string? TryReadOpeningTaskMarker(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return null;
        var text = body.ReplaceLineEndings("\n").TrimStart('\n', '\r', ' ', '\t');
        if (text.Length == 0)
            return null;
        var lineEnd = text.IndexOf('\n');
        var line = lineEnd < 0 ? text : text[..lineEnd];
        var id = DelegationReportFormatter.TryReadTaskMarkerId(line);
        if (id is null)
            return null;
        var token = "[antiphon-task:" + id + "]";
        return line.TrimStart().StartsWith(token, StringComparison.Ordinal) ? token : null;
    }

    private static string BuildPointer(
        string body, int fullLength, string where, AgentKind agentKind, string? envelopePrefix, string? channelMarker)
    {
        var joins = PtyDeliveryCeilings.RequiresJoinSafeDelivery(agentKind);
        var display = joins ? $"'{where}'" : where;
        // CARD-0649. The queue replaces an over-ceiling body with this pointer. The task
        // marker is the body's opening line, so a pointer that starts at YOUR MESSAGE drops
        // it (server2 Claude 903bf8a7). Put it on the instruction line, the same place
        // CARD-0647 put it for YOUR BRIEF, and repeat it at the end so a UserPrompt that
        // begins after the heading still attributes.
        var marker = TryReadOpeningTaskMarker(body);
        var headline = marker is null ? PointerHeadline : marker + " " + PointerHeadline;

        var pointer = $"""
            {headline} It is {fullLength:N0} characters — too long to type
            into a terminal without the transport dropping part of it, so it was written out
            instead. Read it in full before you do anything else:

                {display}

            Everything you need is there. Do not start from this summary.
            """.ReplaceLineEndings("\n");

        if (marker is not null)
            pointer += "\n" + marker;

        if (!string.IsNullOrWhiteSpace(envelopePrefix))
            pointer = envelopePrefix.Trim() + "\n\n" + pointer;

        if (channelMarker is not null)
            pointer = channelMarker + " " + pointer;

        return joins ? DelegationReportFormatter.FlattenForJoiningComposer(pointer) : pointer;
    }
}
