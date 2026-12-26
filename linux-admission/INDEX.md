# CARD-2368 Linux admission, rc/2026-12-26 second pin

Candidate: rc-2026-12-26-820ab4d22736
Pin: 820ab4d22736987caf092a441c03c3216dadfea4
Archive: rc-2026-12-26-820ab4d22736-linux.tar.gz
Bytes: 865655
SHA-256: 34d97df2472d8712dbe67780f24ee6c1343174f5745813148b42574dccf7d675

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261226-035801-5033 GREEN exit=0 wallSeconds=363.7666576
startedAt=2026-12-26T03:58:06.3436383+00:00 endedAt=2026-12-26T04:04:10.1102959+00:00
host loadAvg recorded in the receipt: 14.75 26.60 29.48 3/3246 25531
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=36.6445396 state=green
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=46.3317278 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=28.0160656 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=65.6855302 state=green

Antiphon.SessionRunner.Tests run 20261226-040422-cdfd GREEN exit=0 wallSeconds=84.2788117
startedAt=2026-12-26T04:04:27.4611806+00:00 endedAt=2026-12-26T04:05:51.7399923+00:00
host loadAvg recorded in the receipt: 14.31 21.27 26.19 3/3390 25854
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=31.02504 state=green
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=33.1876465 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=10.5048365 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=18.2564706 state=green

No pack was rerun. Both validates used --expected-source-sha 820ab4d22736987caf092a441c03c3216dadfea4 --verify-pack and returned source valid.
Staged copies of both packs validated the same way.

## File checksums

```
a272c300eefdeca85bd0c0341087614e498bbeb272ac9ad6abee96c9e7c012e7  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/.terminal-publication.lock
616531e690e700d2b2cc74d55c7aa2cb17d7d8bc2d10f70ca6019d55925314dd  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/builds/bin-c2368-sr/build.log
d8cb2d20bccb04846c9b4ad03c5b3a76cf78b367100c34cf0319cab5c49039c4  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/executor-ownership.json
38e722590d38b492a38b8025cf42e75276c76b1cc03690461bf5c620dbb39930  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/executor.log
9a40e791f08632f197403a6829222dbeb26a512c0ffffb97c2dc56c159357fda  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/git.txt
3b38f6d74581d3a777581ab3f105bed298f7785d071ad8753e5c89eb50b52110  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/host.txt
96fdd24450caa445f1c2bd8a5e688df3402cf680340570d73d70e23635764648  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/manifest.resolved.yaml
bec371f7303183911dce8b610bfb6b7f39ed04a299245cc9fc3ac051eabef427  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/ownership.json
ef945571dbf81df25c90368bf07614cf56f33d24fad9bac4b7e2340ec19a7dad  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/report.json
72e9b7629ba4e17a916c6f22c605f6f144973fb6a8e357d7da5509b4e687d1fa  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/report.md
60247773d3e3cc71c7adc0fadd86539aab0e033e3a0369d15fb2a10ee1b2ff04  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/request.json
502a6cda83ef9186f9dee268df52162dac90bfee45816defa2762db793f02090  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
502a6cda83ef9186f9dee268df52162dac90bfee45816defa2762db793f02090  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-1/_331702c4d544_2026-12-26_04_05_31.0692489/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
ff858c51a00015710dcf35d210120b05f22e804a593ebec595119e330b38c6e0  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-1/console.log
32c1e30795d37072b627490841459ca43fd2fd861af2602172365f4dd285be82  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-1/run.trx
def44e20ea8a550a0738000bf30282fa4411a54a42a3ba9813bd6ceb715ea878  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
def44e20ea8a550a0738000bf30282fa4411a54a42a3ba9813bd6ceb715ea878  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-2/_331702c4d544_2026-12-26_04_05_28.5497306/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
cf9e75fe8e1ad72a43a21e7d70d515a71b11c816d1df6cabdd491e4ac4ebd396  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-2/console.log
2e5a46e7bf21aca994dea0f3490cba0298cfe70ee0b40073d11062daa9b74dd0  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-2/run.trx
18131a46128150f0b824299b7f3aa69e80df8146b2e91bd64aec9e31d934a4b2  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
18131a46128150f0b824299b7f3aa69e80df8146b2e91bd64aec9e31d934a4b2  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-3/_331702c4d544_2026-12-26_04_05_39.1846167/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
db459e70448a393dc25b7dd051dccd14e962377d2786a81e5ba8ae31d97b2add  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-3/console.log
fb4f2ca53e5ce1c1e27a75d6f11049cef9d43f750998e5eb934eac11f0df1c56  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-3/run.trx
7a037b937ff1efdc7a369f909a9388be9dc5fc81ba0b214a649954f8d95672b2  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
7a037b937ff1efdc7a369f909a9388be9dc5fc81ba0b214a649954f8d95672b2  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-4/_331702c4d544_2026-12-26_04_05_49.5874437/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
9f96e697e235a855794d89755ba9f49900ad5741100433b0c0d16ff40459c5ff  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-4/console.log
2d5895c52dabedc2d9e9270455a026b70e85092ad0635c3c734c54e9dfb69973  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/rows/CP-4/run.trx
26a42d655d60a55770b3d83bf4c94c21f1bbdbf4987ba2030da3d8340c54fb63  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/state.history.jsonl
52ecacb12d830854063841d65c4e2a934cd64e04e6dcceb5727da187df7556af  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/state.json
c373090d2a5c25f71aa8123a3aad2b94c97ed3deafca15e3fd09e1bf18bc98e9  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/tool-copy-authority.json
eefbbbab9cda0ea4af8a4efed6f699c28f4bb294d32d48883c1319022b3e2854  linux/Antiphon.SessionRunner.Tests/20261226-040422-cdfd/tool-removal-started.json
001055df3d4168ada12651a9361230f32a646ede8ff1af9fc9965448f7e13d1b  linux/Antiphon.SessionRunner.Tests/discovery.json
87a7f978f36e1c96ded2db241361c679374363c2bf4c901de3cc21ef6bbf6faf  linux/Antiphon.Tests/20261226-035801-5033/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261226-035801-5033/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261226-035801-5033/.terminal-publication.lock
81f8d6138a7282d91d599bdac6e898a201825179abdd4b6c9518368b5bd5f05c  linux/Antiphon.Tests/20261226-035801-5033/builds/bin-c2368-at/build.log
44ae54f9618c3216961522f014a7c7110be14f4b6eed525cdfa5854b35d8fb4f  linux/Antiphon.Tests/20261226-035801-5033/executor-ownership.json
da3dfb2734662c727af56ec4a55d9b80ee85a14c2ba13f6b38f508ebec6f4493  linux/Antiphon.Tests/20261226-035801-5033/executor.log
9a40e791f08632f197403a6829222dbeb26a512c0ffffb97c2dc56c159357fda  linux/Antiphon.Tests/20261226-035801-5033/git.txt
eface51e45e6e6ce9fef8316aa38014ba6143615617c3dbd1ad9993e1b5eb21c  linux/Antiphon.Tests/20261226-035801-5033/host.txt
8cdda95094ea91fa92f6767c195ad41eab05dd044a81e9cce68d00ec4a75893d  linux/Antiphon.Tests/20261226-035801-5033/manifest.resolved.yaml
13e26c1e8c5be5846daaef89ec0a24d6b1b5fb01c45c54dc4912bf3f448b099c  linux/Antiphon.Tests/20261226-035801-5033/ownership.json
6fa887bae0d56966d463257e78e952c317602b9de7c5b08963627b1f5ce6be70  linux/Antiphon.Tests/20261226-035801-5033/report.json
8c38f0ab0e2b090b018be03c3a42f229d90a75a8d445e348c85228307026bafb  linux/Antiphon.Tests/20261226-035801-5033/report.md
101566dfde9befae1cbbe0e4ecda743988fde9d7d486ea00f6fbe8edde3ec2a1  linux/Antiphon.Tests/20261226-035801-5033/request.json
b154ef748fba97048f6fd7f6bc717d5a8ee30f9968a2147a3c1f3b8b41496a3d  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
b154ef748fba97048f6fd7f6bc717d5a8ee30f9968a2147a3c1f3b8b41496a3d  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-1/_331702c4d544_2026-12-26_04_03_00.6466349/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
ae1d5908426bd26d92cd7bb67565f1dedd60020b69ad63ac3e73df7097bc7251  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-1/console.log
27a56169dc5124fedf31db05b4c39d68a907a6826e9cba67674bcd6ecafaa912  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-1/phase/chunk-2d220bf76468e0bf17a42aa5157a92dcf15c356f4805500d77b49fdf9d14f02b/cases-929-c789341f954d46a0bffc4dc788ef78aa.jsonl
a2dec770845df2595bff19cb5f1faaaca14a5cccf6e5d71748aec7522cded577  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-1/phase/chunk-2d220bf76468e0bf17a42aa5157a92dcf15c356f4805500d77b49fdf9d14f02b/own-2d220bf76468e-929-c789341f954d46a0bffc4dc788ef78aa.txt
0cc373785da1ef7a3cdea6c6bce13b94b8d1199568f2837ca8f2c83aef27f161  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-1/run.trx
87aed191c5024a854c8fe0202770230ced11d82b479953a5c7ec415b180d9bbd  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
87aed191c5024a854c8fe0202770230ced11d82b479953a5c7ec415b180d9bbd  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-2/_331702c4d544_2026-12-26_04_02_50.9551881/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
d698c3e362649327840adc4a859992809371a064a2b227f28a00b46507890201  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-2/console.log
3787aef44dc99b7a2a58d3834ce101b98b37a377f21c01f9b7d6a871f3d16d93  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-2/phase/chunk-e94615a1e52f682e4885e32f739db2ea1c6dfbca69befd12fbad3880505e7e7e/cases-1899-d91a393f96f44210ac4604c2bb7b4932.jsonl
9227d8911ed94c6ed39991eda34da07709b932caa3bd232e4158d0083954f85e  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-2/phase/chunk-e94615a1e52f682e4885e32f739db2ea1c6dfbca69befd12fbad3880505e7e7e/own-e94615a1e52f6-1899-d91a393f96f44210ac4604c2bb7b4932.txt
3e605baef5e6d9d577e84d199f727d52f3b5e80d15ca87096ac4d5190a6bb435  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-2/run.trx
ca2aafd041f660625e73ca7d6f49bbe894acad72b0a447ebe46075aedaba3a33  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
ca2aafd041f660625e73ca7d6f49bbe894acad72b0a447ebe46075aedaba3a33  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-3/_331702c4d544_2026-12-26_04_03_19.6662483/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
6e733c0772f07bbc4acaecc5a948e6420d52b8b64492316b6ceb8df96bbdd4b3  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-3/console.log
3154ca5cef653ea68477e83781068957eb39484b9ade49ea86e4455f3ca26a07  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-3/phase/chunk-fd0b0f2e161af960bf5b0d42264c364c7ed9ed04beaf57ed21bdf5b5f601322f/cases-4737-7337bd96954b44efae64d6dcf85662f8.jsonl
494a29335a4b3aee8bf1a7cfd15739f2b7503913bd0a6d2a7fc3a05b7fd6d362  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-3/phase/chunk-fd0b0f2e161af960bf5b0d42264c364c7ed9ed04beaf57ed21bdf5b5f601322f/own-fd0b0f2e161af-4737-7337bd96954b44efae64d6dcf85662f8.txt
ca901a836c0edb275a8d9f29150fa3cd3790dd4cdfe245af1bd471d18b0823c8  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-3/run.trx
52410632dcf165b06bdbca5bf65876697b95a9cebd27ffe16e1d2ade1094fe54  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
52410632dcf165b06bdbca5bf65876697b95a9cebd27ffe16e1d2ade1094fe54  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-4/_331702c4d544_2026-12-26_04_04_07.0145746/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
40305f12ddb468b37c83374e1ff13aa34b75d303815beaffb8362e75e5cb22d2  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-4/console.log
ca50891737a1c3254e17f18c06744c280fad2d6a18372ea7ccc1ca7529e84cfe  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-4/phase/chunk-b07a3928e71658e656f82d1fb0e238874f16ae3789c1ec65a1833b35bbca6eec/cases-8594-474d9edcde7f4d95961b143e8bbaca48.jsonl
c37e6865fef903ede0765774bde46c7bc2efaa82eac60882908a047eab255aee  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-4/phase/chunk-b07a3928e71658e656f82d1fb0e238874f16ae3789c1ec65a1833b35bbca6eec/own-b07a3928e7165-8594-474d9edcde7f4d95961b143e8bbaca48.txt
1886afd26922dcfd2e03e57143ca2e02e551d81be5466fb2a009e00e3147dccb  linux/Antiphon.Tests/20261226-035801-5033/rows/CP-4/run.trx
e8ead6134994ca57912b0a6ae671d8838d4b25fc163c7173163b34808d152199  linux/Antiphon.Tests/20261226-035801-5033/state.history.jsonl
a893c00d76bd3398ad1c7a14dff9e5db14e69dc35c7abc07a99fcf1c323cd0cb  linux/Antiphon.Tests/20261226-035801-5033/state.json
2040c69f3a75e25b1b0f91bee705536bff77009d7ca4b9019fba909be483a238  linux/Antiphon.Tests/20261226-035801-5033/tool-copy-authority.json
de201d092a6c61c04240f5a2c6b6d5b03fea393c5b6888796c7c834e8f182838  linux/Antiphon.Tests/20261226-035801-5033/tool-removal-started.json
103c0b74035d0de0b2620f8e19366aae5a0a5018ec1b222cef6a81cd5b8bd07a  linux/Antiphon.Tests/discovery.json
21f26839c49de94a7aa9756a0d911fcf4aed4debfb65f5a2fa01d11f98408b6e  linux/holder.json
```
