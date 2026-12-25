# Why missed: fourth Review refusal on the CARD-0544 fixture

rc29 qualification run daa6eec6, pin 63a383cebb41. Twelve tests that passed on rc27 run 9d694af1 fail on origin/master 13d9afaf8fcecf49feeca80563b4a6c44e21920b with 409 review_round_limit. C544World puts several independent Reviews on one card. CARD-2152 refuses the fourth when the goal declares no round. The guard is unchanged by this fix. FinalReview and InterimReview now declare round 1.

## Introducing commit/card

introducing commit/card: fa181e3a99715a3340578eea9715cde8378d832d (CARD-2152)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- 95fd94d0-682e-43fd-9790-286e426c533a, commissioned Final, ordinaryScopeCompleted Unknown (Found). Selection at d3925e634147f269b001c310caa1cad56ccfccd1: CP-1 red witness 2 failed at 4fd30f207f4f83e2a23f84899f947381ec901b05; CP-2 AgentTaskCardBindingTests closed methods 7 passed; CP-3 ReviewRoundsPolicyTests 38 passed; AgentTaskCardBindingTests class 26 passed.
- c3fcb7bb-9c71-4934-a9fa-68726104aac1, commissioned Final, ordinaryScopeCompleted Full, reviewedSourceClean true, evidence d2468292-5295-42db-9303-3658a1f1ba3f, reviewed tip dbecad2a1998e3df81d4e3906ce235ee4c104358. Round 2 range d3925e634147f269b001c310caa1cad56ccfccd1..dbecad2a1998e3df81d4e3906ce235ee4c104358. Selection: CP-crlf-policy 39 passed, CP-crlf-binding 7 passed.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Integration, Slow for TurnEndGapRestartDeliveryTests, Integration for the other three. Paths tests/Antiphon.Tests/Application/TurnEndGapRestartDeliveryTests.cs, VerificationRoundSettlementTests.cs, InterimVerificationPolicyTests.cs, ReviewEvidenceSettlementTests.cs, through tests/Antiphon.Tests/TestHelpers/C544World.cs. The closed rows are the guard's own binding and policy tests. They never settle four Reviews on the shared CARD-0544 card.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`server/Application/Services/ReviewRoundGuard.cs` -> `/*/*/(TurnEndGapRestartDeliveryTests*)|(VerificationRoundSettlementTests*)|(InterimVerificationPolicyTests*)|(ReviewEvidenceSettlementTests*)/*`

## Exemption

same cause as an already written note: none
