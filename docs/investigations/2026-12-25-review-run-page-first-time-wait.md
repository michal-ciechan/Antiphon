# Why missed: the first-time review page test waited one second for a page mount

Impact run 0c6601c5 (pin `66d8be764b`, group client/all, 3026 of 3027 passed):
`client/src/features/review/ReviewRunPage.test.tsx`, "the first time, it tells the whole story".
`findByText('Your first time here.')` gave up after the default 1 s wait. The test ended after 1235 ms, with the desktop
under full load.

## Cause

The test was slow under load, and the page has no race. On the fake review API every call answers after 250 ms. The
since tab needs the run and the viewer, and then the visit, so that is two calls in a row. Until all of them answer it
shows a skeleton. The whole page also renders in jsdom. A probe watched the since tab on server2 at load 25 to 35 on
24 cores. It saw the skeleton change once, straight to "The story so far / Your first time here." There was no wrong
or empty line first. That took 2.2 to 4.8 s from render. The tab bar appeared after 1.1 to 3.2 s. The first test in a
worker is the slowest.

The five-tabs test already waited 8 s for the same since tab. The first-time test waited the default 1 s, and so did
the findings-link and old-address tests, which wait for the tab bar.

## Introducing commit

`63362361e2b95b7a98263b4636077638d07c2e5d` (feat(review): a review opens on what is new since you were last there).
It added the visit call ahead of the since tab and the first-time test with the default wait, and it gave the 8 s wait
to the five-tabs test only.

## Why it passed review and the ordinary runs

Without load the chain fits in 1 s, so the test passes on an idle machine. Only a loaded run goes past the wait.
On loaded server2, 7 of 8 runs of this file alone failed at `6b8fcd0f48`.

## Fix

The fix is commit `22bc70b06ead5c74684b0681ad534eeb74414e3d`. All four waits for the page to mount use one named budget,
`MOUNT` (8 s, the value test 1 already had). The first-time test waits for the since tab. That tab is drawn only once
its data is in. The test then checks the tab's text at once. If the page showed wrong text first and corrected it
later, that check fails. `findByText` would have accepted the late text.

Red controls (scratch edits, not committed):

- The fake at 600 ms a call made the old test fail, and the new file passed 4 of 4.
- In the second control the page drew the since tab before the visit answered, which is wrong text first. The new
  first-time test failed on its immediate check.

The global `testTimeout` and the 1 s default were not changed.

## Exemption

none. When a test waits for a page mount on the fake review API, it needs the mount budget and not the 1 s default.
