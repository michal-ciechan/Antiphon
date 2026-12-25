using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #182, Wanted 7: the agent UI surface. An agent hands back a page as a question schema (JSON), markdown or HTML;
/// Antiphon hosts it on the card behind sign-in, versioned. The content is served on its own route with
/// <see cref="ContentSecurityPolicy"/> (upstream's <c>sandbox allow-scripts</c>, plus no network, no forms and no base), so it
/// runs in an opaque origin with no access to the viewer's session, cookies or Antiphon's API. The host page frames it in a
/// sandboxed iframe and relays exactly three bridge messages (answer, thread post, request more info) to the bridge route.
/// </summary>
public static partial class AgentPageRenderer
{
    public const string KindSchema = "schema";
    public const string KindMarkdown = "markdown";
    public const string KindHtml = "html";

    public static readonly IReadOnlyList<string> Kinds = [KindSchema, KindMarkdown, KindHtml];

    /// <summary>The bridge's message types: submit an answer, post to a thread, request more information.</summary>
    public static readonly IReadOnlyList<string> BridgeTypes = ["answer", "thread", "info"];

    /// <summary>
    /// Upstream's sandbox (no same origin: an opaque origin, no cookies, no storage of Antiphon's), and a strict policy on top:
    /// inline script and style only (plus the Mermaid CDN upstream's visual brief allows), no fetch/XHR/WebSocket, no form posts.
    /// </summary>
    public const string ContentSecurityPolicy =
        "sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline' https://cdn.jsdelivr.net; style-src 'unsafe-inline'; "
        + "img-src data: blob:; font-src data:; connect-src 'none'; form-action 'none'; base-uri 'none'";

    /// <summary>The longest page Antiphon hosts.</summary>
    public const int MaxContentLength = 1_000_000;

    private const string BridgeClient =
        "<script>/* Antiphon agent page bridge (GitHub #182): the only way out of this sandbox. */"
        + "window.antiphon={send:function(m){parent.postMessage(Object.assign({antiphonBridge:1},m),\"*\");},"
        + "answer:function(q,a){this.send({type:\"answer\",question:q,answer:a});},"
        + "thread:function(q,t){this.send({type:\"thread\",question:q,text:t});},"
        + "requestInfo:function(t,q){this.send({type:\"info\",question:q||null,text:t});}};"
        + "window.addEventListener(\"message\",function(e){var d=e.data;if(d&&d.antiphonBridgeReply){var s=document.getElementById(\"antiphon-status\");"
        + "if(s)s.textContent=d.ok?\"Sent.\":(\"Not sent: \"+(d.error||\"error\"));}});</script>";

    /// <summary>Checks a page before it is stored; null when it is fine, else why not.</summary>
    public static string? Problem(string kind, string content)
    {
        if (!Kinds.Contains(kind))
            return $"kind must be one of {string.Join("|", Kinds)}";
        if (string.IsNullOrEmpty(content))
            return "content must not be empty";
        if (content.Length > MaxContentLength)
            return $"content is {content.Length} characters; the limit is {MaxContentLength}";
        if (kind != KindSchema)
            return null;
        try
        {
            if (JsonNode.Parse(content) is not JsonObject schema || schema["questions"] is not JsonArray questions)
                return "a schema page is {\"title\",\"questions\":[{\"id\",\"title\",\"kind\",\"options\":[{\"k\",\"text\"}]}]}";
            foreach (var q in questions)
            {
                if (q is not JsonObject o || GrillPatch.Str(o["id"]) is not { Length: > 0 } || GrillPatch.Str(o["title"]) is null)
                    return "every schema question needs a string id and title";
                if (GrillPatch.Str(o["kind"]) is { } k && k is not ("single" or "multi" or "text" or "ranking" or "other"))
                    return $"question {GrillPatch.Str(o["id"])}: kind must be single|multi|text|ranking|other";
            }
        }
        catch (JsonException e)
        {
            return "a schema page must be JSON: " + e.Message;
        }

        return null;
    }

    /// <summary>The sandboxed document for one page version: the agent's HTML as is, or markdown / a schema rendered to HTML, with the bridge client.</summary>
    public static string Content(string kind, string content, string? title)
    {
        if (kind == KindHtml)
        {
            var head = content.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
            return head >= 0 ? content.Insert(head + "<head>".Length, BridgeClient) : BridgeClient + content;
        }

        var body = kind == KindMarkdown ? Markdown(content) : Schema(content);
        return "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + E(title ?? "Agent page") + "</title>" + BridgeClient
            + "<style>body{font:14px/1.5 system-ui,sans-serif;margin:16px;max-width:860px;color:#1f1c18}"
            + "fieldset{border:1px solid #ddd;border-radius:8px;margin:12px 0;padding:10px}legend{font-weight:600}"
            + "pre{background:#f4f2ee;padding:8px;overflow:auto}.rec{color:#3d6b4a}.explain{color:#625b51;font-size:12px}"
            + "button{margin-top:6px}</style></head><body>" + body + "<p id=\"antiphon-status\"></p></body></html>";
    }

    /// <summary>The host page: the sandboxed frame and the relay to the bridge route (same origin, so it carries the viewer's sign-in).</summary>
    public static string Host(string title, int version, string contentUrl, string bridgeUrl, IReadOnlyList<int> versions)
    {
        var options = string.Join("", versions.OrderByDescending(v => v)
            .Select(v => $"<option value=\"{v}\"{(v == version ? " selected" : "")}>v{v}</option>"));
        return "<!doctype html><html><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">"
            + "<title>" + E(title) + "</title><style>body{margin:0;font:14px system-ui,sans-serif}header{display:flex;gap:12px;align-items:center;"
            + "padding:8px 16px;border-bottom:1px solid #ddd}iframe{border:0;width:100%;height:calc(100vh - 48px)}</style></head><body>"
            + "<header><strong>" + E(title) + "</strong><select id=\"v\" aria-label=\"Version\">" + options + "</select>"
            + "<span style=\"color:#777\">Agent-provided page, sandboxed: it reaches Antiphon only through answer, thread and request-info.</span></header>"
            + "<iframe id=\"frame\" sandbox=\"allow-scripts\" src=\"" + E(contentUrl) + "\"></iframe><script>"
            + "var frame=document.getElementById(\"frame\");var bridge=" + J(bridgeUrl) + ";var version=" + version + ";"
            + "document.getElementById(\"v\").onchange=function(e){location.search=\"?v=\"+e.target.value;};"
            + "var types=" + JsonSerializer.Serialize(BridgeTypes) + ";"
            + "window.addEventListener(\"message\",function(e){if(e.source!==frame.contentWindow)return;var d=e.data;"
            + "if(!d||d.antiphonBridge!==1||types.indexOf(d.type)<0)return;"
            + "var body={type:d.type,version:version,question:typeof d.question===\"string\"?d.question:null,"
            + "text:typeof d.text===\"string\"?d.text:null,answer:d.answer&&typeof d.answer===\"object\"?d.answer:null};"
            + "fetch(bridge,{method:\"POST\",headers:{\"content-type\":\"application/json\"},body:JSON.stringify(body)})"
            + ".then(function(r){return r.json().catch(function(){return {};}).then(function(j){return {ok:r.ok,error:j.error||j.title};});})"
            + ".catch(function(){return {ok:false,error:\"network\"};})"
            + ".then(function(res){frame.contentWindow.postMessage({antiphonBridgeReply:1,ok:res.ok,error:res.error||null},\"*\");});});"
            + "</script></body></html>";
    }

    // ---- schema pages: the question kinds of Wanted 2 ----

    private static string Schema(string content)
    {
        var schema = (JsonObject)JsonNode.Parse(content)!;
        var html = new StringBuilder();
        html.Append("<h1>").Append(E(GrillPatch.Str(schema["title"]) ?? "Questions")).Append("</h1>");
        if (GrillPatch.Str(schema["intro"]) is { } intro)
            html.Append(Markdown(intro));
        foreach (var q in ((JsonArray)schema["questions"]!).OfType<JsonObject>())
        {
            var id = GrillPatch.Str(q["id"])!;
            var kind = GrillPatch.Str(q["kind"]) ?? (q["multi"] is JsonValue m && m.TryGetValue<bool>(out var multi) && multi ? "multi" : "single");
            var options = (q["options"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            var rec = q["rec"] as JsonObject;
            html.Append("<fieldset data-q=\"").Append(E(id)).Append("\" data-kind=\"").Append(E(kind)).Append("\"><legend>")
                .Append(E(GrillPatch.Str(q["title"]) ?? id)).Append("</legend>");
            if (GrillPatch.Str(q["body"]) is { } body)
                html.Append(Markdown(body));
            if (q["preview"] is JsonObject preview && GrillPatch.Str(preview["code"]) is { } code)
                html.Append("<pre><code>").Append(E(code)).Append("</code></pre>");
            IReadOnlyList<string> recKeys = rec is null ? [] : GrillBranching.Keys(new JsonObject { ["kind"] = "accept" }, q);
            foreach (var o in options)
            {
                var k = GrillPatch.Str(o["k"]) ?? "";
                var type = kind == "multi" ? "checkbox" : "radio";
                if (kind == "ranking")
                    html.Append("<div><input type=\"number\" min=\"1\" max=\"").Append(options.Count).Append("\" style=\"width:3em\" data-k=\"").Append(E(k)).Append("\"> ");
                else if (kind != "text")
                    html.Append("<div><label><input type=\"").Append(type).Append("\" name=\"").Append(E(id)).Append("\" value=\"").Append(E(k)).Append("\"> ");
                else
                    html.Append("<div>");
                html.Append("<b>").Append(E(k)).Append("</b> ").Append(E(GrillPatch.Str(o["text"]) ?? ""));
                if (recKeys.Contains(k))
                    html.Append(" <span class=\"rec\">(recommended)</span>");
                if (kind != "ranking" && kind != "text")
                    html.Append("</label>");
                if (GrillPatch.Str(o["explain"]) is { } explain)
                    html.Append("<div class=\"explain\">").Append(E(explain)).Append("</div>");
                html.Append("</div>");
            }

            if (rec is not null && GrillPatch.Str(rec["why"]) is { } why)
                html.Append("<p class=\"rec\">Why: ").Append(E(why)).Append("</p>");
            if (kind is "text" or "other" || options.Count == 0)
                html.Append("<div><input type=\"text\" data-other=\"1\" placeholder=\"").Append(kind == "other" ? "Other: say what" : "Your answer").Append("\" style=\"width:100%\"></div>");
            html.Append("<button type=\"button\" data-submit=\"").Append(E(id)).Append("\">Submit answer</button>")
                .Append("<div><input type=\"text\" data-note=\"1\" placeholder=\"Ask the agent, or say something to the others\" style=\"width:70%\"> ")
                .Append("<button type=\"button\" data-ask=\"1\">Ask the agent</button> <button type=\"button\" data-post=\"1\">Post to thread</button></div></fieldset>");
        }

        html.Append("<script>document.addEventListener(\"click\",function(e){var b=e.target;if(!(b instanceof HTMLButtonElement))return;")
            .Append("var fs=b.closest(\"fieldset\");if(!fs)return;var q=fs.getAttribute(\"data-q\");var kind=fs.getAttribute(\"data-kind\");")
            .Append("var note=fs.querySelector(\"[data-note]\");var said=note&&note.value.trim();")
            .Append("if(b.hasAttribute(\"data-ask\")){if(said){antiphon.requestInfo(said,q);note.value=\"\";}return;}")
            .Append("if(b.hasAttribute(\"data-post\")){if(said){antiphon.thread(q,said);note.value=\"\";}return;}")
            .Append("var other=fs.querySelector(\"[data-other]\");var text=other&&other.value.trim();")
            .Append("if(kind===\"ranking\"){var r=[].slice.call(fs.querySelectorAll(\"[data-k]\")).filter(function(i){return i.value;})")
            .Append(".sort(function(a,b){return Number(a.value)-Number(b.value);}).map(function(i){return i.getAttribute(\"data-k\");});")
            .Append("if(r.length)antiphon.answer(q,{kind:\"ranking\",ranking:r});return;}")
            .Append("var picked=[].slice.call(fs.querySelectorAll(\"input:checked\")).map(function(i){return i.value;});")
            .Append("if(text&&!picked.length){antiphon.answer(q,{kind:\"text\",text:text});return;}")
            .Append("if(kind===\"multi\"&&picked.length){antiphon.answer(q,{kind:\"option\",options:picked});return;}")
            .Append("if(picked.length)antiphon.answer(q,{kind:\"option\",option:picked[0],text:text||undefined});});</script>");
        return html.ToString();
    }

    // ---- markdown: headings, paragraphs, lists, fenced code and inline emphasis/code/links (escaped first) ----

    public static string Markdown(string text)
    {
        var html = new StringBuilder();
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var inCode = false;
        var inList = false;
        var paragraph = new List<string>();
        void FlushParagraph()
        {
            if (paragraph.Count > 0)
                html.Append("<p>").Append(Inline(string.Join(" ", paragraph))).Append("</p>");
            paragraph.Clear();
        }

        void CloseList()
        {
            if (inList)
                html.Append("</ul>");
            inList = false;
        }

        foreach (var raw in lines)
        {
            if (raw.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                CloseList();
                html.Append(inCode ? "</code></pre>" : "<pre><code>");
                inCode = !inCode;
                continue;
            }

            if (inCode)
            {
                html.Append(E(raw)).Append('\n');
                continue;
            }

            var heading = HeadingPattern().Match(raw);
            if (heading.Success)
            {
                FlushParagraph();
                CloseList();
                var level = heading.Groups[1].Value.Length;
                html.Append($"<h{level}>").Append(Inline(heading.Groups[2].Value)).Append($"</h{level}>");
                continue;
            }

            var item = ItemPattern().Match(raw);
            if (item.Success)
            {
                FlushParagraph();
                if (!inList)
                    html.Append("<ul>");
                inList = true;
                html.Append("<li>").Append(Inline(item.Groups[1].Value)).Append("</li>");
                continue;
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                FlushParagraph();
                CloseList();
                continue;
            }

            CloseList();
            paragraph.Add(raw.Trim());
        }

        FlushParagraph();
        CloseList();
        if (inCode)
            html.Append("</code></pre>");
        return html.ToString();
    }

    private static string Inline(string text)
    {
        var escaped = E(text);
        escaped = CodePattern().Replace(escaped, "<code>$1</code>");
        escaped = BoldPattern().Replace(escaped, "<strong>$1</strong>");
        escaped = ItalicPattern().Replace(escaped, "<em>$1</em>");
        return LinkPattern().Replace(escaped, m => $"<a href=\"{m.Groups[2].Value}\" target=\"_blank\" rel=\"noopener noreferrer\">{m.Groups[1].Value}</a>");
    }

    private static string E(string text) => WebUtility.HtmlEncode(text);

    private static string J(string text) => JsonSerializer.Serialize(text, new JsonSerializerOptions { Encoder = JavaScriptEncoder.Default });

    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")]
    private static partial Regex HeadingPattern();

    [GeneratedRegex(@"^\s*[-*]\s+(.*)$")]
    private static partial Regex ItemPattern();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex CodePattern();

    [GeneratedRegex(@"\*\*([^*]+)\*\*")]
    private static partial Regex BoldPattern();

    [GeneratedRegex(@"(?<!\*)\*([^*]+)\*(?!\*)")]
    private static partial Regex ItalicPattern();

    [GeneratedRegex(@"\[([^\]]+)\]\((https?://[^\s)""<>]+)\)")]
    private static partial Regex LinkPattern();
}
