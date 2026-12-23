# UX review, 2026-12-22

A look at every main page, with pictures, to decide what to merge, simplify and modernise. Nothing in the app has changed yet.

**To give your answers, open the pack**: Storybook, `Grill me / Start here` ([how to run Storybook](../storybook-guide.md)), or `npm run grill`
in `client` for a single file that opens without a server.

## What came out of it

1. **Every page should say whose move it is, once, in plain words.** Today a run says it up to four times, in engine terms.
2. **One list of what needs you.** 20 places ask a person for something, and one blocked question can show in up to seven of them. Home's
   "Needs me" is the best base.
3. **The decision comes first on a run**, as buttons: approve, send back, close. Today it comes last, after every passed check.
4. **A transcript should read like a conversation**, with the span tree as a second view.
5. **Five menu entries instead of 14**: Home, Reviews, Work, Agents, Settings.
6. **Phones are broken in places.** 22 of 59 phone stories run off the edge, and the menu cannot be opened.

## The details

| File | About |
|---|---|
| [decisions.md](decisions.md) | What the owner decided. Read this first |
| [review-run.md](review-run.md) | One run: header, findings, decisions, disputes, transcript, trace, deck |
| [review-pages.md](review-pages.md) | Queue, runs list, statistics, costs, policy, trigger rules, evals, people |
| [agents-and-asks.md](agents-and-asks.md) | Agents, delegations, attention, cards, and every place a person is asked for something |
| [navigation-and-the-rest.md](navigation-and-the-rest.md) | Every route, the menu, settings, schedules, channels, keys, guides, workflow |
| [agent-ui-research.md](agent-ui-research.md) | What others have learned about interfaces for agents, with sources and how strong each one is |

## How far to trust it

- The 17 bugs in the pack were checked in the code or measured. The longer bug lists in these files were not all checked again.
- Everything was judged from stories with made-up data, not the live app.
- Not checked: the light theme, keyboard use, screen readers, Safari and Firefox.
