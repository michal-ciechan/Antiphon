# Herdr release inputs

Each row of `releases.json` maps the upstream tag `v<version>` to a protocol, the SHA-256
of `herdr-windows-x86_64.zip` from the tag's GitHub release assets and the SHA-256 of
`docs/next/api/herdr-api.schema.json` at that tag. Schema filenames are the latter digest
with suffix `.schema.json`. The files are unmodified bytes from
[herdrdev/herdr](https://github.com/herdrdev/herdr) under the [Apache License 2.0](LICENSE).
The [release table](../../../../docs/superpowers/plans/2026-12-17-card-2456-plan.md#release-inputs)
links each asset listing and source. Versions 0.9.2 through 0.9.5 share the same schema.
The offline test also pins the manifest digest so editing a version binding requires
review of the seven inputs together.
