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

This is process isolation, not a security sandbox. The program runs with the server account's OS permissions and can access its files and network. Enable this backend only for trusted administrator-managed programs that are safe to invoke during dry runs. Programs that write to the temporary directory are responsible for cleaning up their own files.

Direct template and policy calls, resolver integration, findings and decision outputs, and registry discovery and testing are follow-up work.

Agents authoring an extension can use the [Antiphon review extensions skill](../../../.claude/skills/antiphon-review-extensions/SKILL.md).
