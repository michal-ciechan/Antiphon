# CARD-2368 Linux admission, rc/2026-12-28

Candidate: rc-2026-12-28-bcf02d065782
Pin: bcf02d06578261e5b535ea7ab85922ecc902d159
Archive: rc-2026-12-28-bcf02d065782-linux.tar.gz
Bytes: 867431
SHA-256: bc8a76419dd37115cce9ea9bfda68ad3e13cde2f3c9c8e767a55695bb26d5bc2

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261228-045836-f3fa GREEN exit=0 wallSeconds=633.4544897
startedAt=2026-12-28T04:58:45.2091006+00:00 endedAt=2026-12-28T05:09:18.6635903+00:00
host loadAvg recorded in the receipt: 12.58 20.30 21.02 3/3742 21480
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=28.0608919 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=95.5755911 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=78.5654326 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=153.8034418 state=green

Antiphon.SessionRunner.Tests run 20261228-050931-bb16 GREEN exit=0 wallSeconds=455.1905969
startedAt=2026-12-28T05:09:37.4481993+00:00 endedAt=2026-12-28T05:17:12.6387962+00:00
host loadAvg recorded in the receipt: 18.04 21.39 21.31 8/3906 17635
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=32.7620847 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=167.103169 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=141.9534806 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=149.4740593 state=green

No pack was rerun. Both validates used --expected-source-sha bcf02d06578261e5b535ea7ab85922ecc902d159 --verify-pack and returned source valid.

Discovery cases equal the TRX cases: Antiphon.Tests 4, Antiphon.SessionRunner.Tests 87 (48 Reset, 36 Rehome, 3 single-method).

## File checksums

```
f9c0acf38c1151ddf2b705320fdb71e0d37fbc58dc7d5583bcfd57f928908604  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/.terminal-publication.lock
d7a45107f73ca9e1e2ef17c6774bbd6c5658f4366702292ba042cd9fa4843f4e  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/builds/bin-c2368-sr/build.log
65f1c78109da3431dd6d7d28423b05ae592afcca4ecc1b02b3465660f941cccf  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/executor-ownership.json
24113cd986792f4f3a8464b69b2e8ecda1d6410bf22b5ddbf1df8daf706560ec  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/executor.log
d9a6da1a3c573dc98a5c4bf4b9b03d199f1a7c17875feb91e7d687291663e0f3  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/git.txt
89f504ebaa9edc2e92a74765c2055387864003c3f75cd80471e996212f53c49c  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/host.txt
a4cd464a8fe44ca640bd096a35d7e950566861d8a4d15b3c6ff97ee693e724d8  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/manifest.resolved.yaml
662ced0257daf5cae59e3addeb7fa47098877312a198a1b7ec4611643f498ccd  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/ownership.json
448b03f0a4954874864895840279e45cc18d656581a6d7bd22770a2bba9898f4  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/report.json
a50536f423e0d6f150b4ff8395054be0cf420a3063da9360eb21fcb8a48992cf  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/report.md
b4877a01bf62bc2319e80ee5c09abbb0ee6b94e77854098f05fb3f419d7bf0d3  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/request.json
39042342c7d59ebcb813c2bf442355d97dc8b3b08dbbc8d13b57e89eca865be8  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
39042342c7d59ebcb813c2bf442355d97dc8b3b08dbbc8d13b57e89eca865be8  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-1/_6434b33729aa_2026-12-28_05_12_23.4921175/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
72038e4c0644171bbce57fadf1ee7495c92c9b79e691183e0b0e3a1fc6795cb5  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-1/console.log
e30d86daee3f363970d87a2e636b0070c63687e5e396c4d4dd154b715a7f2ced  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-1/run.trx
d004d02f6486bf105b402faf76088dfbf1c069c0e636a31126a621e83ac89b5c  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
d004d02f6486bf105b402faf76088dfbf1c069c0e636a31126a621e83ac89b5c  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-2/_6434b33729aa_2026-12-28_05_14_32.4901253/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
cb57b08a936e53692b357e1a5677d013017cd95bd3bec53c17c67278c8004f44  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-2/console.log
b991def83bf51730c628c02725f5f05cc20405e5d881d27e3a72432eed49686b  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-2/run.trx
2162c8a9ab798569e410450d8386e817235e31e1172e425be5912dcf858035d2  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
2162c8a9ab798569e410450d8386e817235e31e1172e425be5912dcf858035d2  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-3/_6434b33729aa_2026-12-28_05_14_45.3943144/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
a3d2b06dd65096fc34b96e7c25ac98e4700d9efa7119515ce9c677fe3d2510ed  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-3/console.log
b31bf32af987c9e753b4a6645c7d6f69a74174ab078b0ec33b37c95b3d028b77  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-3/run.trx
abe2be863f0af3ce4c87d063b452773c70761a91ddb3c79564de75e814bed31c  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
abe2be863f0af3ce4c87d063b452773c70761a91ddb3c79564de75e814bed31c  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-4/_6434b33729aa_2026-12-28_05_17_09.3759000/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
ddcf863fc1f04a1758c5c03c8c11ff6343b3fa0b1c0746aa18623bc70bcf690c  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-4/console.log
3e924c46d8492449a0dc813840f80d89548656e19f1c0c5a3dcfad63e2cc279e  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/rows/CP-4/run.trx
817aa024ed9af7a87019cc49ae3ce5f6b12b0299aa27351fe413dde941c004d1  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/state.history.jsonl
f282f0631fe51b4a33795532ec60ecef9ac307ea05f3812f246ce63a5bb1a028  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/state.json
0861508efcf10fcf2775c2895ff7168ca7f4020c676156ec20b92e7f4511c450  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/tool-copy-authority.json
1a73970cd01fbf9847cededf390108dff311c77aaf93827d83838ff70acd0f47  linux/Antiphon.SessionRunner.Tests/20261228-050931-bb16/tool-removal-started.json
d49f0238d3a9a4bb9e4552e37f52be8e44a50236ad3d4d811dc9f928ccce69cb  linux/Antiphon.SessionRunner.Tests/discovery.json
aa969c3a5431ce0bf3d70264b3ed0adeb32acbcf56fe231923597ffb9d7bf78b  linux/Antiphon.Tests/20261228-045836-f3fa/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261228-045836-f3fa/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261228-045836-f3fa/.terminal-publication.lock
a27141a94a0a6fb0e42efeb00cb28e5edc487aea23e4d0823d356518d331d70d  linux/Antiphon.Tests/20261228-045836-f3fa/builds/bin-c2368-at/build.log
627450c33f5aa8a12fbc86c0ed2c4cba8c6d4476c58f1db24e52d985b15d8591  linux/Antiphon.Tests/20261228-045836-f3fa/executor-ownership.json
d77247333dabd41fb821f8d9658a8f35b7bb302fc4e4466d5d38580cdb9c2df0  linux/Antiphon.Tests/20261228-045836-f3fa/executor.log
d9a6da1a3c573dc98a5c4bf4b9b03d199f1a7c17875feb91e7d687291663e0f3  linux/Antiphon.Tests/20261228-045836-f3fa/git.txt
715b799f14c425daa29427801ed4d05d048f42da8720c2407766d7ac21c5de7e  linux/Antiphon.Tests/20261228-045836-f3fa/host.txt
423d974fc21a8ae389ce8e28d1722b108d9f39b367fc8b93bcdc88486d490402  linux/Antiphon.Tests/20261228-045836-f3fa/manifest.resolved.yaml
86c43aced0e4f3aac66733f4b4e95ea298464aa9cda9201547015a78c34ccdfa  linux/Antiphon.Tests/20261228-045836-f3fa/ownership.json
fbe45d737519f765bf6eea455bd45428903144b7444883ff646b0c75d9fe95df  linux/Antiphon.Tests/20261228-045836-f3fa/report.json
3544d5712fed2d4baeed235c5197757af3d0dab20e66947f26bc3509fcbb2d9e  linux/Antiphon.Tests/20261228-045836-f3fa/report.md
8a65de489d494175d1a9ee5e3749890e77147daf59fb33990668786634b25283  linux/Antiphon.Tests/20261228-045836-f3fa/request.json
3a93e947bf16eb797c25a3770f8c18c9f27793737d6efad1299c7e46b4ef76c8  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
3a93e947bf16eb797c25a3770f8c18c9f27793737d6efad1299c7e46b4ef76c8  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-1/_6434b33729aa_2026-12-28_05_05_32.4058243/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
bcfa5c4398ab58e4e2156bfab7dc4e95a7557a5b113f7c2e5dd9fa1a57b07178  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-1/console.log
40d98210022d70264fed26a7b1aa59b4fc2287bde4fc4cbfead4b381893aea9f  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-1/phase/chunk-e0763a7266ef5ee4fce198210f3c6fafad04f98d468f5732316dae59c635fac3/cases-474-931911d1887843008943f489567c188a.jsonl
27b3e8831b7573fd241ed9a8c12bfbccf1963aefb6abb993091bd85d9084a076  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-1/phase/chunk-e0763a7266ef5ee4fce198210f3c6fafad04f98d468f5732316dae59c635fac3/own-e0763a7266ef5-474-931911d1887843008943f489567c188a.txt
3c73b1ffccb13806eaad4617c7ff15d0b6b2625350b9bcf44ecd38868876a38f  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-1/run.trx
06273e77d7ebcd962239428e0a1a08f559492d73b297f6decbd08fbe42e34d30  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
06273e77d7ebcd962239428e0a1a08f559492d73b297f6decbd08fbe42e34d30  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-2/_6434b33729aa_2026-12-28_05_06_41.7248518/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
2c6dfcf06529592521cb0e4f29a59e10798ed44233af45cd5ce5ad2d9c851b71  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-2/console.log
4cf518f50658611ce0fae99ea09eec372345987e278cd7511d4112111329481b  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-2/phase/chunk-d365a7137992acd38ea651bb0f0e8010bb20437b30b71b802d0818e76ec803d2/cases-15000-e0ce5c406a3b4937bdff9618a8b2a1ef.jsonl
327cb2acfcca64fda6f40cd5fe6a62f838690a08a04331ad6580e02670eae78f  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-2/phase/chunk-d365a7137992acd38ea651bb0f0e8010bb20437b30b71b802d0818e76ec803d2/own-d365a7137992a-15000-e0ce5c406a3b4937bdff9618a8b2a1ef.txt
6f7b0b6d1c0079fb8c09ce645413530ad62064ef3893a08e827934438df7beac  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-2/run.trx
d3ade1cf6450ef88d8026c6ce95d55d98dcbcfa7c168585e19e377b1814c3b22  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
d3ade1cf6450ef88d8026c6ce95d55d98dcbcfa7c168585e19e377b1814c3b22  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-3/_6434b33729aa_2026-12-28_05_06_52.4950596/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
10645c3d6b372af552aa76ffd438115ab2afd7f98af0f334489ee29cff075f39  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-3/console.log
f34a8d6f89373c2b727fff3c7dacf08eabe1e8963d6dc6b6ecbb63721e94a213  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-3/phase/chunk-ce6e3e7b937d6f9be6211e3570e78bccaaf3da44cd62ea802b329b73e46f2250/cases-15438-9b9beeb7d4be429981b769e989f05804.jsonl
5bd12e50cc14d1bcbcac87fc6588ea8d5ce4e69f6982afb1c28314841e96348e  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-3/phase/chunk-ce6e3e7b937d6f9be6211e3570e78bccaaf3da44cd62ea802b329b73e46f2250/own-ce6e3e7b937d6-15438-9b9beeb7d4be429981b769e989f05804.txt
f539f6d50bce7a8337f6faaa276d3e51c5147c8b0347b7cf55c512c6660e25ae  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-3/run.trx
8e022a14a5adb375b2deec3ce86a8f2218de22e4f20b34432706aa2ca9a70efc  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
8e022a14a5adb375b2deec3ce86a8f2218de22e4f20b34432706aa2ca9a70efc  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-4/_6434b33729aa_2026-12-28_05_09_15.5436077/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
1df1ee8548a3837c1fd04d16fdef1874bb0f845e99d96226304ca39affeb8034  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-4/console.log
d07718f5965ab864a6fd7ddbdc51d732bc7c5391c1b1892b91b31a72e60e2f54  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-4/phase/chunk-72ffd25e67ebb809bf8afb3fa67b837f470032cd88a280b444d6e92b194c2eda/cases-19490-c09779b2170846be8b846a135535ed1f.jsonl
2e25e0b1f7e0a70cddc787d92b79ff271585b3ec481d8909c2edea0d10c2e07a  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-4/phase/chunk-72ffd25e67ebb809bf8afb3fa67b837f470032cd88a280b444d6e92b194c2eda/own-72ffd25e67ebb-19490-c09779b2170846be8b846a135535ed1f.txt
ab62f91706857a51fdfe36d9ad1dffde0111e2de00b6b8b232d002a43787a81c  linux/Antiphon.Tests/20261228-045836-f3fa/rows/CP-4/run.trx
c884ed4c505bdd6c3382dd14ba57ddbc84b84606211bce730f0e8965bd1275e8  linux/Antiphon.Tests/20261228-045836-f3fa/state.history.jsonl
b0af0bdf619230da1f30ed3f36c2333485f802b6395c6bdc2bdc0e81ffabfab0  linux/Antiphon.Tests/20261228-045836-f3fa/state.json
6937bb85d64a5c71349f0c481d98c4ded025661e6b2e17c80716c46bd9907954  linux/Antiphon.Tests/20261228-045836-f3fa/tool-copy-authority.json
ea45561c449d386c1b331a2860acbe3851eab547f6f6c6172d865de1526911a1  linux/Antiphon.Tests/20261228-045836-f3fa/tool-removal-started.json
e98fe0de40ece688278a3687b7ee240d75977c4d16f316590c65eceb7bfb5ef7  linux/Antiphon.Tests/discovery.json
52d715f7652debe4bfeedb78509622a45e4a1d8560de9dc23b10d1969a52c185  linux/holder.json
```
