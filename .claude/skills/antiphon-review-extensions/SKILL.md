---
name: antiphon-review-extensions
description: Author or troubleshoot a registered extension and its callers in the Antiphon review engine.
---

Read [HTTP extensions in review workflows](../../../docs/features/012-review-engine/http-extensions.md) for the configuration contract and graph example.

1. Identify the provider repository key and the read-only HTTPS endpoint. Enable that repository on the named instance entry and add the exact endpoint host to the allowlist. Reference the bearer credential by its configuration key.
2. Use GET for a fixed source. Use POST for named workflow evidence and make each declared input a preceding producer. Wire the extension's success route and any continuation route to the intended successors.
3. Choose the failure behavior based on how the downstream step uses the evidence. A node using `onFailure: default` supplies authored JSON and preserves the backend failure in the audit. Treat that value as a fallback when deciding whether evidence is sufficient.
4. Verify with a fake HTTP handler. Check the named arguments and review context, accepted output, and any enabled fallback or cache behavior. During troubleshooting, read the node audit status, `usedDefault`, and `cacheHit` before changing the workflow or endpoint.


For an in-process example, enable the bundled `path_check` for a test repository
and call it with a sample path in the registry test dialog. The guide also
covers template and approval expressions, fix-verifier results, and the active
isolation field for trusted scripts. A workflow `kind: command` node is a different kind, not an
extension: it runs an allowlisted analyzer on the pinned head and starts nothing unless both
`Review:CommandNodesEnabled` and `Review:ScriptExtensionsEnabled` are on.
