# HTTP extensions in review workflows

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

Set `Method` to `POST` for a source that takes a JSON request. An extension node can declare up to eight distinct preceding producer IDs in `inputs`. Each producer becomes a named argument with the same structured evidence records available to a Prompt. For example, `inputs: [ticket]` sends the projected ticket records under `arguments.ticket`. An unavailable input fails the node before dispatch and uses the workflow's failure routing.

The POST body contains `arguments` and `context`. Context contains `repositoryKey`, `pullRequest`, `baseSha`, `headSha`, and `round`. The total body limit is 16 KiB. Use POST endpoints that perform read-only operations, since dry runs and repeated review attempts can send the request. GET continues to call the configured fixed URL and requires an empty argument map.

HTTP calls use the configured URL and an exact host allowlist. The client uses HTTPS on its default port and disables redirects. Responses must be valid JSON or UTF-8 text, according to `Output`, and fit within 16 KiB. The timeout is configurable from 1 to 30 seconds. The run's node output records the registered name, an argument hash, latency and result status alongside any accepted value.

JSON Schema checks, caching, direct template and policy calls, resolver integration, MCP and script backends, and registry discovery and testing are follow-up work.
