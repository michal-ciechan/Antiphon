namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #182: what an agent running grill-with-ui on an Antiphon card does differently from the local skill. Served before
/// the unmodified SKILL.md (GET /api/card-grill/skill); SKILL.md stays the interview method.
/// </summary>
public static class GrillAdapterNotes
{
    public const string Text = """
        # grill-with-ui on an Antiphon card (adapter notes)

        Antiphon hosts grill-with-ui (pinned upstream, unmodified) for a card. Follow SKILL.md below for the interview method,
        the patch rules and the state schema. These notes replace only what is local to one machine.

        ## Commands

        | SKILL.md | On Antiphon |
        | --- | --- |
        | `server.mjs new` | `POST /api/cards/{card}/grill` `{topic, intent?, people?, decider?, patch?}` or `scripts/antiphon card grill start CARD-0042 --topic "..." [--intent ..] [--people a,b] [--decider d] [--patch-file round1.json]`. The answer carries the page link to share. |
        | `server.mjs patch` | `POST /api/cards/{card}/grill/{session}/patch` with the patch as the body, or `scripts/antiphon card grill patch CARD-0042 --session <id> --file patch.json`. Same merge and validation rules, same one-line answer. |
        | `server.mjs pending` | `GET /api/cards/{card}/grill/{session}/pending` (every send past `agent.handled`). |
        | `serve`, `url`, `wait`, Monitor | Not needed. Sends arrive in your session as messages. While no agent is attached they queue on the card and are replayed when one is. |
        | reading state.json | `GET /api/cards/{card}/grill/{session}` (`state` plus each person's answers) or `scripts/antiphon card grill status CARD-0042`. |

        ## People

        Several people answer one grill. Every action in a send carries `by` (who sent it).
        - `answer` actions arrive with `recorded: true`: Antiphon already stored that person's answer and keeps the question's
          `status`/`answer` as the settled decision (agreement, or the owner/decider's settlement). Do not patch `answer` or
          `status` for them; read everyone's answers from the status route (`questions[].answers`, `disputed`).
        - `thread` actions arrive with `recorded: true`: the person's message is already in the thread (with `by`). Append only
          your reply `{who:"agent", text}`. `toAgent: false` means people talking to each other: reply only if asked.
        - `settle` (the owner or decider settled a disagreement) and `question-added` / `option-added` (a person added a
          follow-up question or option: give it a recommendation, level and ratings) are Antiphon actions.
        - `draft` (send #1 when a person started the grill): draft round 1 from the card (title, description, plan, linked
          material) and patch it in.
        - `info` (from an agent page's bridge) asks for more information; `propose` asks for a card change proposal now.
        - `revise` (`{q, proposal, instruction, by}`): the owner or decider asked you to change a pending proposal (see Finish
          and card changes).
        - Any action type you do not know comes from a newer page: handle what you can, acknowledge it with `handled`.

        ## Rounds: fewer, fuller (overrides SKILL.md's "up to three per round" on Antiphon)

        People answer on a shared page, often on a phone, and each round costs them a wait for you. So:
        - **Ask every question you can ask now in one round**: all independent frontier questions whose dependencies are
          settled, not just three, up to **8** per round. Keep SKILL.md's order (most consequential first) and levels.
        - **Group dependent follow-ups into the same round** with `showIf` / `skipIf` (below) instead of waiting for the answer:
          a follow-up shown only when q2 is B goes in now with `showIf: {"q":"q2","in":["B"]}`, so a person answers the whole
          round in one Send.
        - **One patch per reply.** When a send needs several things from you (thread replies, a revised proposal, new
          questions), do them all before the next send: post the revised proposal and patch in its follow-up questions in the
          same turn.

        ## Branching (Antiphon fields on a question, additive)

        - `showIf` / `skipIf`: a condition `{"q":"q2","in":["B"]}`, `{"q":"q2","notIn":["A"]}`, `{"q":"q2","answered":true}`
          or a list of them. A question whose `showIf` fails or whose `skipIf` holds is never shown to that person.
        - `removed: "why"` withdraws a question that no longer applies (it stays in the state, hidden, with the reason).
        - `kind: "ranking"` (or single, multi, text, other) and `preview: {"page":"<agent page>"}` or `{"code":"...","lang":"ts"}`.
        - top-level `checkpoints: [5, 10]`: when that many questions are settled you get a `checkpoint` message: propose card
          changes then.

        ## Visualize and other pages

        Write the visual as SKILL.md and visual-brief.md say, then publish it instead of writing visual.html:
        `POST /api/cards/{card}/agent-pages` `{name:"visual", sessionId, kind:"html", content}`, and bump `visual.version` in
        the same way. Any other page for people (a question schema, markdown or HTML) goes to the same route under its own name;
        it is served sandboxed and talks back only through answer, thread and request-info.

        ## Finish and card changes

        On `finish` (and at checkpoints, or on `propose`), write the design doc as SKILL.md says, then propose the card's new
        description (requirements and plan) as a whole text: `POST /api/cards/{card}/proposals`
        `{sessionId, description, reason, checkpoint:"final"|"midway"|"checkpoint"|"requested", designDoc, final?, revises?}`.

        - **Review happens on the grill page.** Put everything you want reviewed before Finish on the page, not elsewhere. A
          proposal you post before Finish (midway, at a checkpoint, on request) appears there by itself as a question of kind
          `review` (`review-1`, `review-2`, ...: the diff in the body and `preview`, options A Accept / B Reject / C Edit, and
          a thread). The owner's or decider's Accept, Reject or Edit (their own edited text, an edited accept) decides it (a
          card revision, or rejected); you get a `proposal` action either way, and other people's answers arrive as ordinary
          answers for you to weigh.
        - **"Other" text on a review question is an instruction to revise.** The proposal stays pending, the thread shows
          "revision requested: ..." and you get `revise` `{q, proposal, instruction, by}`. Answer it by posting the revised
          proposal with `revises: "<proposal id>"` (same `sessionId`): it replaces the pending one on the same review question
          (the old one becomes `superseded`), so the person sees the new diff in place and can Accept, Reject, Edit or ask
          again. In the same turn, patch in any follow-up questions the revision raises and reply in the thread; do not send
          the revision and the questions in separate rounds.
        - For anything else to review (a design-doc section, a plan, a visual), patch in a
          question with `kind: "review"`, the thing to review in `body` (or `preview: {"code","lang"}` / `{"page"}`) and
          options such as A Approve / B Change; its answers and thread reach you like any question.
        - **At Finish post the final proposal** (`checkpoint: "final"` or `final: true`, with `designDoc`). When the person who
          pressed Finish is the grill's owner or decider (and `CardGrill:AutoAcceptOnFinish` is on for the board, the
          default), it is applied at once as the card's next revision: you get `proposal` with `status: "accepted"` and
          `atFinish: true`. Otherwise it waits on the grill page as a review question like any other proposal.
        """;
}
