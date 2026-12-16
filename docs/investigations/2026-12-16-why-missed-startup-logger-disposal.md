# Why missed the startup logger disposal race

## Introducing commit/card

CARD-1514 Debug `8b9a6a63` added the immediate sink assertion in
`bf40c087e895552a314d55e345cb8e1635affa2e` to CARD-1564's V9 fixture.
`80763f048f32b9f7639b31e85f0f2a4250bb9005` held the startup gate and
`d685550ca417d867c43d523aef3a5a5bd529eb2d` made DI own the logger.
The gate excludes entry-point fallback cleanup. It does not join the
service provider disposal already underway when app.Run wins shutdown.

## Approving reviews

No Full or Interim Review. Debug `8b9a6a63` recorded a direct land, seven
targeted Linux passes including startup, and Windows acceptance owed for
`/*/*/LiveStartupIntegrationTests/V9_*` and the separate CP-8 check.

## Outside the selection

The Integration method in `tests/Antiphon.Observability.Tests/LiveStartupIntegrationTests.cs`
was selected on Linux. The relative order of factory return and sink close
was uncontrolled. Windows Full `observability-all` passed in `10c0fae6` and
failed in `691dca88` after all startup assertions, before directory deletion.
The same assertion failed on Windows at master
`d7eed973635bc9317c152c5fa16216047a278bda` in checkpoint `20261216-181813-0f18`.
Wait for the logger owner to finish closing all sinks while still holding
the gate, then check the witness and delete the directory.

## Cheapest pre-land check

Run on Windows, including changes to the fixture itself.

`server/Infrastructure/Logging/HostLoggerLifetime.cs` -> `/*/*/LiveStartupIntegrationTests/*`

`server/Program.cs` -> `/*/*/LiveStartupIntegrationTests/*`

## Exemption

None.
