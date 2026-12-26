# CARD-2368 Linux admission, rc/2026-12-26 third pin

Candidate: rc-2026-12-26-ee1243de4de5
Pin: ee1243de4de533f9b85e835eddd2cfd1ba561cd1
Archive: rc-2026-12-26-ee1243de4de5-linux.tar.gz
Bytes: 870377
SHA-256: 773b2e6d4ef757e112bbeb53cb5c4a21b09559aa904c5628a1d41b7e223af600

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261226-054348-6bc8 GREEN exit=0 wallSeconds=707.7137306
startedAt=2026-12-26T05:43:54.8441875+00:00 endedAt=2026-12-26T05:55:42.5579181+00:00
host loadAvg recorded in the receipt: 47.72 40.22 38.88 10/4102 29412
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=57.9476014 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=63.2236342 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=58.3034202 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=114.2615979 state=green

Antiphon.SessionRunner.Tests run 20261226-055553-1a25 GREEN exit=0 wallSeconds=150.3799385
startedAt=2026-12-26T05:55:58.9709554+00:00 endedAt=2026-12-26T05:58:29.3508939+00:00
host loadAvg recorded in the receipt: 23.38 35.75 39.49 11/3772 23355
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=49.8743438 state=green
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=70.2761447 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=50.8702126 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=40.9087585 state=green

No pack was rerun. Both validates used --expected-source-sha ee1243de4de533f9b85e835eddd2cfd1ba561cd1 --verify-pack and returned source valid.

## File checksums

```
8a9ea3a1de0c3106437856e250b168f68a086bd1c850d4615829117126744873  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/.terminal-publication.lock
3edce5c83b7dcaa0afe8d06b62c36267dee4d6fd0fc86145fa9a69abf8cc796f  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/builds/bin-c2368-sr/build.log
b834b62cf23967d6502286e330e372d6e903d33cde6b12f2beb6974a32b61f6e  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/executor-ownership.json
be05e4c8e933826adf028361d1a291236379c9dbe8ab9c28e79f55f961300957  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/executor.log
2df6871c3b6b285b9ef47ab89d440b20329c4ddfeec78b9a0912d063e5cab0bf  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/git.txt
82273f63f2ec38a3305d1f351190b1473f20270b7f6d825052a4ed9bcc9f8a6e  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/host.txt
f9bf00daeb364aff8efb807f00417ec31316a82741ae5cc3e9b9963534059698  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/manifest.resolved.yaml
32eb5cd34a63a8013edad5a9fb10d8f2840fb149f66ded77ffd44f0d9504c49a  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/ownership.json
d3fa8eb86ae51d2118bf48aa8b9321f7282709ec81022c8773bc2c509dcb676b  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/report.json
20775d1c0020c549350c1c1d42257b8c12f0e1a0f1ed8907ad92fae148f58546  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/report.md
404883b41ef792522c848657b89934461f362af375ea1f32bbc4a124815e3354  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/request.json
6a549e0ec82bc02c227ff9d9ddb313639d339365e1a15349a1fdd2284889e1c4  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
6a549e0ec82bc02c227ff9d9ddb313639d339365e1a15349a1fdd2284889e1c4  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-1/_331702c4d544_2026-12-26_05_57_44.1891632/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
39b9549aa8f6e9b778bfe55a490ea41731bc39ccf421c1116300ce4cd4db907e  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-1/console.log
c7c9b400b5e1efeac9a2a96927271f2e27af8d639c1c019a1d274a5a6077c1d2  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-1/run.trx
2ff5fe7e7733ec135947b582da646c03691606c74ed694d323dfbc3f39da04f1  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
2ff5fe7e7733ec135947b582da646c03691606c74ed694d323dfbc3f39da04f1  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-2/_331702c4d544_2026-12-26_05_57_23.8194405/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
ee054d541bd361341d00baa1de0571e8d27d3f88c7ee9703403f04b0b0d1769c  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-2/console.log
7ba8f2d07dea76ec60b88ddd1a0b0bfe82c63de0d09d06b39e1df442f71e0ac5  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-2/run.trx
013c627eb7a4cf8321b785ebf59cb5569c5640ee96fe33e3077f77f61eabcb90  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
013c627eb7a4cf8321b785ebf59cb5569c5640ee96fe33e3077f77f61eabcb90  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-3/_331702c4d544_2026-12-26_05_58_16.7158085/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
55afea5d5d7a79106c3dbd482109a7e09551655d0eadabf15de41a0141e0e41b  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-3/console.log
4fff49dc64331abb8a0e89adcbf39cb38c20213996eefd6791c736586847cfd2  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-3/run.trx
ffc63442f198490dec03c66d4299b47d40eb1288a91c1d596439587e218a12b1  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
ffc63442f198490dec03c66d4299b47d40eb1288a91c1d596439587e218a12b1  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-4/_331702c4d544_2026-12-26_05_58_27.2842992/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
4a27955d80ca08792776c5778d79e9c5778913ea4d31e6ffc275ce594b4c1933  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-4/console.log
26c6c1059a94c941df5d2a8bc8d79dc04b52be5ba7a9b242489e59f15583cd60  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/rows/CP-4/run.trx
87978b3567432fe093819c0da0f22456f29815084d9df5f80bd821328310b429  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/state.history.jsonl
68aed215a60e161fff568d3edb6573e6ad779d385efd80b17c56c91034a43b87  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/state.json
61517e0c95ae2b35839164a0b7e30c8f0b8956350803bbcacee15c06445042f3  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/tool-copy-authority.json
54a3cbb7f37df10e1e3a0dcc49ee7dabcc8344084bbbbedbba303685e29ca4aa  linux/Antiphon.SessionRunner.Tests/20261226-055553-1a25/tool-removal-started.json
8117b0b026c5b7f2100081d12e416cfdd03771a490551656a8370f307f63ebc6  linux/Antiphon.SessionRunner.Tests/discovery.json
f14c15e5bc803ef22cdb14965d7ae33a81c260c5cf31bb5e4671e630cb4c4fb9  linux/Antiphon.Tests/20261226-054348-6bc8/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261226-054348-6bc8/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261226-054348-6bc8/.terminal-publication.lock
c2933173c2192375e1dc31437f036c17cde73bcaa9f933d4918cf53f8638543c  linux/Antiphon.Tests/20261226-054348-6bc8/builds/bin-c2368-at/build.log
4e16630ed293ca97cdca70866c03da40afa9492c877a1dc450a2ea5cf3fbddd7  linux/Antiphon.Tests/20261226-054348-6bc8/executor-ownership.json
e23d52b8a5bf7a5d6186e3ba4b1878917fa86fc17dc687a1bdbc21afde35c429  linux/Antiphon.Tests/20261226-054348-6bc8/executor.log
2df6871c3b6b285b9ef47ab89d440b20329c4ddfeec78b9a0912d063e5cab0bf  linux/Antiphon.Tests/20261226-054348-6bc8/git.txt
e8315b8e3413e25e024d33d8a56de2a898bbe6eb05e7691c94ce2f17b30d7bd0  linux/Antiphon.Tests/20261226-054348-6bc8/host.txt
f3ebe902b66035bc3deddf3a2042bd5ce4b54fd089e81fd8b5ccff9528e025ac  linux/Antiphon.Tests/20261226-054348-6bc8/manifest.resolved.yaml
8dc5ba7c578124701defea6ad3357057e90af8e219ab300eca7b3a5827af111b  linux/Antiphon.Tests/20261226-054348-6bc8/ownership.json
77aa6d93d85334757b483faccf300ee99aad440925f38cb707776b462f82a3a9  linux/Antiphon.Tests/20261226-054348-6bc8/report.json
985851dd35024b8cca42174e67b64b414f352c699b11553af12bfcb9702c36ee  linux/Antiphon.Tests/20261226-054348-6bc8/report.md
65af0b777aade468b4f01cd4bf77bfde6d5facbcbe7ff557ed688cb3ed8f7d2c  linux/Antiphon.Tests/20261226-054348-6bc8/request.json
1508593f054655edd5ecb641754126f29e901095ba8ec959648d26252e77f1f8  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
1508593f054655edd5ecb641754126f29e901095ba8ec959648d26252e77f1f8  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-1/_331702c4d544_2026-12-26_05_53_40.6516385/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
f2e8da0cf1a51ce591a564b10a25a2f69d8f8977e3979aa3ea0b3677eb30328b  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-1/console.log
dcac121615139d324cd19dde8d4ee7475e3aed61ce4cb3ef3525f561b6b0e822  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-1/phase/chunk-07f1e9de0c173a5d0818a2f0468a3d0c4edab8585b9b15437d0dd85e480e2cfd/cases-15163-6dc6b405f8dd4ae8a55f2138f3398890.jsonl
2c7043350af4c58b24579dac7dabe71ed14af25f977f42cc57551d93567dde37  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-1/phase/chunk-07f1e9de0c173a5d0818a2f0468a3d0c4edab8585b9b15437d0dd85e480e2cfd/own-07f1e9de0c173-15163-6dc6b405f8dd4ae8a55f2138f3398890.txt
bad2b91c16d56a2d4fc751a9a65db1b3a281c6246bcd0e5188d304f10e74b84c  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-1/run.trx
26e0357775a991ee36660d88aa5688a6edea926b6380cb19c6aea9df97f8c694  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
26e0357775a991ee36660d88aa5688a6edea926b6380cb19c6aea9df97f8c694  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-2/_331702c4d544_2026-12-26_05_53_46.0462444/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
19efd369047c3fa04a0459e4e5b5f9ed68b6d6b5070fd13a1329229f6e6448bf  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-2/console.log
38e7331e5308d3d01c6c6e381a801fe49ece8774c71d24c8ee6c67751858cd59  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-2/phase/chunk-2fc69ae8fa6a45ab959f7a697e101ad5c02e0d12fe59af586b9269f207d17e93/cases-18874-d1fc64fb50dc4661a51f054ae6dc612f.jsonl
dc673798aac6277b533975a7566878d5ff0bef674c78f886e3fb805112f36d73  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-2/phase/chunk-2fc69ae8fa6a45ab959f7a697e101ad5c02e0d12fe59af586b9269f207d17e93/own-2fc69ae8fa6a4-18874-d1fc64fb50dc4661a51f054ae6dc612f.txt
dc1abb8683715de6d7d42d5e6239eb1edf9574326c29aa5c2f5f55f7c22bb85f  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-2/run.trx
439e5998766120a9e6c40b5ca29eb77fa72458d69ca4a4d6d4b4ec9ce01a6e7b  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
439e5998766120a9e6c40b5ca29eb77fa72458d69ca4a4d6d4b4ec9ce01a6e7b  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-3/_331702c4d544_2026-12-26_05_54_37.5416108/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
d2709045ff9ff8949c4a5a19507e47e58f344d82f3b94bbca54a9c2207f90548  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-3/console.log
a1fe4980110e13bbf6bb97acca5cb0f441cd9fd5d512152645f4bfdd585c3a99  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-3/phase/chunk-19f14af004a8df5d69f93f45b1d868c60c2605aacd8dccbe71b26834d6d4106a/cases-20354-a5e011ffa35d41b0934cc53f1623c0f8.jsonl
c10a203980adf47f41a43e7d7ab27f7d01964203a9c997b5892a95f737af0256  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-3/phase/chunk-19f14af004a8df5d69f93f45b1d868c60c2605aacd8dccbe71b26834d6d4106a/own-19f14af004a8d-20354-a5e011ffa35d41b0934cc53f1623c0f8.txt
a32698a1fc20e77bfd5bf9d145fad8ca4a216335f9da21b1f5cc7bd1c5561e03  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-3/run.trx
fd8573208ce1214e76711685d5e8c67e0efa1404cb3e64aefadac50dae56b1c4  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
fd8573208ce1214e76711685d5e8c67e0efa1404cb3e64aefadac50dae56b1c4  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-4/_331702c4d544_2026-12-26_05_55_39.3537484/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
0e6bbb6fb18e3cb6f24ff7c9314968e71285e90836c5ff88e49fd28d86330006  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-4/console.log
72bf5e9d2f09c6f9a65cb23d7e963987156ccf9117cc658a64f10b85799e757a  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-4/phase/chunk-d0ce9502c85a14ff4d45c37026073e2b113e4c103657131a898c4932fbfb76cc/cases-20949-6e8f091209c24aaeb5f75cb68b4b81e2.jsonl
0400767f4ff5c8dedd5d4657cfd45ad8a422ae090fcf082fcbc8e2f8f7648d05  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-4/phase/chunk-d0ce9502c85a14ff4d45c37026073e2b113e4c103657131a898c4932fbfb76cc/own-d0ce9502c85a1-20949-6e8f091209c24aaeb5f75cb68b4b81e2.txt
acdef2dd09c7752abbcb444240dbe3504886db21260ee0da169b212313fe7f82  linux/Antiphon.Tests/20261226-054348-6bc8/rows/CP-4/run.trx
9bafb2fe99ffc5c261a3a04d327dca1f86a783db83f35c73b680e44399151070  linux/Antiphon.Tests/20261226-054348-6bc8/state.history.jsonl
e83aec23258bf1a6b3cacebfe20c772dafbd717f7ab8ce8edb07d1f2cd8c1e9f  linux/Antiphon.Tests/20261226-054348-6bc8/state.json
efe35526acf4583e43098b56a49a2c27e3df7dcf2475e008978c9dd5db1b4d1c  linux/Antiphon.Tests/20261226-054348-6bc8/tool-copy-authority.json
a5b03da81172be45aff30bf49b042f6b07bc9d2fa3ac9d533639b174fac54b51  linux/Antiphon.Tests/20261226-054348-6bc8/tool-removal-started.json
96c35c9755641ffe3d154ff5b0e439a2578a4d5e2a732525e2f68494569a50db  linux/Antiphon.Tests/discovery.json
c4ba113e2f69f7b155a3c34c638f676859f2d43d78887eb63e6609ae22259e0c  linux/holder.json
```
