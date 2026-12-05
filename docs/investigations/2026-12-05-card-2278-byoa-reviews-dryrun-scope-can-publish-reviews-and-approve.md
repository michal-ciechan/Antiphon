# CARD-2278 — BYOA dry-run scope can publish reviews and approve

**Confirmed at `2a09b97083b74d4b5d149d2f96242821403aa41a`.** The BYOA route table
authorizes publication as a dry run. The handler uses that same authorization
for a request that includes approval. Both actions use Antiphon's configured
code-host credentials. This is a write-integrity defect within the repositories
already visible to the key's owner.

## Mechanism

1. The middleware verifies the key, takes its scopes and repository claims from
   authentication, and resolves a scope using the HTTP method and
   `Request.Path`. The query is outside that decision. The rule for
   `POST /api/review-runs/{id}/publish-dry-run` requires `reviews.dryrun`.
   That scope matches directly, and `reviews.write` also implies it.
   [Key authentication](../../server/Api/Byoa/ByoaKeyAuthenticationHandler.cs#L36-L62),
   [middleware](../../server/Api/Middleware/ByoaKeyMiddleware.cs#L30-L51),
   [route table](../../server/Application/Core/ByoaRouteScopes.cs#L58-L69),
   [scope grants](../../server/Application/Core/ByoaScopes.cs#L83-L118).
   Git history attributes the rule to the original BYOA implementation,
   `cc773a820292ee51d02c88e038958b020546d16f`.
2. The handler binds a nullable `approve` and passes `approve == true` into
   `PublishDryRunAsync` without a second scope check. Its repository metadata
   admits a signed-in repository viewer to this endpoint and the service
   checks the run through that viewer's scope before publishing. The adjacent
   create-run handler already demonstrates request-dependent BYOA scope
   enforcement for an operation that can write.
   [Publish handler](../../server/Api/Endpoints/ReviewRunEndpoints.cs#L343-L345),
   [repository admission](../../server/Api/Middleware/ReviewSignInGateMiddleware.cs#L28-L39),
   [run scope](../../server/Application/Review/ReviewReadScope.cs#L38-L40),
   [scoped lookup](../../server/Infrastructure/Data/ReviewStore.cs#L16-L37),
   [create handler](../../server/Api/Endpoints/ReviewRunEndpoints.cs#L146-L153).
3. Publication requires a visible, settled PR dry run with a nonempty recorded
   review for the current PR head. Under the run's PostgreSQL write lock, the
   service posts the review body and recorded inline comments if they have
   yet to be posted. It saves the `published` record and finding thread
   links before starting the approval transaction. Approval requires the
   explicit flag, host capability, and a recorded, unpublished approval for
   that head. The second transaction rechecks the run and saves
   `published-approval` after the host accepts the write. The GitHub adapter
   sends `COMMENT` and `APPROVE` using the configured installation credential
   or PAT. The eligibility checks are independent of the BYOA write scopes.
   [Publish service](../../server/Application/Review/ReviewService.cs#L700-L766),
   [eligibility](../../server/Application/Review/ReviewService.cs#L779-L806),
   [row lock](../../server/Application/Review/Execution/ReviewWalk.cs#L161-L162),
   [GitHub review](../../server/Infrastructure/Review/GitHubCodeHost.cs#L321-L332),
   [GitHub approval](../../server/Infrastructure/Review/GitHubCodeHost.cs#L711-L714),
   [host authentication](../../server/Infrastructure/Review/GitHubCodeHost.cs#L1189-L1196).

## Evidence

The Linux command below ran against the clean assigned revision. The
parameterized case at line 65 expects `reviews.dryrun` for this route. The
shared assertions at lines 77–82 require the route to allow a key holding
only the expected scope. This measures the current authorization decision.
[ByoaScopeTests](../../tests/Antiphon.Server.Core.Tests/Application/ByoaScopeTests.cs#L60-L83).

```sh
scripts/antiphon build-slot --label card-2278-byoa-scope-evidence -- dotnet run --project tests/Antiphon.Server.Core.Tests -- --treenode-filter '/*/Antiphon.Tests.Application/ByoaScopeTests/Resolve_names_the_scope_each_route_needs'
```

Task `41fa3838` command transcript, lease `d3f0f3bb-50b3-4516-b18c-077683a22819`,
exit 0, 101 seconds held:

```text
total: 14
failed: 0
succeeded: 14
skipped: 0
duration: 725ms
```

The existing approval integration test passed on Linux against the real
endpoint with a scripted code host. Its assertions observed zero host writes
during the dry run, then HTTP 200, one review, one approval at the recorded
head, and zero merges on publication. A repeat returned 409 and left the host
counts at one review and one approval. The adjacent inline-comment test,
inspected in source, asserts the posted body and the persisted thread link.
The approval fixture uses a regular viewer. The BYOA authorization gap is
reconstructed from the scope test, middleware and handler above.
[Approval test](../../tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.PublishDryRunClaim.cs#L27-L57),
[scripted host registration](../../tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.cs#L455-L475),
[inline comment test](../../tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.PublishDryRun.cs#L17-L42).

```sh
scripts/antiphon build-slot --label card-2278-publish-fixture-build -- dotnet build tests/Antiphon.Tests
scripts/antiphon build-slot --label card-2278-publish-approval-evidence -- dotnet run --no-build --project tests/Antiphon.Tests -- --treenode-filter '/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/A_clean_dry_run_stops_at_the_merge_gate_and_can_publish_the_recorded_review_and_approval' --report-trx --report-trx-filename card-2278-publish-approval.trx
```

Build and test both used `24c6060680c882f54150c2756ce79add317a2f7e`, which
differs from the investigated revision only by this report. Build lease
`fb09be5f-fb55-4e99-be73-d6fa4326cbd3` exited 0 with 2,501 warnings, zero
errors and 536 seconds held. Test lease `517686d9-8338-4f7a-a835-59183c8110ba`
exited 0 with 44 seconds held. The local fixture logged a refused connection
to the local Kafka endpoint. Test count came from both the transcript and
`tests/Antiphon.Tests/bin/Debug/net9.0/TestResults/card-2278-publish-approval.trx`:

```text
total: 1
failed: 0
succeeded: 1
skipped: 0
duration: 39s 960ms
```

## Card accuracy and related work

The card correctly describes the route and the incorrect BYOA guidance. Its
approval summary omits the recorded-approval and current-head conditions.
The published scopes catalogue also advertises “preview a publish,” and both
API guides list publication in the dry-run scope. The general Review Engine
endpoint reference correctly describes the external writes. The BYOA
drawer’s one-off **change** preset includes write and dry-run scopes and
lacks approval scope, so the approval gap also affects that preset. The
**read** preset has only `reviews.read` and fails the existing route gate.
[Page context](../../client/src/features/byoa/pageContexts.ts#L51-L58),
[generated guide](../../server/Application/Services/ByoaGuides.cs#L97-L112),
[scope descriptions](../../server/Application/Core/ByoaScopes.cs#L29-L35),
[scope endpoint](../../server/Api/Endpoints/ByoaEndpoints.cs#L29-L35),
[BYOA API guide](../features/014-byoa/api.md#L143-L151),
[Review Engine API guide](../features/012-review-engine/api.md#L22-L27),
[publication reference](../features/012-review-engine/api.md#L350),
[drawer presets](../../client/src/features/byoa/ByoaDrawer.tsx#L15-L22).

Board command transcript for task `41fa3838`: `card get CARD-2278 --board
Antiphon` returned the full card and external issue number #144. The card
discussion returned HTTP 200 with `[]`, and the relationships route returned
HTTP 200 with `{"blockedBy":[],"blocks":[]}`. The complete `card search
'publish-dry-run' --board Antiphon --all` returned CARD-2278, CARD-2277,
CARD-2286 and CARD-2217. The other three card reads establish distinct scope:
CARD-2277 requests UI publication, bulk preview and promotion, CARD-2286
tracks dry-run documentation, and CARD-2217 concerns duplicate writes and
partial failure. The CARD-2217 locking and split saves are already present
at the investigated revision in `ab2814f4d9`. No duplicate was found in
that complete search.

## Blast radius and uncertainties

- The route can post as the configured reviewer and link external comments to
  local findings. Approval can count toward a branch protection requirement if
  the provider accepts it and its policy counts that credential's review.
  Publication has no merge call. No production request or production history
  was used to demonstrate use of the defect.
- Dry-run execution writes the same `DryRunWrites` entries through the
  recording host, and run details read them back. Publication appends to
  that state and writes finding comment and thread references. Live reviews
  also write those references, and finding sync uses them to reply to and
  resolve code-host threads. An authorization refusal must precede the first
  host write, which is in the review transaction.
  Authorization uses the authenticated request's key scopes. The observed
  defect is at admission, independent of a competing update to the run.
  [Recording host](../../server/Application/Review/ReviewDryRunCodeHost.cs#L19-L34),
  [review and finding save](../../server/Application/Review/ReviewService.cs#L718-L743),
  [approval save](../../server/Application/Review/ReviewService.cs#L746-L762),
  [run projection](../../server/Application/Review/ReviewService.cs#L2113-L2116),
  [live review writer](../../server/Application/Review/Execution/ReviewReviewSteps.cs#L750-L766),
  [finding sync](../../server/Application/Review/ReviewFindingSync.cs#L84-L94).
- BYOA audit records the matched scope, path, response status and run ID.
  It does not retain the approval query flag. A route audit entry alone
  cannot establish whether publication approved a PR.
  [Audit handoff](../../server/Api/Middleware/ByoaKeyMiddleware.cs#L61-L108).
- Estimated scope is one small cross-layer repair, roughly 1–3 hours for
  implementation and focused verification, excluding queue time. Activation
  designation is **server** with its published client bundle. The observed
  scope model already stores both required scopes. The card's authorization
  and copy correction needs neither a schema migration nor runner restart.
- The card makes a separate preview optional. A normal run detail already
  exposes recorded bodies via `DryRunWrites`. A dedicated preview contract
  can be decided independently of the confirmed defect and coordinated with
  CARD-2277 if requested. No operator decision is needed to proceed to Plan
  for the stated authorization contract.

## Not done, noted

Plan the card's `reviews.write` publication and additional `reviews.approve` approval contract with accurate BYOA copy. The red witness belongs in `ByoaKeyApiTests` and should require 403 `byoa_scope_required` before any publication for a dry-run-only key or an approval request lacking the approval scope.
