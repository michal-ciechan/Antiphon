# CARD-2586 TRX readers bounded by the receipt read bound, not the 16 Mi project limit

## Gap (verified on origin/master 234f73cf99)

- `tools/Antiphon.Checkpoints/SecureXml.cs:15` sets `MaxCharactersInDocument = 16 * 1024 * 1024` for every checkpoint
  XML consumer.
- `tools/Antiphon.Checkpoints/Trx/TrxReport.cs:74` parses every row TRX through it, so the 21,039,376-byte
  RepositoryInvariant TRX from the 2026-12-16 rc launch was refused (`MaxCharactersInDocument`, exit 2) and the row
  reported executed=0.
- `tools/Antiphon.Checkpoints/Trx/StrictTrxReport.cs:40` repeats the same 16 Mi refusal for the strict reader
  that `MergeInvariantCases` uses on the same RepositoryInvariant rows.
- The file read is already bounded: `ReceiptFile.ReadBytes` (src/Antiphon.HostCleanup/Checkpoints/ReceiptFile.cs:22)
  refuses a receipt over 64 MiB.

## Fix

`SecureXml.Parse` takes a character bound (default stays 16 Mi for project and repeat readers). Both TRX readers pass
`SecureXml.MaxTrxDocumentCharacters` = 64 Mi characters, the same number as the 64 MiB byte bound on the read, so any
TRX the bounded reader admits can be parsed (a UTF-8 or UTF-16 file never decodes to more characters than bytes). DTD
prohibition, the null resolver, `MaxCharactersFromEntities = 0` and character checking are unchanged. `TrxReport`
gains an internal `ParseBytes` seam so the tests feed synthetic in-memory TRX instead of writing 20+ MB files.

Invariant: TRX summarisation is exact for any TRX within the receipt read bound; DTD/entity declarations stay refused at
every size; every XML reader stays bounded.

## Verification design

- V-1 `XmlInputSecurityTests.diagnostic_reader_counts_a_trx_over_the_old_cap`: a synthetic TRX over 16 Mi characters
  (three results, large StdOut) parses Ok with executed 2, passed 1, failed 1, skipped 1 and the exact names. Red
  before the fix (refused, exit 2).
- V-2 `XmlInputSecurityTests.strict_reader_accepts_a_trx_over_the_old_cap_and_keeps_the_bound`: the C1217 strict
  fixture padded over 16 Mi characters parses Ok (1 executed, 2 skipped); red before the fix.
- R-1 (same two methods): the same large documents with a DTD entity bomb or an external entity are still refused.
- R-2 bounds kept: `diagnostic_reader_bounds_the_document_without_requiring_strict_structure` (diagnostic refuses a
  document of 64 Mi + n characters), the strict reader refuses 64 Mi + 1 characters with `strict TRX document limit`,
  `project_readers_keep_the_16_mi_character_limit` (project readers still refuse over 16 Mi).
- The existing DTD/declaration tests in `XmlInputSecurityTests` and all of `TrxReportTests` stay green.

Cost: the new tests allocate up to ~64 MB bytes and a 128 MB string transiently; no files over a few bytes are written.
No unbounded class is selected. PCs pending for SourceLanding Mutation: PC-1 revert `MaxTrxDocumentCharacters` to 16 Mi
in `TrxReport` (V-1 red), PC-2 the same in `StrictTrxReport` (V-2 red), PC-3 drop the TRX bound entirely (R-2 bound
methods red), PC-4 allow DTDs (R-1 red).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-RED | S1 | `tests/Antiphon.Tests.Checkpoints -> bin-c2586-red/` | red | `/*/*/XmlInputSecurityTests/(diagnostic_reader_counts_a_trx_over_the_old_cap*)\|(strict_reader_accepts_a_trx_over_the_old_cap_and_keeps_the_bound*)` | V-1, V-2 | two failures before repair | 2 | 6 |
| CP-1 | S2 | `tests/Antiphon.Tests.Checkpoints -> bin-c2586-green/` | xml | `/*/*/(XmlInputSecurityTests*)\|(TrxReportTests*)/*` | V-1, V-2, R-1, R-2 | 0 failed/skipped | 14 | 6 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2586-guards/` | guards | `/*/*/(C1729LayeringGuardTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)/*` | Final guards | 0 failed/skipped | 30 | 15 |
