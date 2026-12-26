# CARD-2368 Linux admission, rc/2026-12-26

Candidate: rc-2026-12-26-746d22b4e9ce
Pin: 746d22b4e9ce137f221df0728e0d6b0e5e4abde9
Task: 91b9b15c
Archive: rc-2026-12-26-746d22b4e9ce-linux.tar.gz
Bytes: 868339
SHA-256: 8cc21e6d075e44061d79c13b9c92a0eb341803b0c03188a51e0b49b202a2204b

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261226-152116-c2e0 GREEN exit=0 wallSeconds=427.7840338
startedAt=2026-12-26T15:21:24.7045444+00:00 endedAt=2026-12-26T15:28:32.4885782+00:00
host loadAvg recorded in the receipt: 21.06 30.71 30.63 17/3874 16469
host.txt loadAvg at pack start: 29.77 32.85 29.97 17/3842 2794
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=26.5416729 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=46.2383782 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=26.4991194 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=51.7930328 state=green

Antiphon.SessionRunner.Tests run 20261226-152855-87a6 GREEN exit=0 wallSeconds=263.9828574
startedAt=2026-12-26T15:29:00.4810281+00:00 endedAt=2026-12-26T15:33:24.4638855+00:00
host loadAvg recorded in the receipt: 32.06 31.95 31.02 22/3802 32576
host.txt loadAvg at pack start: 19.66 29.47 30.22 24/3661 17581
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=33.2192999 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=83.9867833 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=66.8988102 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=129.9104357 state=green

No pack was rerun. Both validates used --expected-source-sha 746d22b4e9ce137f221df0728e0d6b0e5e4abde9 --verify-pack and returned source valid. The staged copies validated the same way.

## File checksums

```
558b1db4011063d5c7efcd5c260c73dfe335c30d27efd4b4cad8c64bad0051f8  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/.terminal-publication.lock
42bfe24d04e8623b95f94d7ccc020049b8de93830959dabab695cf70873e91fc  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/builds/bin-c2368-sr/build.log
1f1a6676e623191e26e5f2584b91302609246a1951cbb5ac13b79a9a25eff37e  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/executor-ownership.json
e2587af90abbc2348c221b0ba6d7f58cadb1f8a0f0adb79e4f9fd98f6586c41c  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/executor.log
05093fcc2d40527e6b89783820e47018f5bc73b2b17f9059313636b16830b22c  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/git.txt
ab9368e547098adc9b66d6259722326cb28048a77b04d44f9b6150abdd7740b7  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/host.txt
e3194cfacee942b423739c8b18f788b1a5428a79863ff05c5b2493a3ead6cbef  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/manifest.resolved.yaml
8675d2091be10395358467806092b06fcdd8854c2a987c17df411dd358460289  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/ownership.json
1255a0de2ba111191894c852e988fa9209c0384c8efc6c54e2c5b78a94b6ec56  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/report.json
dea374ce710540d936b3d72c1cfac97d015ba176dfff5ea1afde6ff5b3d0e835  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/report.md
bdca87f4362a6a8f113a1e7fd260d9f739bc31dc774124b4f22c3759de921320  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/request.json
1a35adefe6c6f48de8acdf028218258c3a1c1218b4290103dc0525fd5965f5a8  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
1a35adefe6c6f48de8acdf028218258c3a1c1218b4290103dc0525fd5965f5a8  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-1/_14f0cc8a9d25_2026-12-26_15_30_18.0035764/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
933a3e38f5ad4d3c3e967581cbba8cb999a68b455f98e53c5d426115e9e6ddbf  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-1/console.log
3e193146d5ed720cbf7141bd77204cfda285ac2e3eb35fc153dd679660facf45  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-1/run.trx
ae6f1005afddbb1a1b35356af88b883f128c262055d72015a6b5726cddcc6ffd  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
ae6f1005afddbb1a1b35356af88b883f128c262055d72015a6b5726cddcc6ffd  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-2/_14f0cc8a9d25_2026-12-26_15_31_07.8666426/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
a7c90f17e52e7d6110d7814ed570da7acd865153fffc63ad5033c1840c0b50db  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-2/console.log
861f0da5035ce72c7f05f3b21cf7f9771f907b4b6897be61da1098d91a28c417  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-2/run.trx
90517738e89ef7f1a262ab32033690c530b18d0a17d4f7a356a01645393019ac  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
90517738e89ef7f1a262ab32033690c530b18d0a17d4f7a356a01645393019ac  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-3/_14f0cc8a9d25_2026-12-26_15_31_25.5852984/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
a2ea8fa09cb79484ca07b7d94453190a34d8acee3a40631e9864f5275793d393  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-3/console.log
23dbe81740ded005f5aa41d6629cee600bcdf5e5c8168ca05ac5282ac4ba2703  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-3/run.trx
1090a0fb7162f949fee7d4e65b93d4fbd2eea8af2b8e392eb7d600ccd6c8a7e7  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
1090a0fb7162f949fee7d4e65b93d4fbd2eea8af2b8e392eb7d600ccd6c8a7e7  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-4/_14f0cc8a9d25_2026-12-26_15_33_18.3351264/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
f0dc12133bf33c58a0561fbb3b39b936703bc06a2d92cdb9c8f877c64733fd4f  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-4/console.log
d0595754337668df0d49dd1abaee2befacad84e4124e16c8f181049a4c3d55a7  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/rows/CP-4/run.trx
1278ade28677db22e9720663db26d63d8e00fe1aabe5fa5362008c654f018517  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/state.history.jsonl
5e157f0d63fcfae29c4449a9e04f4fb7022febfa0c3392e07a06d9cf4e288f7b  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/state.json
9a1f354fc3a57ae4c31c257887e1524656ae750974a07b7c67f81b51f8c98938  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/tool-copy-authority.json
e5d0d98eac07d2902cef1196d4b6b2654baaf60c9360864f11e5d6dd66509818  linux/Antiphon.SessionRunner.Tests/20261226-152855-87a6/tool-removal-started.json
a253697994f15148e1f613bbe79f64ee35e8397e4568c795e4b2bb603bb196c3  linux/Antiphon.SessionRunner.Tests/discovery.json
c00fcd668a514cb55d70cbcee4f5b65de1ae0a6e459d2dc19dc11ed19395a443  linux/Antiphon.Tests/20261226-152116-c2e0/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261226-152116-c2e0/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261226-152116-c2e0/.terminal-publication.lock
19f428f1c09ec61936c587a817137d88600ae01f0a6b5e276ed79ba7fc17f874  linux/Antiphon.Tests/20261226-152116-c2e0/builds/bin-c2368-at/build.log
67c9cc6ab7364ed8407a39f6eceb21d19bc8455a3614075b72b94736b5584071  linux/Antiphon.Tests/20261226-152116-c2e0/executor-ownership.json
e0781ba20f823703abf7559354885cfa053c502fca8374bc4cf778d757d4ec31  linux/Antiphon.Tests/20261226-152116-c2e0/executor.log
05093fcc2d40527e6b89783820e47018f5bc73b2b17f9059313636b16830b22c  linux/Antiphon.Tests/20261226-152116-c2e0/git.txt
556d05c18aef08021959bb3403f3b5939d0a1274453ddc7c7c6ab8f42d221863  linux/Antiphon.Tests/20261226-152116-c2e0/host.txt
43f790d2e5ee03b1c687c5e22068349a210b46d5643f3cfca3d4c274ab1045ef  linux/Antiphon.Tests/20261226-152116-c2e0/manifest.resolved.yaml
ff6fb4dafe464a0a68e4885540aca52516f1a6f4ff2f99b09dbce80ddecde7a6  linux/Antiphon.Tests/20261226-152116-c2e0/ownership.json
a4ab92401e3ef10fcc2e032a1220b802ecd5bcfb0092ca79511c62bba1ab9381  linux/Antiphon.Tests/20261226-152116-c2e0/report.json
e1796ecc17583579f713ef4cd55ee3de054c658dae3665bc6d03d9da088cf376  linux/Antiphon.Tests/20261226-152116-c2e0/report.md
0724818704d663c127f4286375196ef4e02e4967fb374df7582087b3baddea0f  linux/Antiphon.Tests/20261226-152116-c2e0/request.json
4ff7580900970b0393ba33893e21f8cc9746f65f4d537174baf53e0ed4945b9d  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
4ff7580900970b0393ba33893e21f8cc9746f65f4d537174baf53e0ed4945b9d  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-1/_14f0cc8a9d25_2026-12-26_15_27_17.2691928/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
4a380dd43823fb9fec9f9194de6c332c908e1cad0bd0942267f3a06378098c05  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-1/console.log
64004b5ef2f416091339af754a67265c5601d3ef1267a979c4f89f15c0a72a61  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-1/phase/chunk-854968602a3d32ae8f369da4fbf77aebcd1845c9bf84545ea9d0f71a05e55439/cases-12246-7cd0f3fc6d2b4813a80f9383ad46be89.jsonl
e8b5e8380a0d0993d9d3d2aae21f642c8cfe2063d49294edc792ad2892550793  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-1/phase/chunk-854968602a3d32ae8f369da4fbf77aebcd1845c9bf84545ea9d0f71a05e55439/own-854968602a3d3-12246-7cd0f3fc6d2b4813a80f9383ad46be89.txt
1bc9248508b5af67f7c15ccb5cb43ca6f445ff8c835e9ce2ead68bca93bd9b1d  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-1/run.trx
17e4a7c647593dea637144933b8cb018087da419b789b1fcd8573f188400ca89  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
17e4a7c647593dea637144933b8cb018087da419b789b1fcd8573f188400ca89  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-2/_14f0cc8a9d25_2026-12-26_15_27_37.0417296/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
ea2aa4eddb316dcd5017b349bbf423d0d2efdd3a98317d3b858642b3c2994e74  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-2/console.log
eec626521fd84c6c4c3e705efab774f39eb35091429848e401c1c9f01ebd093d  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-2/phase/chunk-c0f314394e5e868ea768e06be9e43b870071a6876d8ea1f3556a517d9d52a6d5/cases-13549-ec6ead24eb404d6d947fb43f5f9bf2b3.jsonl
22f92a4cab16c9f4802c00b93ef8ffd32d92bcab232c5a9bff8193ddd9df94ce  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-2/phase/chunk-c0f314394e5e868ea768e06be9e43b870071a6876d8ea1f3556a517d9d52a6d5/own-c0f314394e5e8-13549-ec6ead24eb404d6d947fb43f5f9bf2b3.txt
43b6c527bbe8afbf5876fca82debaccc365ce2384e774fa27901d9afc7ec15c1  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-2/run.trx
1ac936828c26a2bee1df0d7bdfd1360d4452b600408278a01c58e522b8f096e3  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
1ac936828c26a2bee1df0d7bdfd1360d4452b600408278a01c58e522b8f096e3  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-3/_14f0cc8a9d25_2026-12-26_15_27_43.5403937/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
0905a9c710b116d0a4868940e020d02240b2cdf4f5b39ea96c54d9e5af9b1323  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-3/console.log
eccd441eefe0745e4a15fc8fb59e17c7a6f90a27332cd1ed0c86e223f8cfc25e  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-3/phase/chunk-16528b51f32416a85f8cd085d861fc8cb4b71061e390455c0f52a716e28b3e64/cases-13757-445675e9dd714f42bc27f87b19b978dc.jsonl
eba0ba5576026015d9ebbe942788de0fa4a19d79463b7976aeeb1d1c22945dd3  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-3/phase/chunk-16528b51f32416a85f8cd085d861fc8cb4b71061e390455c0f52a716e28b3e64/own-16528b51f3241-13757-445675e9dd714f42bc27f87b19b978dc.txt
f3d3408109e91cbaa109d4bee346f655bee794bdd62523fb76df91c3ac8f20ab  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-3/run.trx
fa1a22c76e91fa68478dab0a52cfcea670291fd818f496dc3ef59337f5044f50  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
fa1a22c76e91fa68478dab0a52cfcea670291fd818f496dc3ef59337f5044f50  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-4/_14f0cc8a9d25_2026-12-26_15_28_28.2805589/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
2912924e7ea7fcfe205b94c9e5ef6c46178ed26be78b51259b7384e54e2c8b5c  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-4/console.log
f1b6d3f6cc27207f37d0fef765d39d1f03a5f106c9ed32ef2a2e04dab7e15760  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-4/phase/chunk-d18f2dd57afff8340d54eeb81730333dff5e6a3e7a2d2844576de32bf179b481/cases-14326-8c5f199e22264eba92fe215ec8a63da9.jsonl
d0984baa3703c9af41237b87fb7a11901342b45d34fedcb754a73237e72bfe2c  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-4/phase/chunk-d18f2dd57afff8340d54eeb81730333dff5e6a3e7a2d2844576de32bf179b481/own-d18f2dd57afff-14326-8c5f199e22264eba92fe215ec8a63da9.txt
9374d1fe32f53e936d13dc1d9dc1ebf64d65f47a606fa6eae7262b5c37eac840  linux/Antiphon.Tests/20261226-152116-c2e0/rows/CP-4/run.trx
80e71a745c8379beb41b2429bb3a29c2c6c6e9ecac1aa0ec6453509dac4af4f7  linux/Antiphon.Tests/20261226-152116-c2e0/state.history.jsonl
b8d3712e5db0178fe631530eb802cf27a1a4bfc592e79233e25333b8cf22c392  linux/Antiphon.Tests/20261226-152116-c2e0/state.json
44b2556aada96cfc421389e1a8fffcde132d29acdf47fd1ea974820b1579c2bc  linux/Antiphon.Tests/20261226-152116-c2e0/tool-copy-authority.json
aed27b244b96544e73757de2208807995d120582b812cc58f325030661bb5ccc  linux/Antiphon.Tests/20261226-152116-c2e0/tool-removal-started.json
7ae9da07e9a0ed318130d78f050784f75dccef09566a144c5eef4fefd6843149  linux/Antiphon.Tests/discovery.json
e461515456581f34ba6b9ce2c1893ccfa580a425abadbdb68eadeddf6d9c856a  linux/holder.json
```
