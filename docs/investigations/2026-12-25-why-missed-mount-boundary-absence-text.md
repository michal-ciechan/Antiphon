# Why missed: mount-boundary absence text

CARD-2732. Found by scouting run 6edeecd8 on server2 at 6b8fcd0f48, not by an rc chunk. One note covers the card's three findings because they share a cause: each check assumed the desktop host.

## Introducing commit/card

introducing commit/card:

- Product fault: 94c50194657b62399aec1f0bce4368f204013291 (CARD-0527) added `InspectRepositoryAsync` with an exact match on Git's "(or any of the parent directories): .git" text. On 2026-11-29, ac35c484973fa297559802533b241bdaa0605aee taught `GitRepositoryProbeCache.IsAbsent` the "(or any parent up to mount point ...)" form. It left the older copy of the rule in `InspectRepositoryAsync` unchanged.
- C487_G044: 75d96a8c7d9a0252ffcaf9f9f05fb98536ed6a0b (S15 NightlyTests in C#) runs the case through `OwnedLauncher`. Since 407afd5992c0272ad146179c8ee51a25be633fcf, `OwnedLauncher` throws `PlatformNotSupportedException` off Windows.
- RunnerRestartOsTests: 703fb36b404d4d4d44bcc4ebe2d57da977d25d8a (unit 30) added the `IdsByName(<own name>)` assertion with no platform guard.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- Not traced. All three changes were reviewed and verified on the Windows desktop. A Windows selection cannot show any of these causes.

## Outside the selection

why the failing test was outside that selection (lane/category/path):

- Lane: Linux in a container. The `nonrepo` case goes red only when the scratch path crosses a mount point. On server2 the container's `/tmp` is a bind mount; on the desktop the temp folder is on the system volume.
- Category: Integration.
- Path: `server/Application/Services/GitWorkspaceService.cs`.
- The other two need only Linux. No Linux selection held them before the scout.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`server/Application/Services/GitWorkspaceService*.cs`, `server/Application/Services/GitRepositoryProbeCache.cs` -> `/*/*/GatedCommitServiceTests/Repository_inspection_distinguishes_explicit_negatives_from_failures*`

That case now has a `mount-boundary` variant that feeds the mount-point text through the override seam. It is red before the fix on every host, Windows included. `InspectRepositoryAsync` and discovery now share the single `IsAbsent` rule, so the two copies cannot drift apart again.

## Exemption

No earlier note covers the same cause.
