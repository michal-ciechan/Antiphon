# Why missed: the runs summary trusted placeholder data, and three client tests assumed an idle en-GB machine

Impact run f97c799e (pin `6b8fcd0f48`). One client test failed on Windows and blocked the release. Three more failed on
server2 only. All four were red when the four files ran alone on server2 at `6b8fcd0f48`.

| Test | Verdict | Cause |
|---|---|---|
| `review/runs/ShowFinished.test.tsx` GH116_toggle | **page wrong** | After Show finished, the summary read "14 reviews · 2 finished hidden · live". Its word came from the new toggle, but its count and "finished hidden" came from the previous list, which react-query keeps as `keepPreviousData` until the new list answers. That is 250 ms on the fake API, and longer on a real server. |
| `shared/people/UserAvatar.test.tsx` GH289_hovering | test outdated (environment) | The card prints the local time in the viewer's locale. Node with no `LANG` (server2) is en-US, which prints `02:15 AM`. The test wanted `\d\d:\d\d` only, so it passed only on a 24-hour locale (the desktop). |
| `review/runs/RunsTop.test.tsx` "takes a review…" | test slow | A take is the assign call and then the list again. On loaded server2 the row took 1.6 to 2.0 s to reach "yours", and the drawing went straight from before to after. The wait was the 1 s default. It was red 1 of 2 runs alone. |
| `review/run/workflow/WorkflowTab.test.tsx` C2109_S2_validates… | test slow | Timed phase by phase on server2 at load 22 to 25 on 24 cores, it took 12.6, 18.1 and 26.5 s. Every step was slower and none stalled. The suite `testTimeout` is 20 s. |

## Introducing commit/card

introducing commit/card:
- ShowFinished and RunsTop: `1b9928c0ea5375adda3c3da96b32333990c9180e` (the 11 approved suggestions go live). It made
  `RunsTop` the only top, with the summary built from `showFinished` over `all.data`. It also rewrote the GH116 check to
  a synchronous `queryByText(/finished hidden/)`, and it added RunsTop.test.tsx with 1 s waits. It is in
  `66d8be764b..6b8fcd0f48`, so the earlier Impact run at `66d8be764b` passed.
- UserAvatar: `c7412c7d61` (GitHub #289), which had the regex from the start. Every server2 run since then has been red.
- WorkflowTab: `c09e2bda35e80f810ac5c229a5c0ef8203395dcd`. It changed five direct button clicks into Change-menu steps
  (open the menu, pick the item and, since `63362361e2`, wait for the menu to close), and the 20 s test timeout stayed.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- none recorded on these commits. They are direct operator feature commits, and their client tests ran on the desktop
  (en-GB, lighter load).

## Outside the selection

why the failing test was outside that selection (lane/category/path): client/all, Vitest, the paths above. The test
files were in the selection. They passed there because:

- The GH116 check runs at once after the list call, and on a fast machine the new list sometimes answers first.
- The desktop's locale is 24-hour.
- The two slow tests fit inside their waits when the machine is idle.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`client/src/features/review/ReviewRunsPage.tsx` -> `client/src/features/review/runs/ShowFinished.test.tsx`
(also `RunsTop.test.tsx`), run once with `LANG` unset on server2.

## Fix

- `3c3a6c454e8e4f9253467d2b6f80ad90f93d9598` (page): while the list is a placeholder, the summary shows its skeleton,
  and its word comes from the query that was sent (`active`). The test is unchanged: red before, green after.
- `e7cff90e31377690c3c0fe6355b5171ea6e8aa89` and `bbeb60468bc5169dd0346cab9d307c083eeb976c`: UserAvatar fakes `Date` at
  13:05 UTC in July and wants exactly `14:05` or `02:05 PM` (London, BST). This is stricter than before. Red control:
  with `timeZone` dropped from the formatter, the card printed `01:05 PM` and the test failed.
- `4b4d89dce53176041014e8b94b3eba4394917b8e`: RunsTop's waits use a named 8 s `SETTLE` budget, the same as the
  ReviewRunPage `MOUNT` budget. The row must still land in "yours".
- `9fecfcfb42d572a4849327164ad157b654ff4e64`: C2109_S2 gets 55 s, about twice its slowest measured run.

Not changed: the global `testTimeout`, the 1 s default, shared build files, and impacted-classes.json.

Risk: in the same file on loaded server2, `C2110 S3 adds a Prompt step…` took 18.4 s and
`C2109_S2_compares_the_local_draft…` took 14.1 s. Both are close to 20 s.
In the full suite at `20098db1a8` (load about 37), `review/queue/queueSections.test.tsx`
GH281_a_hidden_section_stays_hidden… timed out at 22.9 s. Alone at load 35 it passed twice, in 10.4 and 10.9 s. It mounts
the page twice and never changes the list query, so the summary fix cannot reach it. It is left for its own task.

## Exemption

none. The ReviewRunPage mount budget
([2026-12-25-review-run-page-first-time-wait.md](2026-12-25-review-run-page-first-time-wait.md)) has the same
slow-under-load cause as the RunsTop wait.
