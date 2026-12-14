# Registered extensions in review workflows

Instance administrators can register read-only HTTPS sources for specific pull request repositories. Set these keys in the server configuration.

```json
{
  "Review": {
    "ExtensionAllowedHosts": ["catalog.example.invalid"],
    "Extensions": {
      "catalog": {
        "Kind": "http",
        "Url": "https://catalog.example.invalid/team",
        "Method": "GET",
        "Repositories": ["<provider repository key>"],
        "Auth": { "BearerSecret": "Review:Secrets:CatalogToken" },
        "TimeoutSeconds": 10,
        "CacheSeconds": 600,
        "Output": "json"
      }
    }
  }
}
```

Set the bearer value through the normal server secret configuration. Omit `Auth` for public data. Keep credentials out of URLs and response bodies. Extension output becomes part of the stored review run. Configure endpoints that are safe to read during a dry run.

Add an extension node to an existing workflow and route its success to a successor. A Prompt can consume its output through a named input.

```yaml
nodes:
  catalog:
    kind: extension
    run: ext.catalog
    onFailure: continue
  compose:
    kind: prompt
    inputs: [catalog]
    prompt: "Use {{input.catalog}} to summarize the service ownership."
    outputSchema: {summary: string}
edges:
  - catalog -> compose
```

Connect the fragment to the surrounding graph, including a successor for `compose`. The default failure policy stops the workflow. With `onFailure: continue`, the existing workflow routing can use a `fallback` edge and the Prompt sees unavailable evidence after a failed call.

To supply evidence on a remote failure, set `onFailure: default` and add a quoted JSON value to the node, for example `defaultValue: '{"team":"unknown"}'`. The value must fit within 16 KiB and 32 levels of JSON nesting. Timeouts, transport and HTTP errors, and invalid or oversized responses take the success route with this value. The node audit retains the original failure status and sets `usedDefault`. Repository admission, configuration and input failures retain normal failure routing. An instance `OnFailure` override takes precedence over the workflow setting.

Set `Method` to `POST` for a source that takes a JSON request. An extension node can declare up to eight distinct preceding producer IDs in `inputs`. Each producer becomes a named argument with the same structured evidence records available to a Prompt. For example, `inputs: [ticket]` sends the projected ticket records under `arguments.ticket`. An unavailable input fails the node before dispatch and uses the workflow's failure routing.

The POST body contains `arguments` and `context`. Context contains `repositoryKey`, `pullRequest`, `baseSha`, `headSha`, and `round`. The total body limit is 16 KiB. Use POST endpoints that perform read-only operations, since dry runs and repeated review attempts can send the request. GET continues to call the configured fixed URL and requires an empty argument map.

HTTP calls use the configured URL and an exact host allowlist. The client uses HTTPS on its default port and disables redirects. Responses must be valid JSON or UTF-8 text, according to `Output`, and fit within 16 KiB. The timeout is configurable from 1 to 30 seconds. The run's node output records the registered name, an argument hash, latency and result status alongside any accepted value.

Set `CacheSeconds` from 1 to 3600 to reuse successful responses during and across runs in the same server process. Omit it or use zero to disable caching. The cache holds up to 256 responses and keys them by extension configuration, named arguments and the full review context, including the repository and head SHA. Admission and credential checks precede cache lookup, and hits set `cacheHit` in the node audit. Concurrent misses can each call the endpoint.

Set `Schema` to a JSON-encoded string in instance configuration. For example, a catalog response can use this setting.

```json
"Schema": "{\"type\":\"object\",\"properties\":{\"team\":{\"type\":\"string\"}},\"required\":[\"team\"]}"
```

The local [JSON Schema](https://json-schema.org/draft/2020-12/json-schema-validation) subset supports boolean schemas, single primitive `type` values (`object`, `array`, `string`, `number`, `boolean`, `null`), `properties`, `required`, `additionalProperties`, and `items`. Invalid schemas and unsupported keywords fail configuration before dispatch. Text output is evaluated as a JSON string. A schema mismatch records `schema-mismatch`, discards the response, and follows the node's failure policy. The workflow's authored `defaultValue` remains an independent fallback. Only accepted responses are cached, and changing the configured schema invalidates reuse.

## Owner fallbacks

Add `extension:<name>` to `Review:Owners:Fallbacks` or the repository's
`Review:Owners:Repos:<owner/name>:Fallbacks`. CODEOWNERS at the base commit takes precedence.
The extension uses the repository's canonical provider key for admission and sends the repository
slug as the sole named argument, `repo`. Context identifies the base SHA, with no PR number or head
SHA and a round of zero. Set `Method` to `POST` for an HTTP owner resolver.

Return JSON such as `{"owners":["@acme/platform","alice"]}`. An empty or malformed result, a
failed call, or a missing canonical repository identity advances to the next configured fallback.
Intake records the owner source and extension call metadata. Trigger evaluation resolves the
fallback once for unmatched paths in a snapshot. Each new snapshot rechecks registry admission
and honors the extension's configured result cache.

## Identity resolver

A registered extension can map a trusted proxy's admitted identity (such as `first.last`) to a code-host
login, in place of `Review:Identity:ResolverUrl` (CARD-2225). It needs two settings:

```json
{
  "Review": {
    "Identity": { "ResolverExtension": "directory" },
    "Extensions": {
      "directory": {
        "Kind": "http",
        "Method": "POST",
        "Url": "https://directory.example.com/review/login",
        "AllowIdentityResolution": true
      }
    }
  }
}
```

`AllowIdentityResolution` is an instance-scoped grant on the extension. It is separate from
`Repositories`: the grant admits only identity lookups, and a repository entry never admits one. An
identity lookup sends the named arguments `identity` and `host` only, with a context that has no
repository, pull request or SHAs and a round of zero. Use `POST`, because the call has arguments. The
lookup keeps the registry's other checks: the allowed host, `InputSchema`, `Schema`, the 16 KiB
request and response caps, and backend selection.

Return `{"login":"first-last"}`, or JSON `null` (or `{"login":null}`) for an unknown identity. A
`Schema` that requires an object rejects the JSON `null` miss, so return `{"login":null}` or leave
`Schema` unset. A blank login or any other shape is a failure, not an answer.

Only the trusted-proxy path calls the extension, once per request, before authentication. The audit
actor and the review viewer use that one answer. A default viewer, GitHub or OIDC sign-in, a BYOA key
and a background actor never call it. When `ResolverExtension` is set, the URL resolver is not called
on any path. A saved login and `Overrides` still come first, and `Rule` and the identity unchanged
still come last. The call shares `ResolverTimeoutSeconds` (2, capped at 5). A failure or a timeout
keeps the last good answer from the same extension and grant, otherwise it falls back for that
request only. The extension is then left alone for 30 seconds. An aborted request is neither a
failure nor an answer. Changing `Review:Identity`, the extension's configuration or its grant starts
a new authority. Answers and the back-off from the old authority are discarded, and so is a late
reply to a call that started before the change. Withdrawing the grant refuses at once, even while an
answer is still cached. Each call logs the extension name, argument hash, latency, status, cache hit
and isolation, and never the identity, the login or an error message. A successful mapping has
`loginSource` `extension`.

## MCP tool extensions

Enable MCP at server startup with `Review:McpExtensionsEnabled`. It defaults to false. Register a named Streamable HTTP server and an extension bound to a single tool.

```json
{
  "Review": {
    "McpExtensionsEnabled": true,
    "McpAllowedHosts": ["catalog.example.invalid"],
    "McpServers": { "catalog": "https://catalog.example.invalid/mcp" },
    "Extensions": {
      "owners": {
        "Kind": "mcp",
        "Server": "catalog",
        "Tool": "get_owner",
        "Repositories": ["<provider repository key>"],
        "TimeoutSeconds": 10
      }
    }
  }
}
```

Use `run: ext.owners` and declare upstream `inputs` as for HTTP. Workflow validation resolves the configured extension kind. Runtime checks the repository and exact HTTPS host allowlists, then sends the named evidence arguments to the configured tool. Use a tool safe to call on dry runs. The MCP SDK uses the 2025-11-25 handshake over Streamable HTTP, with redirects, cookies, proxies, and standalone GET streams disabled. The endpoint must return a finite response to each request. The call uses one deadline from 1 to 30 seconds.

The backend admits up to 16 KiB of named arguments and 16 KiB of output, with a 32 KiB cap per MCP wire response. It returns structured content when available and otherwise returns the JSON content-block array. The registry applies the optional `Schema` and the workflow records the same extension name, arguments hash, latency, and status as for HTTP. Tool errors record `tool-error` and can use the existing failure routes. MCP calls currently have no response caching or bearer configuration.

## Script extensions

Enable the script backend at startup with `Review:ScriptExtensionsEnabled`. It defaults to false. Set `Kind` to `script` and configure `Executable` as an absolute path that also appears in `Review:ScriptAllowedExecutables`. Use `Arguments` for an explicit argument array, such as the absolute path to an administrator-owned program passed to its runtime. Paths in Windows configuration use backslashes. Use `Repositories`, `TimeoutSeconds`, and optional `Schema` as for other extensions.

The child starts without shell interpretation in a fresh temporary working directory. It inherits only the environment variables named in `Review:ScriptEnvironmentAllowlist`. Allowlist only non-secret runtime variables. The node sends `arguments` and review `context` as one JSON value on stdin and expects a single JSON value on stdout. The request, stdout, and stderr each have a 16 KiB limit. Stderr is discarded. A timeout or oversized stream requests termination of the running process tree. A nonzero exit records `process-error`, and an empty temporary directory is removed after the call.

### Script isolation

Set `Review:Extensions:<name>:Isolation` to `none`, `job-limits`, or `sandbox`.
Existing configurations use `none`. Every mode uses explicit arguments, bounded
JSON pipes and a scrubbed environment populated from the administrator's allowlist.
Use administrator-owned runtimes and scripts in all modes.

On Windows, `job-limits` starts the process inside a Job Object with a 512 MiB
commit limit, one active process, a CPU-time budget equal to the extension
timeout, and kill-on-close. The launcher gives the process only its three
standard pipe handles. `sandbox` also uses a privilege-stripped, low-integrity
token. That token limits writes to higher-integrity objects. It can still read
resources available to the service account and use the network.

On Linux, `sandbox` requires an absolute `Review:ScriptBubblewrapExecutable`.
Bubblewrap uses separate namespaces, including the network namespace, and a
fresh filesystem with private scratch space at `/work` and `/tmp`. It mounts the
configured executable and each absolute `SandboxReadOnlyPaths` entry read-only
at its original path. Include any loader, libraries, runtime or script files the
program needs. Use a bubblewrap build that supports `--disable-userns` and a
host that allows the required namespaces. Linux supports `none` and `sandbox`.
A requested mode that cannot start fails the call. The audit records the active
mechanism as `none`, `windows-job`, `windows-job-low-integrity` or
`linux-bubblewrap` when a process starts.

### Command nodes

A workflow `kind: command` node (CARD-2424) uses the script launcher for a different
call: an analyzer run against a detached worktree of the iteration's pinned head.
It is not an extension and has no `Review:Extensions` entry. It starts nothing
unless `Review:CommandNodesEnabled` and `Review:ScriptExtensionsEnabled` are both
true. Both default to false. The command flag is checked first, with no checkout
and no process; turning the script flag on does not turn command nodes on. A node
that is well formed still validates while the flags are off, so turning a flag off
stops the next launch without editing the graph. An omitted `onFailure` continues.

The node's `executable` must be an absolute path in `Review:ScriptAllowedExecutables`
(checked when the node runs, since the allowlist can change without a graph edit).
Its `arguments` are a list of at most 16 strings, each at most 512 characters and
4 KiB of UTF-8 in all, passed as an argument list with no shell. `{headSha}` is the
pinned head; `{checkout}` and `{scratch}` are the paths the child sees. Any other
`{...}` is a validation error. A `command` or `shell` string, and a `runner` or
`label` param, are validation errors (runner placement is CARD-2216).

The checkout is cut by the same detached-worktree path the one-shot reviewers use,
from the mirror under `Review:Agents:MirrorRoot`, fetching `refs/pull/<n>/head`
when the commit is missing. The fetch credential stays in that git process's
environment and is never part of the command call. The worktree is removed after
the call. A missing repository path is `checkout-unavailable`; a failed checkout,
including a PR that moved, is `checkout-failed`, and no process starts.

Isolation is server configuration, `Review:CommandIsolation`, default `sandbox`. A
node cannot choose a mode. `none` is refused (`isolation-unavailable`) before any
checkout, even though script extensions still allow it. A mode that cannot start
(`job-limits` on Linux, `sandbox` without an absolute, existing
`Review:ScriptBubblewrapExecutable`) is `isolation-unavailable`, with no fallback to
`none`. On Linux, `sandbox` keeps `--unshare-all` (no network) and the private `/tmp`,
binds the worktree read-only at `/work/checkout` and makes it the working directory.
Nothing above the worktree, including the main git directory, is bound.
Besides the worktree, only the executable itself is bound (read-only, at its own path); there
is no read-only path list for command nodes yet, so under bubblewrap the executable must not
need shared libraries or a runtime outside that bind.
`{checkout}` is `/work/checkout` and `{scratch}` is `/tmp` there.

The child environment is cleared and filled only from
`Review:ScriptEnvironmentAllowlist`. For command nodes only, an allowlist that names a
credential-shaped variable fails the call with `invalid-configuration` and starts
nothing: `GH_TOKEN`, `GITHUB_TOKEN`, `GITHUB_PAT`, `GIT_ASKPASS`, `GIT_CONFIG_COUNT`,
`GIT_CONFIG_KEY_*`, `GIT_CONFIG_VALUE_*`, `GIT_CONFIG_PARAMETERS`, and any name
containing `TOKEN`, `SECRET`, `PASSWORD`, `CREDENTIAL` or `AUTHORIZATION`, ignoring
case. Extension calls keep their current behaviour.

Stdin is empty. Stdout and stderr are capped at 16 KiB, and stderr is discarded. Over
the cap the call is `response-too-large` and nothing is parsed. The deadline is the
node's `timeout` or `Review:CommandTimeoutSeconds` (default 10), whole seconds from 1
to 30; a setting outside that range is `invalid-configuration`, never clamped. An exit
outside `acceptExit` (default `[0]`) is `process-error` and stdout is discarded.
`output` is `sarif` (read with the repository's SARIF settings, off-diff results
dropped, at most `MaxFindings`), `findings` (one object with the extension findings
rules, at most 32) or `jsonl` (one finding per line, at most 32; one bad line fails
the node and nothing is stored). The node summary and audit record the status,
isolation and exit code, never stdout, the environment or a credential.

On Windows, `job-limits` and `sandbox` are the Job Object and low-integrity token
described above. That token can still read what the service account can read,
including the worktree's `.git` pointer file, and can use the network. There is no
Windows filesystem or network filter for command nodes.

### Bundled path check

`path_check` is a reserved name and appears in the registry by default with kind `builtin`. To admit a
repository, add its key to `Review:Extensions:path_check:Repositories`. To use
the test button, set `Review:Extensions:path_check:AllowTest` to `true`.

Call the operation with a repository-relative `path` and an optional file
`suffix` (default `.pem`). A case-insensitive match yields one typed minor
finding on line 1 and a `needs-human` decision. A nonmatch yields an empty
finding list and an advisory `approve` decision. The operation only examines
the supplied path string.

Use `{{ ext.path_check({"path":"config/example.pem"}) }}` in a state template,
or add `ext.path_check({"path":"config/example.pem"})` to
`Review:Policy:ApprovalExtensionCalls`. The registry test accepts
`{"path":"config/example.pem"}` and the admitted repository key. The same
input schema and repository admission apply in every caller.

### Resolving and verifying findings

Set `Review:Policy:FixVerify:Extension` to a registered extension name and
admit each applicable repository on that extension. Fix Verify and the resolver used by
reconcile and finish consult the extension before the model for each finding
that would otherwise reach the model. The arguments are `key`, `path`, `line`,
`title` and `anchor` (its current state and line). Requests also include
the repository key, pull request, base and head SHAs, and round.

Use a JSON string result of `"fixed"` to close the finding or `"not-fixed"` to
keep it open. An error, refusal or other result falls back to the existing
model path. File deletion and untouched-file rules still take precedence.
The fix-check report includes extension name, argument hash, latency, status,
cache hit and active isolation. It does not store the submitted arguments.

Agents authoring an extension can use the [Antiphon review extensions skill](../../../.claude/skills/antiphon-review-extensions/SKILL.md).
# Direct calls and typed review evidence

Pinned state templates can render a registered extension with a JSON object of named arguments.
For example, `{{ ext.catalog({"service":"billing","includeInactive":false}) }}` calls `catalog`.
A top-level argument such as `{"$ref":"pr.title"}` reads the current review value. The available
references are `pr.title`, `pr.author`, `pr.number` and `run.round`. Responses render as bounded
untrusted data. A failed call fails the template's workflow step and records its status.

Set `Review:Policy:ApprovalExtensionCalls` to an array of up to eight calls using the same syntax.
A boolean `true` asks for human approval and `false` leaves the other policy rules in effect.
Failed calls and unexpected response types require a human. A typed `block` fails the approval
step, `needs-human` requires the human path, and `approve` leaves the existing approval checks in
effect. Direct calls use the workflow registry's repository allowlist and record the name,
argument hash, latency, status and cache hit on their workflow execution. Identical calls share
an in-memory result within the current review iteration while the executor retains its cache.

Set an extension's `ResultContract` to `review` for an object with `findings`, `decision`, or
both. Each finding needs `severity` (`nit`, `minor`, `major`, or `blocker`), `file`, a
one-based `line`, `message` and `ruleId`. An extension workflow node upstream of collation
contributes those findings to normal anchor validation, deduplication, verification and
publishing. An unavailable line is recorded among the dropped findings. An upstream workflow
decision reaches the approval checks. Invalid evidence fails the call and follows the workflow
node's failure policy. Configure `InputSchema` and `Schema` as JSON strings for additional
validation of the named argument object and result.

The Extensions dialog on Review Runs lists the same metadata as `GET /api/review-extensions`.
Both registry actions require instance-wide review access. Set `AllowTest` on a specific
extension to enable `POST /api/review-extensions/{name}/test` with an `arguments` object and
`context.repositoryKey`. Test calls use the configured backend and leave review records untouched.
Enable this button only for tools safe to call with sample inputs.

For MCP, `Review:McpBearerSecrets:<server>` names a configuration key holding that server's bearer
credential. `Review:McpToolListCacheSeconds` enables bounded tool discovery and caches the
advertised tool names per server. Set an MCP extension's `Idempotent` to true and `CacheSeconds`
to a positive TTL to reuse its successful results. Cache keys include server identity and
credential, and result keys also include the extension, tool, arguments and review context.
Both TTLs default to zero and accept up to 3600 seconds.
