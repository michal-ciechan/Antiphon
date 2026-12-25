## Antiphon.Tests.Application.C1514TaskLoadWindowTests.BoundarySamplesRespectFifteenSeconds
outcome: Failed
durationSeconds: 46.421739
baseline: n/a
message:
TimeoutException: No C1514 progress for 15s; 0 receipts; last: scenario startup
stack:
   at Antiphon.Tests.TestHelpers.C1514HostLoadScenario.RunAsync(Func`2 action) in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/TestHelpers/C1514HostLoadScenario.cs:line 58
   at Antiphon.Tests.TestHelpers.C1514HostLoadWorld.EventuallyAsync(Func`1 predicate, Func`1 progress, CancellationToken cancellationToken, Nullable`1 quiet) in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/TestHelpers/C1514HostLoadFixture.cs:line 398
   at Antiphon.Tests.TestHelpers.C1514HostLoadWorld.ProduceAsync(DateTimeOffset at, Double cpu) in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/TestHelpers/C1514HostLoadFixture.cs:line 290
   at Antiphon.Tests.Application.C1514TaskLoadWindowTests.BoundarySamplesRespectFifteenSeconds() in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/Application/C1514TaskLoadWindowTests.cs:line 57
   at Antiphon.Tests.Application.C1514TaskLoadWindowTests.BoundarySamplesRespectFifteenSeconds() in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/Application/C1514TaskLoadWindowTests.cs:line 68
   at Antiphon.Tests.TestHelpers.C1514HostLoadScenario.RunAsync(Func`2 action) in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/TestHelpers/C1514HostLoadScenario.cs:line 47
   at Antiphon.Tests.TestHelpers.C1514HostLoadProgressExecutor.ExecuteTest(TestContext context, Func`1 action) in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/TestHelpers/C1514HostLoadScenario.cs:line 77
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
stdout:
ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Application.C1514TaskLoadWindowTests(Antiphon.Tests.TestHelpers.C1514HostLoadFixture).1.1.BoundarySamplesRespectFifteenSeconds.1.1.0

rerun:
# POSIX sh
dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-tests --project tests/Antiphon.Tests --output-path bin-cut17-antiphon-tests/ --filter '/*/*/C1514TaskLoadWindowTests/BoundarySamplesRespectFifteenSeconds' --no-build --expected-source-sha ac430b2136b95d525827fead9a718a3127a83e21
# PowerShell 7.3+
& { $PSNativeCommandArgumentPassing = 'Standard'; dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-tests --project tests/Antiphon.Tests --output-path bin-cut17-antiphon-tests/ --filter '/*/*/C1514TaskLoadWindowTests/BoundarySamplesRespectFifteenSeconds' --no-build --expected-source-sha ac430b2136b95d525827fead9a718a3127a83e21 }
dotnet run --project tests/Antiphon.Tests --no-build -- --treenode-filter "/*/*/C1514TaskLoadWindowTests/BoundarySamplesRespectFifteenSeconds"

## Antiphon.Tests.Application.Codex.CodexCliObservationGapTests.C1029_Per_kind_receipts
outcome: Failed
durationSeconds: 21.9111841
baseline: n/a
message:
AggregateException: 1 world case(s) failed (World case grok-fault/remote=False/busy=False/after=False: Sequence contains no elements.)
stack:
   at Antiphon.Tests.Application.Worlds.InParallelAsync[T](IEnumerable`1 cases, Func`2 label, CancellationToken ct, Func`2 body) in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/Application/ParallelWorlds.cs:line 78
   at Antiphon.Tests.Application.Codex.CodexCliObservationGapTests.C1029_Per_kind_receipts() in /work/worktrees/ws-25-d9/tests/Antiphon.Tests/Application/CodexCliObservationGapTests.cs:line 338
   --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
stdout:
ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Application.Codex.CodexCliObservationGapTests.1.1.C1029_Per_kind_receipts.1.1.0
C1029 DISPATCH task=c2ac6d2e-f6e7-4724-823e-7abe888d89df attempt=1 status=Dispatched session=5a1969a0-86dc-483c-a6e9-302a47fe2820
C1029 DISPATCH task=c8124592-ccfe-4ebf-b17a-dd9fe476e0bf attempt=1 status=Dispatched session=0f86b9c4-8f0d-4b99-b5f0-75b0413f4f4e
C1029 DISPATCH task=d2cd4960-cd00-41b9-8e33-24cbcb20b102 attempt=1 status=Dispatched session=3a0e86f1-bf03-4801-873f-92c2829b551f
C1029 DISPATCH task=d048e238-64b8-48bb-a0c3-f8e6ea6fd7b0 attempt=1 status=Dispatched session=9a26e0ec-3fc3-47d8-ac0c-243749854665
C1029 VECTOR grok/remote=False/busy=False task=c8124592-ccfe-4ebf-b17a-dd9fe476e0bf queue=84c164d0-8377-495d-b5ec-2310ef2ce22a session=0f86b9c4-8f0d-4b99-b5f0-75b0413f4f4e receipt=complete submits=1
C1029 VECTOR grok/remote=True/busy=False task=d2cd4960-cd00-41b9-8e33-24cbcb20b102 queue=127731bc-3ab7-4897-b9e1-2c11da8034a2 session=3a0e86f1-bf03-4801-873f-92c2829b551f receipt=complete submits=1
C1029 VECTOR grok/remote=False/busy=True task=c2ac6d2e-f6e7-4724-823e-7abe888d89df queue=19ced5ec-6c2b-4b5f-b927-ef821621e304 session=5a1969a0-86dc-483c-a6e9-302a47fe2820 receipt=complete submits=1
C1029 VECTOR grok/remote=True/busy=True task=d048e238-64b8-48bb-a0c3-f8e6ea6fd7b0 queue=69276b85-c803-4dd0-b12a-4b04f401fa8e session=9a26e0ec-3fc3-47d8-ac0c-243749854665 receipt=complete submits=1
C1029 DISPATCH task=63813fc1-d9c2-4335-8d5c-b7d1cb274261 attempt=1 status=Dispatched session=29a81736-be70-4677-a5d1-49081c25bfec
C1029 CLAUDE requestedSpill=False EBytes=3127 inlineCeiling=900
C1029 DISPATCH task=275e6f00-5cd7-48ee-b7b6-5b95c521565c attempt=1 status=Dispatched session=5386cfa8-1fda-4676-99fc-dbffba10559b
C1029 CLAUDE requestedSpill=False EBytes=3127 inlineCeiling=900
C1029 DISPATCH task=782496ad-fb6a-4a57-881c-aaefaaba7dbf attempt=1 status=Dispatched session=c0230157-d844-454b-95f7-38f674284dac
C1029 CLAUDE requestedSpill=True EBytes=7128 inlineCeiling=900
C1029 DISPATCH task=201df885-8273-4703-8f41-8f1c2207faff attempt=1 status=Dispatched session=326f7793-fea3-4f7d-b833-b6783ed338c7
C1029 CLAUDE requestedSpill=True EBytes=7128 inlineCeiling=900
C1029 VECTOR claude/busy=False/spill=False task=63813fc1-d9c2-4335-8d5c-b7d1cb274261 queue=64d79ac0-c599-4571-8174-ce82a91e1614 session=29a81736-be70-4677-a5d1-49081c25bfec receipt=complete submits=1
C1029 VECTOR claude/busy=False/spill=True task=782496ad-fb6a-4a57-881c-aaefaaba7dbf queue=4410ea89-e011-468e-b4f2-9036396424ee session=c0230157-d844-454b-95f7-38f674284dac receipt=complete submits=1
C1029 VECTOR claude-inline/busy=False task=63813fc1-d9c2-4335-8d5c-b7d1cb274261 queue=665f8d46-6140-4a24-9d9a-9b3f2a1f6202 session=29a81736-be70-4677-a5d1-49081c25bfec receipt=complete submits=1
C1029 DISPATCH task=040feb2f-4ed1-466a-ba0c-56971ef85880 attempt=1 status=Dispatched session=7efaa377-6a85-4b63-9744-a66ba6c1dea5
C1029 DISPATCH task=f98622ba-1465-4987-8459-ba14d9faa2f5 attempt=1 status=Dispatched session=db28270a-d2e2-42e1-9df1-72a6495697d2
C1029 QUEUE SAVE boundary=before-save hits=1 verdict=False
C1029 DISPATCH task=040feb2f-4ed1-466a-ba0c-56971ef85880 attempt=2 status=Dispatched session=9db84fcb-9634-4f28-9e96-b95bcb04c3a3
C1029 QUEUE SAVE boundary=committed hits=1 verdict=False
C1029 GROK POSTCOMMIT queue=c5d3369f-dc0a-404b-93d2-9f86d710c1ff recipientKilled=False
C1029 VECTOR claude/busy=True/spill=False task=275e6f00-5cd7-48ee-b7b6-5b95c521565c queue=f8b1d7cc-2164-44b5-a430-0f295acc9453 session=5386cfa8-1fda-4676-99fc-dbffba10559b receipt=complete submits=1
C1029 VECTOR claude/busy=True/spill=True task=201df885-8273-4703-8f41-8f1c2207faff queue=cbe23076-4538-4fca-9b5d-b1fc4e081110 session=326f7793-fea3-4f7d-b833-b6783ed338c7 receipt=complete submits=1
WORLD CASE FAILED grok-fault/remote=False/busy=False/after=False: InvalidOperationException: Sequence contains no elements.
C1029 VECTOR claude-inline/busy=True task=275e6f00-5cd7-48ee-b7b6-5b95c521565c queue=08a161ab-fb1b-48a2-a90c-88e55bb02a93 session=5386cfa8-1fda-4676-99fc-dbffba10559b receipt=complete submits=1
C1029 DISPATCH task=aa14442e-e3ad-4941-a059-c2762efdfd8a attempt=1 status=Dispatched session=fd393cab-1c47-4a2d-a8b3-017076dbc0bf
C1029 DISPATCH task=00281af6-ec06-43b4-a36e-3cb529422852 attempt=1 status=Dispatched session=58cf63b4-82af-4060-8fbf-c729b65ef8af
C1029 QUEUE SAVE boundary=before-save hits=1 verdict=False
C1029 VECTOR grok-postcommit/remote=False/busy=False task=f98622ba-1465-4987-8459-ba14d9faa2f5 queue=c5d3369f-dc0a-404b-93d2-9f86d710c1ff session=db28270a-d2e2-42e1-9df1-72a6495697d2 receipt=complete submits=1
C1029 QUEUE SAVE boundary=committed hits=1 verdict=False
C1029 DISPATCH task=53982421-b22f-4cc0-a450-3922108ecd7b attempt=1 status=Dispatched session=78cd56d7-b925-4436-ac5f-56a109b35196
C1029 GROK POSTCOMMIT queue=2142dcfc-2400-48ba-9ab0-3a3dce861813 recipientKilled=False
C1029 DISPATCH task=aa14442e-e3ad-4941-a059-c2762efdfd8a attempt=2 status=Dispatched session=dab6c663-5b2a-461b-b78b-6cfd0a1927eb
C1029 QUEUE SAVE boundary=before-save hits=1 verdict=False
C1029 DISPATCH task=23011aa8-daf4-4e5a-b0a3-8980ed5c3a66 attempt=1 status=Dispatched session=92eab57f-50cf-4914-965d-b628fddda26c
C1029 DISPATCH task=53982421-b22f-4cc0-a450-3922108ecd7b attempt=2 status=Dispatched session=7ea07657-092a-4969-9bb1-471f587e1c98
C1029 QUEUE SAVE boundary=committed hits=1 verdict=False
C1029 GROK POSTCOMMIT queue=a84060eb-88bc-4c34-8a12-b801376151b9 recipientKilled=False
C1029 VECTOR grok-postcommit/remote=False/busy=True task=00281af6-ec06-43b4-a36e-3cb529422852 queue=2142dcfc-2400-48ba-9ab0-3a3dce861813 session=58cf63b4-82af-4060-8fbf-c729b65ef8af receipt=complete submits=1
C1029 VECTOR grok-preinsert-retry/remote=False/busy=True task=aa14442e-e3ad-4941-a059-c2762efdfd8a queue=fa320f49-88f6-4585-9cc0-6db12d36d4e5 session=dab6c663-5b2a-461b-b78b-6cfd0a1927eb receipt=complete submits=1
C1029 VECTOR grok-preinsert-retry/remote=True/busy=False task=53982421-b22f-4cc0-a450-3922108ecd7b queue=daa554d7-a208-4c03-ba0f-f776a8111ad7 session=7ea07657-092a-4969-9bb1-471f587e1c98 receipt=complete submits=1
C1029 DISPATCH task=16791b09-b7db-4d17-8244-9ee21bd9b84e attempt=1 status=Dispatched session=ea348a9c-b40e-4b7d-a842-d09ae795d438
C1029 DISPATCH task=eb3c17cb-0c1e-4fa2-9027-9f0984e25f12 attempt=1 status=Dispatched session=44cb2c4c-9928-4ef4-bf0f-f2d143e380b8
C1029 VECTOR grok-postcommit/remote=True/busy=False task=23011aa8-daf4-4e5a-b0a3-8980ed5c3a66 queue=a84060eb-88bc-4c34-8a12-b801376151b9 session=92eab57f-50cf-4914-965d-b628fddda26c receipt=complete submits=1
C1029 QUEUE SAVE boundary=before-save hits=1 verdict=False
C1029 QUEUE SAVE boundary=committed hits=1 verdict=False
C1029 GROK POSTCOMMIT queue=5e8b3d7a-d24d-410e-a268-5ca38a193c11 recipientKilled=False
C1029 DISPATCH task=16791b09-b7db-4d17-8244-9ee21bd9b84e attempt=2 status=Dispatched session=9b71d543-1c1c-4117-84bb-d0cad8f8fb9d
C1029 VECTOR grok-postcommit/remote=True/busy=True task=eb3c17cb-0c1e-4fa2-9027-9f0984e25f12 queue=5e8b3d7a-d24d-410e-a268-5ca38a193c11 session=44cb2c4c-9928-4ef4-bf0f-f2d143e380b8 receipt=complete submits=1
C1029 VECTOR grok-preinsert-retry/remote=True/busy=True task=16791b09-b7db-4d17-8244-9ee21bd9b84e queue=e8b7dc87-48e2-41df-aed7-5f876f1f0730 session=9b71d543-1c1c-4117-84bb-d0cad8f8fb9d receipt=complete submits=1

rerun:
# POSIX sh
dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-tests --project tests/Antiphon.Tests --output-path bin-cut17-antiphon-tests/ --filter '/*/*/CodexCliObservationGapTests/C1029_Per_kind_receipts' --no-build --expected-source-sha ac430b2136b95d525827fead9a718a3127a83e21
# PowerShell 7.3+
& { $PSNativeCommandArgumentPassing = 'Standard'; dotnet run --project tools/Antiphon.Checkpoints -- row --name CP-merge-subset-tests --project tests/Antiphon.Tests --output-path bin-cut17-antiphon-tests/ --filter '/*/*/CodexCliObservationGapTests/C1029_Per_kind_receipts' --no-build --expected-source-sha ac430b2136b95d525827fead9a718a3127a83e21 }
dotnet run --project tests/Antiphon.Tests --no-build -- --treenode-filter "/*/*/CodexCliObservationGapTests/C1029_Per_kind_receipts"

