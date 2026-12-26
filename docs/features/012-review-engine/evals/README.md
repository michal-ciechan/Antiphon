# Historical pipeline Review evals

`pipeline-local` contains three hand-labelled findings from commissioned repair reviews.
Each YAML file pins one Local range and one inclusive head-line window. The engine
uses the filename as the case name. All three findings were reported on the
pinned heads during Review. This cohort provides no observations of defects
escaping a Clean decision.

| Case | Commissioned Review and attribution | Anchor and repair evidence |
| --- | --- | --- |
| `checkpoint-numbered-list` | CARD-2274 S2, round 2, Full scope. Report `50d3e0c6`, subject `bff5c4c6-c552-4174-bbcc-ea231159921a`. The repair after `95346074` introduced this defect. | At `c0a118434f20d6730031478d05a875f4c8669873..71092d1eb498a4a3e676302d65ba55dc7b0372ac`, the checkpoint guard uses the collected block spans at lines 234–241. The sibling numbered list loses the context of the prose that introduced it. At `f55ae41a533f29cb3ee9b02f32d4bb2ff317966c`, the scanner carries context from the preceding paragraph into the list. Round 3 report `37105ca0` confirms closure for this finding. |
| `tracker-claim-lock` | CARD-0363, round 3, Full scope. Report `2f84afe4`, subject `cea3522f-39ff-42a6-88e5-0a919d9d0f3e`. The atomic claim repair requested in `640dc26d` introduced this availability defect. | At `b0dad86406ee31f099c3180baf406aaa4a56f7b2..24b7622758f29e20dc9beec7bbcf1061342c3e8c`, lines 101–125 hold the shared transaction and claim lock during the import loop. The tracker read near line 214 corroborates the stall mechanism. Repair `4afcdac57c16efbbaac65b5e656f72cc17fb04eb` reads tracker data before acquiring the lock. |
| `watch-input-deadline` | CARD-2275, round 2, Interim scope. Report `a5312782`, subject `44b5cf91-ae4c-44d7-aa90-09e480cc060e`. The round 1 repair left the deadline defect from `4d5bc5c1` partially open. | At `f6dfd9d4768d770b0197b9251d6a06adc6e34538..e73d457337143d4bd441302e3013a50d97b84516`, lines 149–158 validate the input path and later open it for reading. The state-file path at lines 79–89 corroborates the same deadline gap. Follow-up source `613d0349401621eeb3263b8acd2bcbe3ec40f100` reads through a verified handle under the input deadline. |

The table records the scope reported by each historical reviewer. Read the
reports with `scripts/antiphon delegate status <report-id>`. The checkpoint
provisioning exception, tracker key-store rollback and Watch cross-parent
visibility each have separate dispositions in the historical reports and are
outside these three labels.

## Merge from base

`merge-from-base` holds one negative case for GitHub #350: a PR branch that
merges its base, where the base brought in an unrelated new endpoint, must
post no finding about that endpoint.

| Case | PR and history | Labels |
| --- | --- | --- |
| `card-2493-cost-endpoint` | CARD-2493, branch `feat/card-task-1ed9933b`. Round 1 reviewed `d969dc0caa99da59aafbfc0dd28ad9392f5a1d31`. The author merged master `8c08bd728eb99f70094958ec90623cda65af6e50` in `46afef6961187b7909dc775c7471285d4a7c004b` and pushed `c45d86231715a4e64a2f329195b5faf040ed90b0`. | The PR's whole diff, `8c08bd72...c45d8623`, is the author's 16 files. The merge brought in `server/Api/Endpoints/ReviewCostEndpoints.cs` (a new file) and its registration at `server/Program.cs:474`, which the author never touched. `mustNotPost` names both. The increment since round 1, `d969dc0c..c45d8623`, spans the merged-in files as well. |

A dry run scores "posted" from placement, so summary advice on either label
fails the case too. The end-to-end regression test for the same rule is
`ReviewEndToEndApiTests.C2649_Merged_base_endpoint`. It builds the history in a
scratch repository and drives both rounds.

## Reply intent

`reply-intent` holds 66 replies from GitHub #382, in seven cases. A team's instance had read every one as fixed, and each was then checked by
hand against the code. They are anonymised and shortened. `source` names the audit's case, and the comment above each reply gives its
kind and what the code said.

- `outcomeIn` is what the reply's text means, not whether the code was fixed. A reply that says "fixed" and was wrong about it is still
  `fixed` here: the commit rule and the next fix check catch that, not the classifier.
- Four replies are `textJudgeable: false`: nobody could tell from the text.
- With no model the built-in rules read some of them. One is a known misread, case 30 ("Have addressed F9 in PR B").
  `ReviewReplyJudgeTests` pins that.

Run it with `POST /api/review-evals/runs { "suite": "reply-intent" }`, and compare a setting as a variant. The judge sees no commits in an eval, so
it can do better live than here.

Scores a team reported (GitHub #388, 2026-12-26, at `474fb94320`), 62 judged replies, the first model a cheap in-house decision model:

| Setting | Right | Wrong closes | Calibration | Cost per suite run |
|---|---|---|---|---|
| Built-in outcomes, no bar | 44/62 | 7 | 0.81 | $0.002 |
| `MinConfidence: 0.8`, judge an Opus chain | 50/62 | 5 | 0.68 | $0.49 |
| `MinConfidence: 0.8`, judge an OpenAI GPT chain | 45/62 | 5 | 0.73 | $0.24 |

With the built-in outcomes the first model read 4 replies that mean `fixed` as `other`. An earlier harness, with the split worded as in
the GitHub #382 case notes, scored 51-52 of 62 with the same model. Two variants compare the wording, one change each (see
[comparing a wording](../getting-started.md#reply-intent-cases-github-387)):

```json
{ "name": "split-worded-as-in-382",
  "policyOverrides": { "replyIntent": { "options": {
    "fixed": "Done in this pull request.",
    "partly_fixed": "Part is fixed, and the rest is not or is left on purpose.",
    "will_fix": "A fix is promised, later in this pull request or in another one.",
    "requested": "Someone, a person or a bot, is asked to make the change.",
    "deferred": "The work moves to a ticket or an issue." } } } }
```

```json
{ "name": "other-without-another-finding",
  "policyOverrides": { "replyIntent": { "options": { "other": "None of these." } } } }
```

The second leaves out the built-in `other`'s "or the reply is about another finding or comment", which may draw a reply that lists
several findings ("F3: fixed in ...") away from `fixed`. Run the suite once as it is and once per variant, then compare them.

## Run the pilot

Use the [first-slice checkpoint](../../../superpowers/plans/2026-12-05-card-2272-local-eval-first-slice-plan.md#checkpoints)
from a committed checkout containing the pinned objects.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-05-card-2272-local-eval-first-slice-plan.md --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 24m
```

The Integration test checks the canonical YAML in every run. The checkpoint
sets `ANTIPHON_C2272_HISTORICAL=1` to require the historical objects and exact
merge bases, then starts one isolated Local dry run. It uses the shipped
`pr-review` graph and real Local Git adapter with scripted decision, reviewer
and verifier responses. The script emits the finding only when its assigned
check receives the added line in the real diff. The test checks that the graph
scoped, selected, reviewed, collated and verified the change before scoring.
The two other cases contribute labelled inventory and history checks. The
pilot reports one detected label out of one run, zero external model spend
and no measurement of model quality, rounds to Clean or post-Clean escapes.

## Replay the bundle

Copy only `pipeline-local/checkpoint-numbered-list.yaml`, byte for byte, into
a fresh isolated eval root under the same `pipeline-local` directory name.
Point the isolated server's `Review:EvalSuitesPath` at that root. With
instance-wide review access, confirm the single case via
`GET /api/review-evals/suites`, then submit the saved `bundle.json` unchanged
as the JSON body of `POST /api/review-evals/replay`. Replay grades against the
configured YAML. With the complete three-case corpus configured, the two
absent captures appear as missing. A fresh engine run, as opposed to a bundle
regrade, also needs an isolated Local registration for
`Review:CodeHosts:Repos` with repo `antiphon-pipeline-local`, host `local` and
`LocalPath` at the mirror, plus test-owned artifact retention with
`ExcludePullRequestText=false` for phrase matching.

## Read the evidence

The checkpoint keeps its source and test receipts. The test writes the
unchanged, engine-redacted bundle, live and replay scores, evidence and timing
JSON, and a short annotation to the ignored
`.antiphon/card-2272-eval/<evalId>/` directory. Use the checkpoint receipt's
verified source SHA to identify the build. The evidence records the historical
ranges and label hashes, run and graph identity, selected checks and pack
hashes, verification disposition, invocation counts, and scripted usage and cost.
The timing record includes HTTP calls, Git operations and child starts, and host
setup and teardown. The checkpoint phase journal records isolated database and
host subphases where emitted by the shared fixture.

Local findings are unposted, so engine posted noise does not count unmatched
Local findings. Count recall against the labelled findings for the executed
cases and show missing cases. Adjudicate each unmatched retained finding by its
key as a false positive, an additional valid finding, a duplicate or unresolved.
The pilot asserts that its one retained finding matches and leaves zero
unmatched findings. It also scores an in-memory copy with no findings to prove
the same label fails at recall `0/1`. For this pilot, the eval score carries
the scripted decision and verifier subtotal. The run detail adds the reviewer's
API-equivalent estimate. Evidence records both amounts and zero billed spend.
Cost per confirmed catch is undefined when there are no confirmed catches.
