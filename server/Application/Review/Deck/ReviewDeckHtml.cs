using System.Net;
using System.Text.Json;
using Antiphon.Server.Application.Review.Execution;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Server.Application.Review.Deck;

/// <summary>
/// GitHub #217: the single-file download: one self-contained HTML page with the CSS, the JS and both JSON documents inlined, and
/// no CDN or network fetch, so it opens offline. It renders every slide with plain DOM code, keeps the slide in the URL
/// (<c>#/3</c>), and has the deck's keys: arrows, PgUp/PgDn, Space, Home/End, 1 to 9, <c>?</c> for help, B for Before/After and
/// Esc to close the hunk drawer. A flow node opens its hunks in the drawer (click, or Enter); file:line links go to the code host.
/// </summary>
public static class ReviewDeckHtml
{
    /// <summary>
    /// The single-file deck. GitHub #315: <paramref name="images"/> maps an image block's id to its <c>data:</c> URI, so the screenshots
    /// show offline; an image not in it shows its caption and address only.
    /// </summary>
    public static string Render(ReviewDeck deck, IReadOnlyDictionary<string, string>? images = null) =>
        Render(deck, ReviewDeckPresentation.Read(deck, null), images);

    internal static string Render(ReviewDeck deck, ReviewDeckPresentation view, IReadOnlyDictionary<string, string>? images) =>
        Template
            .Replace("{{IMAGES}}", Inline(JsonSerializer.Serialize(images ?? new Dictionary<string, string>())), StringComparison.Ordinal)
            .Replace("{{CHANGES}}", Changes(deck), StringComparison.Ordinal)
            .Replace("{{TITLE}}", WebUtility.HtmlEncode(deck.Title), StringComparison.Ordinal)
            .Replace("{{STORY}}", Inline(view.Story.GetRawText()), StringComparison.Ordinal)
            .Replace("{{HUNKS}}", Inline(deck.HunksJson), StringComparison.Ordinal)
            .Replace("{{PROMPTS}}", Prompts(deck), StringComparison.Ordinal);

    /// <summary>
    /// GitHub #218 follow-up: an updated deck's "Changes since &lt;old sha&gt;" list (each slide unchanged and carried, updated with why, new, or
    /// removed), above the slides; empty for a first deck.
    /// </summary>
    private static string Changes(ReviewDeck deck)
    {
        if (ReviewDeckUpdate.Read(deck.UpdateJson) is not { Mode: ReviewDeckUpdate.Incremental } update)
            return "";
        var since = update.PreviousHeadSha is { Length: > 7 } sha ? sha[..7] : update.PreviousHeadSha ?? "the previous head";
        var rows = string.Concat(update.Changes.Select(c => $"<li><b>{(c.Slide >= 0 ? $"{c.Slide + 1}. " : "")}{WebUtility.HtmlEncode(c.Kicker)}</b> "
            + $"<span class=\"lbl\">{(c.Status == ReviewDeckSlideChange.Added ? "new" : c.Status)}</span> {WebUtility.HtmlEncode(c.Note)}</li>"));
        return $"<details class=\"card\" id=\"changes\"><summary>Changes since {WebUtility.HtmlEncode(since)}</summary><ul>{rows}</ul></details>";
    }

    /// <summary>GitHub #220: the prompt version and the layer of each part, rendered with the page so a download shows it with no script.</summary>
    private static string Prompts(ReviewDeck deck)
    {
        try
        {
            if (JsonSerializer.Deserialize<DeckStory>(deck.StoryJson, ReviewWalk.Json)?.Prompts is not { Parts.Count: > 0 } stamp)
                return "";
            var bits = stamp.Parts.Select(part =>
            {
                var who = part.LayerKind == "org" ? "company" : part.LayerKind == "system" ? "built-in" : part.LayerKind;
                return $"{WebUtility.HtmlEncode(part.Part)} from {WebUtility.HtmlEncode(who)} ({WebUtility.HtmlEncode(part.Layer)})"
                    + (part.Patched ? ", patched" : "");
            });
            return $"<p class=\"n\" id=\"prompts\">Deck prompt {WebUtility.HtmlEncode(stamp.Version)}: {string.Join("; ", bits)}</p>";
        }
        catch (JsonException)
        {
            return "";
        }
    }

    /// <summary>JSON inside a script element: no sequence that ends the element or opens a comment.</summary>
    private static string Inline(string json) =>
        json.Replace("<", "\\u003c", StringComparison.Ordinal).Replace(">", "\\u003e", StringComparison.Ordinal)
            .Replace("&", "\\u0026", StringComparison.Ordinal);

    private const string Template = """
        <!doctype html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <title>{{TITLE}}</title>
        <style>
        :root{--bg:#f7f7f8;--fg:#1d2330;--dim:#6b7280;--card:#fff;--line:#e3e5ea;--add:#e6f6ea;--del:#fdecec;--chg:#fff6dc;--accent:#3b7bf5}
        @media (prefers-color-scheme:dark){:root{--bg:#14161b;--fg:#e8eaf0;--dim:#9aa1ad;--card:#1c1f26;--line:#2c313b;--add:#16351f;--del:#3d1d1d;--chg:#3a3216;--accent:#6c9cff}}
        *{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--fg);font:15px/1.45 system-ui,-apple-system,Segoe UI,sans-serif}
        header{display:flex;gap:12px;align-items:center;padding:10px 18px;border-bottom:1px solid var(--line);flex-wrap:wrap}
        header .t{font-weight:600}header .n{margin-left:auto;color:var(--dim);font-size:13px}
        main{padding:18px;max-width:1280px;margin:0 auto}.kicker{color:var(--accent);text-transform:uppercase;font-size:12px;letter-spacing:.08em}
        h1{margin:4px 0 14px;font-size:24px}.cols{display:grid;gap:16px}.two{grid-template-columns:2fr 1fr}.two-even{grid-template-columns:1fr 1fr}
        @media (max-width:800px){.two,.two-even{grid-template-columns:1fr}}
        .card{background:var(--card);border:1px solid var(--line);border-radius:10px;padding:12px 14px;margin-bottom:12px}
        .lbl{display:inline-block;font-size:10px;border-radius:8px;padding:0 6px;margin-left:6px;border:1px solid var(--line);color:var(--dim);vertical-align:middle}
        .lbl.verified{color:#1a7f37}.lbl.documented{color:#9a6700}.lbl.inferred{color:#6639ba}.lbl.missing{color:#cf222e}.lbl.check{color:#0969da}
        .chip{display:inline-block;font-size:12px;border-radius:10px;padding:1px 8px;margin:2px;border:1px solid var(--line)}
        .chip.ok{color:#1a7f37}.chip.warn{color:#9a6700}.chip.risk{color:#cf222e}.risk-high{color:#cf222e}.risk-medium{color:#9a6700}.risk-low{color:#1a7f37}
        table{border-collapse:collapse;width:100%;font-size:13px}td,th{border-bottom:1px solid var(--line);padding:4px 6px;text-align:left;vertical-align:top}
        pre{margin:0;font:12px/1.4 ui-monospace,Consolas,monospace;overflow:auto}.l-add{background:var(--add)}.l-del{background:var(--del)}
        .ln{color:var(--dim);display:inline-block;width:3.2em;text-align:right;margin-right:8px;user-select:none}
        .flow{position:relative;overflow:auto;border:1px solid var(--line);border-radius:10px;background:var(--card);min-height:120px}
        .node{position:absolute;width:170px;padding:6px 8px;border-radius:8px;border:2px solid var(--line);background:var(--card);font-size:13px;cursor:pointer;overflow-wrap:anywhere}
        .node:focus{outline:2px solid var(--accent)}.node.added{border-color:#1a7f37;background:var(--add)}.node.removed{border-color:#cf222e;background:var(--del)}
        .node.changed{border-color:#9a6700;background:var(--chg)}.node small{display:block;color:var(--dim)}
        button{font:inherit;border:1px solid var(--line);background:var(--card);color:var(--fg);border-radius:6px;padding:2px 10px;cursor:pointer}
        aside{position:fixed;top:0;right:0;bottom:0;width:min(640px,100%);background:var(--card);border-left:1px solid var(--line);padding:14px;overflow:auto;display:none;z-index:5}
        aside.open{display:block}#help{position:fixed;inset:20% 30%;background:var(--card);border:1px solid var(--line);border-radius:10px;padding:16px;display:none;z-index:6}
        a{color:var(--accent)}nav{display:flex;gap:6px;justify-content:center;padding:10px}
        </style>
        </head>
        <body>
        <header><span class="t" id="title"></span><span id="chips"></span><span class="n" id="pos"></span></header>
        {{CHANGES}}
        {{PROMPTS}}
        <main id="slide"></main>
        <nav><button id="prev">&larr;</button><button id="ba">Before / After (B)</button><button id="next">&rarr;</button><button id="helpb">?</button></nav>
        <aside id="drawer"></aside>
        <div id="help"><b>Keys</b><br>&larr; &rarr; PgUp PgDn Space: previous / next<br>Home End: first / last<br>1-9: go to slide<br>B: Before / After<br>Enter on a flow node: its hunks<br>Esc: close<br>?: this help</div>
        <script type="application/json" id="story">{{STORY}}</script>
        <script type="application/json" id="hunks">{{HUNKS}}</script>
        <script type="application/json" id="images">{{IMAGES}}</script>
        <script>
        (function(){
        var S=JSON.parse(document.getElementById('story').textContent),H=JSON.parse(document.getElementById('hunks').textContent),I=JSON.parse(document.getElementById('images').textContent);
        var files={};(H.files||[]).forEach(function(f){files[f.repo?f.repo.toLowerCase()+':'+f.path:f.path]=f});var hunks={};(H.hunks||[]).forEach(function(h){hunks[h.id]=h});
        var pr=S.pr,after=true,cur=0,laid=[];
        function prOf(repo){if(!repo||!S.prs)return pr;for(var i=0;i<S.prs.length;i++)if(S.prs[i].repo.toLowerCase()===repo.toLowerCase())return S.prs[i];return pr}
        function el(t,c,x){var e=document.createElement(t);if(c)e.className=c;if(x!=null)e.textContent=x;return e}
        function lbl(t){var s=el('span','');s.appendChild(document.createTextNode(t.text));var b=el('span','lbl '+t.label,t.label);s.appendChild(b);return s}
        function link(r){var a=el('a','',(r.repo?r.repo+' ':'')+r.path+':'+r.line);var p=prOf(r.repo);var f=files[r.repo?r.repo.toLowerCase()+':'+r.path:r.path];var base=p.url||'';
          if(r.inDiff&&f)a.href=base+'/files#'+f.anchor+'R'+r.line;else a.href=base.replace(/\/pull\/\d+$/,'')+'/blob/'+p.headSha+'/'+r.path+'#L'+r.line;
          a.target='_blank';a.rel='noreferrer';return a}
        function hunkView(id){var h=hunks[id];var c=el('div','card');if(!h){c.textContent='Hunk '+id+' is not in the diff.';return c}
          c.appendChild(el('div','',h.path+'  '+h.header));var pre=el('pre');
          h.lines.forEach(function(l){var d=el('div',l.kind==='add'?'l-add':l.kind==='del'?'l-del':'');d.appendChild(el('span','ln',l.kind==='del'?l.old:l.new));
            d.appendChild(document.createTextNode((l.kind==='add'?'+':l.kind==='del'?'-':' ')+l.text));pre.appendChild(d)});c.appendChild(pre);return c}
        function drawer(node){var d=document.getElementById('drawer');d.innerHTML='';var close=el('button','','Close (Esc)');close.onclick=closeDrawer;d.appendChild(close);
          d.appendChild(el('h3','',node.label));if(node.ref)d.appendChild(link(node.ref));(node.hunks||[]).forEach(function(id){d.appendChild(hunkView(id))});
          if(!(node.hunks||[]).length)d.appendChild(el('p','','No hunk for this node.'));d.classList.add('open')}
        function closeDrawer(){document.getElementById('drawer').classList.remove('open')}
        function isStory(){return S.slides[cur].kicker==='Before and after'}
        function toggle(){if(!isStory()){after=!after;render()}}
        function flow(b){var wrap=el('div',''),combined=isStory();
          function visible(item){return combined||item.state!==(after?'removed':'added')}
          var shown=b.nodes.filter(visible);
          var ids=Object.create(null);shown.forEach(function(n){ids[n.id]=n});var edges=b.edges.filter(function(e){return ids[e.from]&&ids[e.to]&&visible(e)});
          var depth={};shown.forEach(function(n){depth[n.id]=0});for(var i=0;i<shown.length;i++)edges.forEach(function(e){if(depth[e.to]<depth[e.from]+1&&depth[e.from]<shown.length)depth[e.to]=depth[e.from]+1});
          var box=el('div','flow');shown.forEach(function(n){var d=el('div','node '+n.state);d.tabIndex=0;n._x=20+depth[n.id]*210;d.style.left=n._x+'px';d.appendChild(el('span','',n.label));
            d.appendChild(el('small','',n.state+(n.symbol?' · '+n.symbol:'')+' · '+n.provenance));d.onclick=function(){drawer(n)};d.onkeydown=function(ev){if(ev.key==='Enter'){ev.preventDefault();drawer(n)}};n._el=d;box.appendChild(d)});
          laid.push(function(){var next={},w=0,hgt=0;shown.forEach(function(n){var c=depth[n.id],y=next[c]||20;n._y=y;n._el.style.top=y+'px';
            next[c]=y+Math.max(80,n._el.offsetHeight+16);w=Math.max(w,n._x+190);hgt=Math.max(hgt,next[c])});
            box.style.height=hgt+'px';var svg=document.createElementNS('http://www.w3.org/2000/svg','svg');svg.setAttribute('width',w);svg.setAttribute('height',hgt);svg.style.position='absolute';
            edges.forEach(function(e){var a=ids[e.from],c=ids[e.to];var ln=document.createElementNS('http://www.w3.org/2000/svg','line');ln.setAttribute('x1',a._x+170);ln.setAttribute('y1',a._y+22);
              ln.setAttribute('x2',c._x);ln.setAttribute('y2',c._y+22);ln.setAttribute('stroke',e.state==='added'?'#1a7f37':e.state==='removed'?'#cf222e':'#8a8f98');ln.setAttribute('stroke-width','2');svg.appendChild(ln)});
            box.insertBefore(svg,box.firstChild)});
          wrap.appendChild(el('div','',combined?b.title:(after?'After':'Before')+' · '+b.title));wrap.appendChild(box);return wrap}
        function block(b){var c=el('div','card');
          if(b.type==='summary'){c.appendChild(el('h3','',''));c.firstChild.appendChild(lbl(b.headline));c.appendChild(lbl(b.why));var ul=el('ul');b.points.forEach(function(p){var li=el('li');li.appendChild(lbl(p));ul.appendChild(li)});c.appendChild(ul);
            var t=b.totals;c.appendChild(el('div','','Production +'+t.productionAdded+' / -'+t.productionRemoved+' · Tests +'+t.testAdded+' / -'+t.testRemoved+' · '+t.files+' files'));
            var r=el('div','risk-'+b.risk.level,'Risk: '+b.risk.level+' ');r.appendChild(lbl(b.risk.reason));c.appendChild(r)}
          else if(b.type==='files'){var tb=el('table');b.paths.forEach(function(p){var f=files[p]||{};var tr=el('tr');var td=el('td');var a=el('a','',p);a.href=(pr.url||'')+'/files#'+(f.anchor||'');a.target='_blank';td.appendChild(a);
            tr.appendChild(td);tr.appendChild(el('td','',f.kind||''));tr.appendChild(el('td','','+'+(f.additions||0)+' / -'+(f.deletions||0)));if(p===pr.focusFile)tr.appendChild(el('td','','focus'));tb.appendChild(tr)});c.appendChild(tb)}
          else if(b.type==='flow'){c.appendChild(flow(b))}
          else if(b.type==='hunk'){c=hunkView(b.hunk);if(b.note)c.insertBefore(lbl(b.note),c.firstChild)}
          else if(b.type==='question'){c.appendChild(el('div','chip '+(b.level==='blocker'||b.level==='major'?'risk':'warn'),b.level));c.appendChild(lbl(b.body));c.appendChild(el('p','',b.ask));
            b.refs.forEach(function(r){c.appendChild(link(r));c.appendChild(document.createTextNode(' '))})}
          else if(b.type==='tests'){var tt=el('table');var h=el('tr');['Layer','Status','Test',''].forEach(function(x){h.appendChild(el('th','',x))});tt.appendChild(h);
            b.rows.forEach(function(r){var tr=el('tr');tr.appendChild(el('td','',r.layer));tr.appendChild(el('td','lbl '+(r.status==='in-pr'?'verified':r.status),r.status));tr.appendChild(el('td','',r.name));
              var td=el('td');if(r.ref)td.appendChild(link(r.ref));else if(r.detail)td.textContent=r.detail;tr.appendChild(td);tt.appendChild(tr)});c.appendChild(tt)}
          else if(b.type==='plan'){var ol=el('ol');b.steps.forEach(function(s){var li=el('li');li.appendChild(lbl(s));ol.appendChild(li)});c.appendChild(ol)}
          else if(b.type==='image'){var src=I[b.id];if(src&&src.indexOf('data:image/')===0){var im=el('img');im.src=src;im.alt=b.alt||b.caption;im.style.maxWidth='100%';c.appendChild(im)}else c.appendChild(el('p','n','Image not inlined: '+b.src));c.appendChild(el('p','n',(b.pair?b.pair+': ':'')+b.caption))}
          else if(b.type==='card'){c.appendChild(el('b','',b.title));c.appendChild(el('br'));c.appendChild(lbl(b.body))}
          else if(b.type==='prs'){if(b.title)c.appendChild(el('b','',b.title));var pt=el('table');b.rows.forEach(function(r){var tr=el('tr');var td=el('td');var la=r.repo+'#'+(r.number||'');
            if(r.url){var pa=el('a','',la);pa.href=r.url;pa.target='_blank';pa.rel='noreferrer';td.appendChild(pa)}else td.appendChild(document.createTextNode(la));
            td.appendChild(document.createTextNode(' '+r.title+(r.step?' · '+r.step:'')));tr.appendChild(td);tr.appendChild(el('td','',r.headSha?r.headSha.slice(0,7):'-'));
            tr.appendChild(el('td','risk-'+r.risk,r.risk+' risk'));tr.appendChild(el('td','chip '+r.testsTone,r.tests));pt.appendChild(tr)});c.appendChild(pt)}
          return c}
        function render(){var s=S.slides[cur];var m=document.getElementById('slide');m.innerHTML='';laid=[];m.appendChild(el('div','kicker',s.kicker));m.appendChild(el('h1','',s.title));
          document.getElementById('ba').hidden=isStory();
          var cols=el('div','cols '+(s.layout==='single'?'':s.layout));s.columns.forEach(function(col){var d=el('div');col.forEach(function(b){d.appendChild(block(b))});cols.appendChild(d)});m.appendChild(cols);laid.forEach(function(f){f()});
          document.getElementById('pos').textContent=(cur+1)+' / '+S.slides.length;if(location.hash!=='#/'+(cur+1))try{history.replaceState(null,'','#/'+(cur+1))}catch(x){}}
        function go(i){cur=Math.max(0,Math.min(S.slides.length-1,i));closeDrawer();render()}
        document.getElementById('title').textContent=pr.repo+(pr.number?' #'+pr.number:'')+': '+pr.title;
        var chips=document.getElementById('chips');(pr.chips||[]).forEach(function(c){chips.appendChild(el('span','chip '+c.tone,c.label))});
        document.getElementById('prev').onclick=function(){go(cur-1)};document.getElementById('next').onclick=function(){go(cur+1)};
        document.getElementById('ba').onclick=toggle;var help=document.getElementById('help');document.getElementById('helpb').onclick=function(){help.style.display=help.style.display==='block'?'none':'block'};
        document.addEventListener('keydown',function(e){if(e.target&&e.target.className&&String(e.target.className).indexOf('node')===0&&e.key==='Enter')return;
          var k=e.key;if(k==='ArrowRight'||k==='PageDown'||k===' '){e.preventDefault();go(cur+1)}else if(k==='ArrowLeft'||k==='PageUp'){e.preventDefault();go(cur-1)}
          else if(k==='Home')go(0);else if(k==='End')go(S.slides.length-1);else if(/^[1-9]$/.test(k))go(+k-1);else if(k==='b'||k==='B'){toggle()}
          else if(k==='?')help.style.display=help.style.display==='block'?'none':'block';else if(k==='Escape'){closeDrawer();help.style.display='none'}});
        window.addEventListener('hashchange',function(){var n=parseInt((location.hash.match(/^#\/(\d+)/)||[])[1]||'1',10);if(n-1!==cur)go(n-1)});
        var start=parseInt((location.hash.match(/^#\/(\d+)/)||[])[1]||document.documentElement.getAttribute('data-start')||'1',10);go(start-1);
        })();
        </script>
        </body>
        </html>
        """;
}
