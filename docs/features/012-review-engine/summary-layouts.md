# Summary layouts (GitHub #278)

A summary layout sets the shape of the three comments Antiphon posts on a PR:

- the **review summary** (the body of the round's PR review);
- the **bot approval** (the body of the approving review);
- the **gate round summary** (the comment posted when a gate waits for a person).

Each layer (instance, org, team, repo) can choose its own headline and what goes inside the expander. A person can keep their
own layout too, but it only changes what the Antiphon UI previews; what is posted follows the policy.

## Turning it on

```yaml
Review:
  Policy:
    SummaryShape: layout
    SummaryLayout:
      collapsed: true
      title: "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{counts.open}} open{{#if counts.blocker}} · {{counts.blocker}} blocker{{/if}}{{#if cost.total}} · {{cost.total}}{{/if}}"
      sections: [humanReasons, findings, fixCheck, stillOpen, belowBar, cost]
      nested:
        cost: true
        belowBar: true
      emoji:
        approved: "✅"
        blockers: "❌"
        major: "⚠️"
        humanRequired: "👤"
        minorOnly: "💬"
      approval:
        title: "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}}{{#if counts.open}} · {{counts.open}} advice{{/if}}"
      gate:
        title: "{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{human.reasons}}"
```

`SummaryShape` picks the shape: unset or `default` (the bodies as before), `compact` (one fixed folded shape) or `layout` (this
page). `SummaryLayout` is ordinary policy, so:

- a policy layer (org, team, graph, repo file or run override) sets `summaryLayout` and overrides it **key by key**: an org can
  set the emoji and a team its own title, and each keeps the other's keys;
- a list such as `sections` is replaced whole by the layer that sets it;
- a `Repos` entry in the instance settings replaces the whole block for that repo.

What wins, from the first:

1. a template the workflow or a layer authored (the Publish node's `summaryTemplate` or `prompts/publish.tpl`, the bot-approve or
   gate node's `summaryTemplate`), as before;
2. `SummaryShape: layout` with this layout;
3. `SummaryShape: compact`;
4. the default body.

Every key is optional. Unset keys take the defaults below.

## Keys

| Key | Default | What it does |
|---|---|---|
| `collapsed` | `true` | Fold the body into one `<details>` block whose `<summary>` is the title. `false` posts the title as the first line and the sections under it. |
| `title` | see below | The review summary's title: one line of text, placeholders and `{{#if x}}...{{/if}}`. |
| `sections` | every section, in the default body's order | The review summary's sections, in order. A section left out is not posted. It must name `findings`. |
| `nested.cost` | `true` | The cost and cache details as their own folded block under the cost headline. `false` lists the rounds and totals open. |
| `nested.belowBar` | `false` | The findings below this round's bar listed in their own folded block under the count line. `false` posts the count only. |
| `emoji.approved`, `emoji.blockers`, `emoji.major`, `emoji.humanRequired`, `emoji.minorOnly` | ✅, ❌, ⚠️, 👤, 💬 | The verdict emoji. A clean round takes the `approved` one. An emoji or a `:shortcode:`, at most 32 characters, no space or markup. They also apply to the `{{verdict.emoji}}` slot of authored templates. |
| `approval.collapsed`, `approval.title`, `approval.sections` | the summary's fold, the default title, every approval section | The bot approval's own layout. `sections` must name `advice`. |
| `gate.collapsed`, `gate.title`, `gate.sections` | the summary's fold, the default title, every gate section | The gate round summary's own layout. `sections` must name `humanReasons`. |

The default title of all three comments:

```
{{verdict.emoji}} {{run.link}} · round {{round}} · {{verdict.label}} · {{counts.open}} open{{#if cost.total}} · {{cost.total}}{{/if}}
```

## The title

- One line, at most 1024 characters.
- `{{name}}` inserts an inline placeholder (the tables below). Every placeholder must be one the comment has.
- `{{#if name}}...{{/if}}` keeps its text only when `name` renders non-empty and not `0`. Conditions can nest. With `ShowCost`
  off the cost placeholders render empty, so `{{#if cost.total}} · {{cost.total}}{{/if}}` leaves the cost out cleanly.
- Folded, the title sits inside `<summary>`, where GitHub renders HTML but not Markdown. Use `{{run.link}}` (or
  `<a href="{{run.url}}">...</a>`) for a link there, not a Markdown link.
- Only inline HTML is allowed, balanced: `a`, `b`, `i`, `em`, `strong`, `code`, `span`, `sub`, `sup`, `kbd`, `s`, `del`, `ins`,
  `mark` and `br`. No comment, no block tag (`details`, `div`, `p`, ...), and no code fence, so a title cannot hide or swallow the
  body. Write `&lt;` for a literal `<`.

## Placeholders

Every value is server-written: numbers, labels, escaped names and links. Model-written text never reaches the title.

### In all three comments

| Placeholder | Type | Example | Notes |
|---|---|---|---|
| `{{verdict.emoji}}` | emoji | `⚠️` | From `emoji`, by the verdict. |
| `{{verdict.label}}` | label | `MAJOR` | `APPROVED` (bot approval), `BLOCKERS`, `HUMAN REQUIRED` (gate), `MAJOR`, `MINOR` (minors or nits only), `CLEAN`. The order: approval, then any open blocker, then a person required, then any open major, then minors or nits, else clean. |
| `{{run.url}}` | URL | `https://antiphon.example/reviews/1234` | The run page, escaped for an HTML attribute. Empty without `Review:PublicBaseUrl`. |
| `{{run.link}}` | HTML | `<a href="https://antiphon.example/reviews/1234">Antiphon review</a>` | Plain `Antiphon review` without a public URL. |
| `{{runLink}}` | Markdown | `[View this review in Antiphon](<...>)` | A Markdown link: for an open (not folded) title. |
| `{{run.title}}` | text | `Add retry` | The PR title, escaped. |
| `{{run.subject}}` | text | `org/service #123` | The repo and PR, escaped. |
| `{{pr.number}}` | text | `#123` | Empty without a PR. |
| `{{repo}}` | text | `org/service` | Escaped. |
| `{{round}}`, `{{iteration}}` | number | `2`, `3` | |
| `{{counts.open}}` | number | `3` | The open findings: on the summary, this round's posted ones and the ones still open from earlier rounds; on the approval, the advice it approved over; on the gate, the open findings above the bar. |
| `{{counts.blocker}}`, `{{counts.major}}`, `{{counts.minor}}`, `{{counts.nit}}` | number | `0`, `1`, `2`, `0` | The open count by severity. |
| `{{counts.fixed}}` | number | `4` | The findings this round's fix check closed. |
| `{{human.reasons}}` | text | `infra risk; SOME_CHECK check` | Why a person is needed, a few words each. Only the gate has reasons: the summary is posted before the approval question, and a bot approval needs no person. This short form is for a layout title; in an authored `summaryTemplate`, `{{human.reasons}}` is the CARD-2501 section slot instead (one list item per reason, on its own line). |
| `{{cost.total}}` | money | `$6.89` | The run's cost so far. Empty while `ShowCost` is `off`. |

### Review summary only

| Placeholder | Example | Notes |
|---|---|---|
| `{{cost.round}}`, `{{cost.iteration}}`, `{{cost.actual}}`, `{{cost.estimated}}` | `$1.20` | Need `ShowCost`. |
| `{{calls}}`, `{{models}}`, `{{tokens.input}}`, `{{tokens.output}}` | `20`, `claude-sonnet-4`, `412.0k` | Need `ShowCost`. |
| `{{duration.work}}`, `{{duration.waited}}`, `{{duration.sinceStart}}`, `{{duration.models}}` | `14m44s`, `74h23m` | Need `ShowCost`. The time split of GitHub #194. |
| `{{reviewers.calls}}`, `{{reviewers.turns}}`, `{{reviewers.toolCalls}}`, `{{reviewers.activity}}` | `3`, `41` | Need `ShowCost`. |

### Gate round summary only

| Placeholder | Example |
|---|---|
| `{{round.outcome}}` | `1 open finding above the bar (F3)` |
| `{{gate.kind}}` | `approval gate` |
| `{{gate.team}}` | `@org/payments` |
| `{{gate.link}}` | `[Open the gate in Antiphon](<...>)` |

### Names in the operator's comment

The comment on #278 sketched placeholder names. These were already slots under another name, and keep it, so every template
and layout uses one spelling: `pr.title` is `{{run.title}}`, `cost.calls` is `{{calls}}`, `time.work` is `{{duration.work}}`,
and `time.waited` is `{{duration.waited}}`. The sections `stillOpen` and `costDetails` are spelled as the comment wrote them,
in layouts and templates alike (they were `carried` and `cost.details` for one day, as were `{{verdict}}` and `{{runUrl}}`, now
`{{verdict.label}}` and `{{run.url}}`).

## Sections

Sections are blocks, posted in the order the layout names them, with blank lines between. An empty section is left out.
Folded, a model-written `<details>` tag inside a section is made inert, so it cannot close the block early.

### Review summary

| Section | What it shows |
|---|---|
| `humanReasons` | Empty on the summary (it is posted before the approval question); named so one list can serve all three comments. |
| `overview` | The composed model-written overview, when the workflow has a Prompt node. |
| `findings` | **Required.** The findings posted this round: inline, then listed here only, each in full when `SummaryOnlyDetails` is on. |
| `belowBar` | `N more below this round's bar are kept in Antiphon.`; with `nested.belowBar`, those findings listed in their own folded block. |
| `factsHeld` | Findings shown on their facts score that the FactsBlock rule keeps from blocking. |
| `verification` | The verifier's note: findings it disproved, or that none was configured. |
| `fixCheck` | The fix check's verdicts on earlier findings. |
| `stillOpen` | Every still-open finding from earlier rounds, with its fix verdict. |
| `policyPaths` | The named policy paths and risk tier that applied. |
| `runLink` | The Markdown run link, with the deck card preview when `deck.commentCard` is on. |
| `cost` | The cost headline and the cost and cache details (`nested.cost`). Needs `ShowCost` `summary` or `footer`. |

### Bot approval

| Section | What it shows |
|---|---|
| `approval` | `Approved by Antiphon: round N is clean and no rule needs a human.` |
| `rationale` | The approval question's rationale (GitHub #117), when one is configured. |
| `rationaleDetail` | The structured rationale (GitHub #198), folded; none with `Approval:RationaleDetail` `minimal`. |
| `policyPaths` | The named policy paths and risk tier that applied. |
| `advice` | **Required.** The open findings it approved over. |
| `cost` | As on the summary. |

### Gate round summary

| Section | What it shows |
|---|---|
| `outcome` | `Round 2 (iteration 3): 1 open finding above the bar (F3).` |
| `humanReasons` | **Required.** `A human approval is still required because:` and the reasons, one item each. |
| `waiting` | `Waiting on @org/team.` and the link to open the gate. |

## Example layouts

### Minimal one-liner

The title only says what matters; everything else is one click away.

```yaml
summaryLayout:
  title: "{{verdict.emoji}} {{verdict.label}}{{#if counts.open}} · {{counts.open}} open{{/if}} · {{run.link}}"
```

Renders as `<details><summary>⚠️ MAJOR · 2 open · <a href="...">Antiphon review</a></summary>` with the whole body inside.

### The default body, expanded

No fold: the title is a heading line and every section shows.

```yaml
summaryLayout:
  collapsed: false
  title: "**{{verdict.emoji}} Antiphon review**, round {{round}} · {{verdict.label}} · {{runLink}}"
  nested:
    cost: true
```

### Cost-focused

For a team that watches spend: the cost in the title, the cost details open, the fix check and still-open findings kept.

```yaml
summaryLayout:
  title: "{{verdict.emoji}} {{run.link}} · {{counts.open}} open{{#if cost.total}} · {{cost.total}} so far ({{cost.round}} this round, {{calls}} calls){{/if}}"
  sections: [findings, fixCheck, stillOpen, cost]
  nested:
    cost: false
```

### Approval and gate comments

Each with its own title; the gate names who it waits on in the title.

```yaml
summaryLayout:
  approval:
    title: "{{verdict.emoji}} Approved round {{round}}{{#if counts.open}} over {{counts.open}} advice{{/if}} · {{run.link}}"
    sections: [approval, advice, rationale, cost]
  gate:
    collapsed: false
    title: "{{verdict.emoji}} **{{verdict.label}}** for {{pr.number}} · {{human.reasons}} · {{gate.team}}"
    sections: [humanReasons, outcome, waiting]
```

## Checks and fallback

The layout is checked whenever the policy is read: at startup for `Review:Policy` and each `Repos` entry, and for every policy
layer (a layer with a bad layout is left out, with the problem). These are refused, each naming its key:

- a title that is empty, over 1024 characters, more than one line, holds a code fence, a stray `{{` or `}}`, an unbalanced
  `{{#if}}`, a placeholder the comment does not have, or HTML other than the balanced inline tags above;
- a section the comment does not have, a section named twice, or a `sections` list without the comment's required block
  (`findings`, `advice`, `humanReasons`);
- an emoji with a space, markup or backtick, or over 32 characters.

A layout that still cannot render (the body over the 65,536-character limit) posts the default body and records a warning on the
execution.

## Previewing a layout

- **On the run page**, the Summary tab renders the run's review summary, bot approval or gate round summary (`?comment=approval`
  or `gate`) in a layout. It opens on your own layout, or a starting one. **Save as my layout** keeps it as your preference
  (`PUT /api/review-preferences/summary-layout`); it changes only this preview, never what Antiphon posts.
- **Through the API**, `POST /api/review-runs/{id}/template-preview` with
  `{ "template": "summary-layout", "text": "<layout YAML or JSON>", "comment": "publish" | "approval" | "gate" }` returns
  `{ rendered }` for the run's stored evidence, with nothing posted. A layout with a problem is 400 `invalid_review_template`,
  naming every problem.

The preview renders whatever `SummaryShape` and the workflow's templates say, so a layout can be tried before a layer turns it on.
