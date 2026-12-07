using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Core;

/// <summary>One vendored upstream file and its pinned hashes.</summary>
public sealed record GrillPinFile(string Name, string Sha256, string Blob, string Role);

/// <summary>The pin: where grill-with-ui comes from, the commit, and the hash of every vendored file.</summary>
public sealed record GrillPin(string Source, string Repo, string Ref, string Commit, IReadOnlyList<GrillPinFile> Files);

/// <summary>
/// GitHub #182: the grill-with-ui skill as Antiphon carries it. The upstream files are vendored byte-identical under
/// <c>server/ThirdParty/grill-with-ui</c> from the commit in its <c>pin.json</c>, embedded in this assembly, and never edited:
/// every Antiphon difference (hosting, storage, delivery, people, card updates) lives in the adapter. This class reads the
/// vendored files, knows upstream's state keys and send actions (so a newer page's additions are recognised as new, carried
/// through and queued, never dropped or refused) and serves the unmodified page under an Antiphon path.
/// </summary>
public static class GrillUpstream
{
    public const string ResourcePrefix = "Antiphon.Grill.";

    public const string SourceName = "grill-with-ui";

    /// <summary>The send actions the pinned page emits (SKILL.md "Send lines"). Any other type is a newer page's: queued and forwarded.</summary>
    public static readonly IReadOnlyList<string> SendActions = ["answer", "thread", "defer", "reopen", "explore", "visualize", "visual-feedback", "finish"];

    /// <summary>The top-level state.json keys the pinned SKILL.md documents. Any other key is carried through as is.</summary>
    public static readonly IReadOnlyList<string> StateKeys =
        ["topic", "intent", "doc", "project", "created", "agent", "note", "finished", "visual", "terms", "axes", "questions"];

    /// <summary>Antiphon's additive keys (never upstream's): Antiphon writes or reads them on top of upstream's schema.</summary>
    public static readonly IReadOnlyList<string> AdditiveKeys = ["checkpoints", "antiphon", "showIf", "skipIf", "removed", "kind", "preview", "by", "recorded"];

    /// <summary>The paths the page fetches root-absolute (page.html); the adapter maps each under the session's page base.</summary>
    public static readonly IReadOnlyList<string> PagePaths = ["/state", "/listener", "/send", "/theme", "/visual"];

    private static readonly Lazy<GrillPin> LazyPin = new(() => ParsePin(ReadText("pin.json")));

    public static GrillPin Pin => LazyPin.Value;

    /// <summary>The bytes of one vendored file, exactly as pinned.</summary>
    public static byte[] Read(string file)
    {
        using var stream = typeof(GrillUpstream).Assembly.GetManifestResourceStream(ResourcePrefix + file)
            ?? throw new InvalidOperationException($"grill-with-ui file {file} is not embedded (server/ThirdParty/grill-with-ui).");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    public static string ReadText(string file) => Encoding.UTF8.GetString(Read(file));

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static GrillPin ParsePin(string json)
    {
        var node = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("pin.json is not an object.");
        string Text(JsonNode? n, string key) => GrillPatch.Str(n?[key]) ?? throw new InvalidOperationException($"pin.json has no {key}.");
        var files = (node["files"] as JsonObject ?? new JsonObject())
            .Select(f => new GrillPinFile(f.Key, Text(f.Value, "sha256"), GrillPatch.Str(f.Value?["blob"]) ?? "", GrillPatch.Str(f.Value?["role"]) ?? "reference"))
            .ToList();
        return new GrillPin(Text(node, "source"), Text(node, "repo"), Text(node, "ref"), Text(node, "commit"), files);
    }

    /// <summary>
    /// What an upstream path is, for a pin bump's report: <c>page</c> (the page and its markdown), <c>skill</c> (the interview
    /// method and the visual brief), <c>schema</c> (server.mjs: the patch rules, the state and event schema), <c>tests</c>,
    /// <c>docs</c> or <c>other</c>.
    /// </summary>
    public static string Classify(string path) => path switch
    {
        "page.html" or "markdown.mjs" => "page",
        "SKILL.md" or "visual-brief.md" => "skill",
        "server.mjs" => "schema",
        "README.md" or "LICENSE" => "docs",
        _ when path.StartsWith("test/", StringComparison.Ordinal) => "tests",
        _ when path.StartsWith("docs/", StringComparison.Ordinal) || path.StartsWith("design/", StringComparison.Ordinal) => "docs",
        _ => "other",
    };

    /// <summary>
    /// The vendored page, unmodified, served under <paramref name="pageBase"/> (for example
    /// <c>/api/cards/{card}/grill/{session}/page</c>). page.html fetches root-absolute paths (<c>/state</c>, <c>/listener</c>,
    /// <c>/send</c>, <c>/theme</c>) and points its visual iframe at <c>/visual</c>; the adapter leaves the file alone and puts
    /// one small script before the page's own scripts (right after <c>&lt;head&gt;</c>) that maps exactly those paths under the
    /// base: it wraps <c>fetch</c> and the iframe's <c>src</c> attribute. Like upstream's server, it fills in the theme.
    /// </summary>
    public static string RenderPage(string pageBase, string theme)
    {
        var page = ReadText("page.html").Replace("__GRILL_THEME__", theme, StringComparison.Ordinal);
        var script = "<script>/* Antiphon grill adapter (GitHub #182): page.html is upstream's, unmodified; this maps its root-absolute paths. */"
            + "(function(){var base=" + JsString(pageBase.TrimEnd('/')) + ";var paths=" + JsonSerializer.Serialize(PagePaths) + ";"
            + "function map(u){if(typeof u!==\"string\")return u;for(var i=0;i<paths.length;i++){var p=paths[i];"
            + "if(u===p||u.indexOf(p+\"?\")===0)return base+u;}return u;}"
            + "var f=window.fetch.bind(window);window.fetch=function(i,o){return f(typeof i===\"string\"?map(i):i,o);};"
            + "var sa=Element.prototype.setAttribute;Element.prototype.setAttribute=function(n,v){"
            + "if(this.tagName===\"IFRAME\"&&String(n).toLowerCase()===\"src\")v=map(String(v));return sa.call(this,n,v);};})();</script>";
        var head = page.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        return head < 0 ? script + page : page.Insert(head + "<head>".Length, "\n" + script);
    }

    private static string JsString(string s) =>
        JsonSerializer.Serialize(s, new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default });
}

/// <summary>
/// GitHub #182: what a SKILL.md documents beyond the pinned one, for a pin bump's compatibility report: send action types in
/// its "Send lines" block and top-level keys in its state.json block that Antiphon does not know yet. They need no code
/// change (unknown keys are carried through, unknown actions queued and forwarded); the report only shows them.
/// </summary>
public static partial class GrillUpstreamDocs
{
    public static (IReadOnlyList<string> Actions, IReadOnlyList<string> Keys) Documented(string skill)
    {
        var actions = ActionPattern().Matches(Block(skill, "Send lines")).Select(m => m.Groups[1].Value)
            .Where(a => a != "send" && !GrillUpstream.SendActions.Contains(a)).Distinct().Order(StringComparer.Ordinal).ToList();
        var keys = KeyPattern().Matches(Block(skill, "## state.json")).Select(m => m.Groups[1].Value)
            .Where(k => !GrillUpstream.StateKeys.Contains(k)).Distinct().Order(StringComparer.Ordinal).ToList();
        return (actions, keys);
    }

    // The first fenced block after the heading or label.
    private static string Block(string text, string marker)
    {
        var at = text.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return "";
        var open = text.IndexOf("```", at, StringComparison.Ordinal);
        if (open < 0)
            return "";
        var close = text.IndexOf("```", open + 3, StringComparison.Ordinal);
        return close < 0 ? text[open..] : text[open..close];
    }

    [GeneratedRegex("\"type\":\\s*\"([a-z][a-z-]*)\"")]
    private static partial Regex ActionPattern();

    [GeneratedRegex("^  \"([A-Za-z_]+)\":", RegexOptions.Multiline)]
    private static partial Regex KeyPattern();
}
