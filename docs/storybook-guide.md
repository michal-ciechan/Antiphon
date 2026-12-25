# Storybook for beginners

Storybook shows Antiphon's screens one at a time, with made-up data. You do not need the server, a database, a login or the internet.
Nothing you click in it changes anything real.

![Storybook with the sidebar on the left and a story on the right](screenshots/storybook-guide.png)

## Start it

You need Node.js 20 or newer (`node --version` tells you).

1. Open a terminal in the Antiphon folder.
2. Go into the client folder:

   ```
   cd client
   ```

3. The first time only, and again after a pull that changes `package-lock.json`, install the packages. This step needs the internet:

   ```
   npm ci
   ```

4. Start Storybook:

   ```
   npm run storybook
   ```

5. Wait until the terminal shows a `Local:` address, then open **http://localhost:17209** in any browser.

Leave the terminal open while you look around. To stop, press **Ctrl+C** in it.

On the Windows desktop the AppHost already runs Storybook, so just open the address.

## Find things

The left side is a list of screens. Click a name to open it. Press **Ctrl+K** (**Cmd+K** on a Mac) to search.

| Look under | For |
|---|---|
| **Suggestions / Start here** | Changes waiting for your final yes or no, each before and after on the real screen |
| **Suggestions / Ask people** | The same changes for others to compare, without being told which version is new |
| **Grill me / Start here** | The first round of design questions |
| **Pages** | Whole pages: home, inbox, boards, agents, settings |
| **Review** | Everything about reviews: the list, one run, findings, decisions, transcripts, statistics |
| **Agents** | What an agent shows: status, transcript, messages, set-up |
| **Scenarios** | The app as a story, step by step, for one person with one job |
| **Proposals** | Older design ideas. These are not the real app |

Useful keys: **Alt+S** hides the sidebar, **Alt+F** goes full screen, **Alt+A** shows a panel for changing a
story's settings, which most stories do not have.

To see a phone: click **Viewport size** in the toolbar (the last icon on the left) and pick a device.

On review stories, the purple bar at the top changes who you are. **Viewing as** Hugo shows what a reviewer sees, Alice what an author sees.
**Reset data** undoes your clicks.

## Review the suggested changes

1. Open **Suggestions / Start here** and click a change.
2. Flip between **Before** and **After**. Both are the real screen, so you can click around in them.
3. Choose **Use it**, **Change it** or **Keep today's**, and say what to change.
4. Press **Copy my answers** on the first page and paste them to Claude.

Your answers are saved as you click, in `.antiphon/storybook-answers` in your home folder. They survive a reload, a restart and another
browser on the same computer, and Claude can read them there. The page shows the exact file. If it says "Saved in this browser only",
Storybook's server did not take them: copy them before you close the page.

None of it is live until then. To walk through the whole app with every change on, click the lightning button in the toolbar and pick
**All suggestions**.

To ask other people, send them to **Suggestions / Ask people**. Their picks open as a GitHub issue. Count them with:

```
scripts/antiphon ux-votes
```

## Add a suggestion

For an agent whose task changes how something looks or where it sits ([the rule](orchestration-loop.md#ui-suggestions)):

1. Put the new look behind `useSuggestion('<id>')` from `client/src/shared/suggestions.ts`. The app turns no switch on, so it
   stays as it is today.
2. Add an entry with that `id` to a file in `client/src/stories/suggestions/entries`, one file per area (fields in
   `registry.ts`): what was asked, what changed, and the stories of the real screen, with `phone: true` when phones matter.
3. For a matter of taste, add two to five versions, each with its own id and entry.
4. Check Before and After under **Suggestions / Start here**, then stop and name the story.

Once a version is chosen, a second task makes it live and deletes the old look, the switch, the other versions and the entry.

## Only want the design questions?

They also come as one file that opens without Storybook, even from a USB stick or on a plane:

```
npm run grill
```

It prints the path of `client/dist-grill/index.html`. Double-click that file. Your answers stay in that browser. The last page, "Your
answers", has a button that copies them, so you can paste them to Claude.

## When it goes wrong

| You see | Do this |
|---|---|
| `command not found: npm` | Install Node.js 20 or newer, then open a new terminal |
| `Missing script: "storybook"` | You are in the wrong folder. Run `cd client` first |
| `storybook: command not found` or `Cannot find module` | Run `npm ci` |
| It says port 17209 is taken and offers another | Storybook is already running. Answer no and open http://localhost:17209 |
| A story is blank or red | Reload the page. If it stays, read the red text: it names the file. Other stories still work |
| A new story is missing | Reload the page. If it is still missing, stop with Ctrl+C and start again |

## Take pictures of it

You need Storybook running, and a second terminal, also in `client`:

```
npx playwright-core install chromium     (first time only, needs the internet)
npm run cdp-browser                      (leave this running)
```

Then, in a third terminal:

```
SCREENSHOTS_OUT=/tmp/shots npm run screenshots -- review-queue
```

This saves a picture of every story whose id contains `review-queue` in `/tmp/shots`. Without `SCREENSHOTS_OUT` it replaces the
pictures kept in `docs/ui-screenshots`.

For adding stories, one-page screenshots, and how the pictures are used on pull requests, read
[ui-screenshot-testing.md](ui-screenshot-testing.md).
