# CARD-2337 team and facet bundles against master

2026-12-10 · Board `8988ca03-7414-47ad-b0b6-51556c701703` · Card `213763f8-431b-4469-a677-b55de8306804` · Master `300db028cbb5bee3a07d44d5393d5c87a7686a4d`

CARD-2337 is InProgress (High/Normal), external GitHub #175. The public issue is still open, labelled `enhancement` and `status:review`. `gh` is not installed here; the issue body was read from the public page and matches the board card. This pass fetched `origin/master` and compared the card text to that commit. It ran no product build, test, or edit of source.

The four Acceptance bullets are met on that master. One Wanted clause is not: after the repo bundle at the base SHA, path layers selected by glob. The card should stay open for that clause.

`62a314bf8fac6017c1a21ab7a1b3e1e1ceb9b090` (team and facet selection, #175) is an ancestor of master, on top of `f47f20f02a81f6bc2b68ab810c52fd0fc6e609a9` (the org/team/facet/repo stack, #174). File and line references below are that master.

## Acceptance

| Point | Verdict | Evidence |
| --- | --- | --- |
| A repo mapped to team T gets T's checks and prompts; a repo of another team does not. | Met | `ReviewLayerTeams.Mapped` picks the most specific `Review:Layers:RepoTeams` entry (`server/Application/Review/Layers/ReviewLayerSelection.cs:106-142`). The resolver loads that team's bundle only (`server/Application/Review/Layers/ReviewLayerResolver.cs:192-214`). `tests/Antiphon.Tests/Review/ReviewLayerSelectionTests.cs:138-192` maps `acme/widgets` to payments and `acme/ledger` to platform, and asserts the payments prompt and `PAY-0001` are absent from the platform stack. |
| A PR touching only C# gets the `csharp` facet and not the `k8s` facet; the run shows both decisions. | Met | `ReviewFacetSelector.Select` matches production files and records both decisions with file counts (`ReviewLayerSelection.cs:203-254`). The resolver reads only selected facets and stamps every decision (`ReviewLayerResolver.cs:220-275`, `314-316`). `ReviewConfigBundleStamp.Explain` is the intake line (`server/Application/Review/Layers/ReviewBundle.cs:646-658`). Unit witness `ReviewLayerSelectionTests.cs:41-84`. End-to-end witness `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.LayerBundles.cs:77-123` (stamp, skipped facet, intake summary, pack contains the C# prompt and not the k8s prompt). |
| `checks.patch.yaml` in a team bundle disables an inherited check for that team's repos only. | Met | The catalogue parses each non-repo bundle's patch and applies it only for bundles on that run (`server/Application/Review/Checks/ReviewCheckCatalogue.cs:178-201`, `297-303`). `ReviewLayerSelectionTests.cs:183-192` disables `SEED-0002` for payments and leaves it active for platform. |
| A pinned bundle SHA makes the run reproducible; a floating ref is resolved and stamped. | Met | A `Sha` resolves pinned; a `Ref` resolves to the commit the host names and is stamped unpinned (`server/Application/Review/Checks/ReviewSources.cs:48-58`). Later steps re-read org, team and facet bundles at the stamped commit (`ReviewLayerResolver.cs:447-477`). `ReviewLayerSelectionTests.cs:69-97` stamps floating `main` at `FacetsTip` with `Pinned` false and the team bundle at its pin, then moves `main` and shows `LoadAsync` of the first stamp still returns the original prompt. |

Per-path team selection is the same map, not a second gap. `ReviewLayerRepoTeamSettings.Paths` assigns each changed file to the longest matching glob, then one team — the one that owns the most changed files — is the run's team (`ReviewLayerSelection.cs:116-137`, settings comment `server/Application/Settings/ReviewLayerSettings.cs:48-53`). `ReviewLayerSelectionTests.cs:194-199` is that witness. The as-built note records the same rule (`docs/features/012-review-engine/getting-started.md:2742-2743`, `docs/features/012-review-engine/design.md:1526-1531`).

The other Wanted items that the Acceptance bullets do not restate are present in that same stack: one bundle layout (`ReviewBundleLayout`, `server/Application/Review/Layers/ReviewBundle.cs:28-45`), sources as repo/path/sha-or-ref (`ReviewLayerSettings.cs:15-40`), facet order and several facets (`ReviewLayerSelection.cs:248-253`), per-kind merge (checks by id plus `checks.patch.yaml`, models and policy by key, workflow overlays, anchored prompt patches as #176), and the stamp of repo, path, commit, team and facet file counts (`ReviewBundle.cs:450-469`, `646-658`). Instance files stay the org level (`ReviewLayerSettings.cs:9-12`). Moving `RepoReviewerInstructions` into a team bundle is a documented operator step (`getting-started.md:2785-2788`), not a code migration.

## Remaining gap

Wanted item 3 says the repo slot is the base SHA, then path layers by glob. Master reads one repo folder, `.antiphon/review`, at the base SHA (`ReviewLayerResolver.cs:277-297`, `ReviewBundleReader.ReadRepoAsync` at `ReviewBundle.cs:407-435`: the named layer files plus `prompts/**/*.patch.md` and deck prompt files). `ReviewLayerKinds` is only `org`, `team`, `facet`, `repo` (`ReviewBundle.cs:15-22`). Nothing selects a further repo bundle by glob or stamps one after that root. The as-built order stops at the single repo bundle, then run and eval overrides (`design.md:1519-1522`). The 2026-12-07 survey recorded this same absence (`docs/investigations/2026-12-07-backlog-vs-master-top-cards.md`); no later commit on this master adds the reader.

That clause is not one of the four Acceptance bullets, and the card does not name the folder, the glob source, or whether more than one path bundle applies. It is still text on the card, and it is still absent, so the card is not fully met.

The remaining work is `ReviewLayerResolver.cs`, `ReviewBundle.cs`, `ReviewLayerSettings.cs` if the globs are settings, and `tests/Antiphon.Tests/Review/ReviewLayerSelectionTests.cs`. It does not touch `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, or `HostStats*`.

Smallest slice, once the folder and glob source are chosen: resolve one repo path bundle at the base SHA when a changed path matches, and stamp that one bundle after the repo root. One resolver witness. Floor about 10–20 minutes for the red witness and the narrow green run; authoring about 40–70 minutes. Queue, review and landing are separate. No migration.

## Not done, noted

Add one glob-selected repo path bundle, read at the base SHA and stamped after `.antiphon/review`.
