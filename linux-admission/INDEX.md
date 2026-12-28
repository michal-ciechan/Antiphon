# CARD-2368 Linux admission, rc/2026-12-28

Candidate: rc-2026-12-28-7501a3243271
Pin: 7501a3243271c5f54ef7e415ed87eef1f628a957
Archive: rc-2026-12-28-7501a3243271-linux.tar.gz
Bytes: 866237
SHA-256: 5c9c59aa6aae5b9765f5e193c2890c42eccb935a54e4972d5ff4051ebb715dd1

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261228-073229-ff4a GREEN exit=0 wallSeconds=754.1823202
startedAt=2026-12-28T07:32:41.3461562+00:00 endedAt=2026-12-28T07:45:15.5284764+00:00
host loadAvg recorded in the receipt: 17.88 23.00 24.90 5/3908 22612
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=14.1054641 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=105.3517698 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=110.7093802 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=336.5507279 state=green

Antiphon.SessionRunner.Tests run 20261228-074536-4294 GREEN exit=0 wallSeconds=415.6490263
startedAt=2026-12-28T07:45:41.2825294+00:00 endedAt=2026-12-28T07:52:36.9315557+00:00
host loadAvg recorded in the receipt: 22.50 19.47 21.87 8/3953 20830
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=27.9119866 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=40.9986874 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=133.4233831 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=190.447221 state=green

No pack was rerun. Both validates used --expected-source-sha 7501a3243271c5f54ef7e415ed87eef1f628a957 --verify-pack and returned source valid.

## File checksums

```
31406fb165b22ec523ec68b2fd8b5d4c36fc62ee0145b9795a33042d8fa3dd7e  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/.terminal-publication.lock
270e629e9bcafc4bb65e32a608825603a3a299a94ffbf82647b4228ec4b2d542  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/builds/bin-c2368-sr/build.log
5f915dd438b104fb0d47d7190925cfbaca74c62aef214ae565f58b22381940da  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/executor-ownership.json
feb9a21afbe1be9d3ea920daa48359d8839622c7e4213bb583b997584690f3d1  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/executor.log
8dff3aba95d741b10342206844911551c0945fe6c88d722f5cae87cb9d09d7b7  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/git.txt
23fd554eebd5931e6a7e598c308e1ab3ffaa223b7df5ca92db68e12ef485bc51  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/host.txt
7aec031b524192b9e003cf24db65a99360a93615a31d0896be68b8921c161718  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/manifest.resolved.yaml
9175b0bce4aa2d2e96cb0f2639b0e7aac1f3d5e8bc2e0bd0eff5dc6ae08c32a6  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/ownership.json
4f0e17c3ba2346586cd4d420033694ebb05383d28f7cbb75e43c916a660c972b  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/report.json
0bad9297cabc40d375d01bce6f490941efe847d95f43688fdf6d17250561e3fe  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/report.md
11e61679dd296a482aba06fd77da4480787d7fd61b27e8a4a2114ec18feb03af  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/request.json
e7afd7b4555e039aa728dec273d1d487a6bc00e9db3d8bb8a106f2eb17d999a8  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
e7afd7b4555e039aa728dec273d1d487a6bc00e9db3d8bb8a106f2eb17d999a8  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-1/_6434b33729aa_2026-12-28_07_49_08.8826006/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
a8f47f18679e8bd32e44ef98188227b3d04dfd3521e3e421dfdcd8d971f830a6  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-1/console.log
16ef5e733084d097ee49ceebeff99711cc83bc9fa737a9793b629da223aebffe  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-1/run.trx
add4c660ee3e0546fcd21f7cd8574f86f9418c5dbe1d8a39079f918d9614f7ed  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
add4c660ee3e0546fcd21f7cd8574f86f9418c5dbe1d8a39079f918d9614f7ed  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-2/_6434b33729aa_2026-12-28_07_49_20.7248188/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
c92a2890e7afc02f3f4433dcf9e0b06b980117a70bfe7625a2bc550441b634b3  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-2/console.log
0c7ea5085b0a5468e4edc7686137f5d7bae02aff7eebe5c65d3ada9d5c788af2  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-2/run.trx
c6f106e34df3235deaf86130a6e67fa6a31c19b0d905a02995935c5e67b7ddb5  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
c6f106e34df3235deaf86130a6e67fa6a31c19b0d905a02995935c5e67b7ddb5  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-3/_6434b33729aa_2026-12-28_07_51_21.4570876/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
d224c7b9e64658632a1277655d7976be158b63fddf6c1e2beb02afa64c7b0155  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-3/console.log
494e33861e43a7a02536dbcfb8c9cdcab7229d20133899e5a0eb8e0a007a7023  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-3/run.trx
c8779f29c8f227878ee0a8b889f7dec16dac87c9774f656eea407f4948a42c3c  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
c8779f29c8f227878ee0a8b889f7dec16dac87c9774f656eea407f4948a42c3c  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-4/_6434b33729aa_2026-12-28_07_52_31.4438758/In/6434b33729aa/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
a9e1371c2027195ac47cad1bc24002861ab123eb0f42f1f477df61b0a2a535e8  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-4/console.log
0c1e28bc05c0592a96e94c1beb05516dbc71ec8d5d0eb152e1d55869d628b577  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/rows/CP-4/run.trx
2557ab116f61cc9e1686368cf49bd7bbd5972b5f0e8e647ec202f498939b474f  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/state.history.jsonl
59b80b6be86a8bebe50a183b946a04598962394d5b2ecaf8f0c8ebe980b27c5d  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/state.json
6e44da3521ba879049750b3a8a9d7a13d4813262ca9fae2981dcb0beec99e925  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/tool-copy-authority.json
2c77eae0501baea305ec6e0dae33304ba3c74c037cb4ba89fb286dd664f4e41b  linux/Antiphon.SessionRunner.Tests/20261228-074536-4294/tool-removal-started.json
a8d6a7e113604e9fa950f0ea7aea099a83f9ce9209c95e7a4c2347cdb02055fa  linux/Antiphon.SessionRunner.Tests/discovery.json
f0fe9936c8e92cf6a6c7d4a2e0015575317a91912851936e64c9a488135339cf  linux/Antiphon.Tests/20261228-073229-ff4a/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261228-073229-ff4a/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261228-073229-ff4a/.terminal-publication.lock
afbc32dcf1d0fc2a34a93d77fb71ae1fe7a343a7459f6774eca795c7b305078e  linux/Antiphon.Tests/20261228-073229-ff4a/builds/bin-c2368-at/build.log
de115cd5878cdc22cac2e642b4d6c7b5ee34d5a6645609d7c9b625815014fb93  linux/Antiphon.Tests/20261228-073229-ff4a/executor-ownership.json
87027dbbcf6057dedf92b577e63775d8b08f6f2402e84e810deebdae262a2019  linux/Antiphon.Tests/20261228-073229-ff4a/executor.log
8dff3aba95d741b10342206844911551c0945fe6c88d722f5cae87cb9d09d7b7  linux/Antiphon.Tests/20261228-073229-ff4a/git.txt
43d4ac560776d765eb348457b3019d81a8122013246755e461976b59e298a9d8  linux/Antiphon.Tests/20261228-073229-ff4a/host.txt
169860e4df1d324d99630426e928b544a04863650d4f829d172e644c320d5544  linux/Antiphon.Tests/20261228-073229-ff4a/manifest.resolved.yaml
543c1cbe33cf436857ba0f23cf1d02a613e4b90710da4ac9d163e7609ba4087b  linux/Antiphon.Tests/20261228-073229-ff4a/ownership.json
ed72720510e5b4eb190b1deb1dd5e60560b9162f762939704acbed663d3a70f2  linux/Antiphon.Tests/20261228-073229-ff4a/report.json
8bef0925d83919f71b883f2448a69b0ad72b482a72723d28ae8c1d7ffdfe2117  linux/Antiphon.Tests/20261228-073229-ff4a/report.md
987008148edf45ef55414a1d3736e6cde2523f88612c9bc3f279c487a6dfb8f7  linux/Antiphon.Tests/20261228-073229-ff4a/request.json
00891b14e76d18b7635b6dee3f5694b84d94be0035fcb30651285f10d81439d5  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
00891b14e76d18b7635b6dee3f5694b84d94be0035fcb30651285f10d81439d5  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-1/_6434b33729aa_2026-12-28_07_38_02.2941447/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
e397a6a07fb7646877939f0ac5014a46a004c5c2b004e8a5c6b3b62558ef953d  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-1/console.log
be2278193ad1e15a45a893aecebb4414156adfbea56d365e6e597d261362234f  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-1/phase/chunk-a0bf5787dc735c5e131e036265914c388cc0758a0f46d34833e193bbd41d4f89/cases-25972-97b0ca1be57e49b5b6f6ef9ae58f8bb9.jsonl
df6958ba077619b0b103eec1bc2a134646df4c3d5472d26cd4b6d77b86eaf2f2  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-1/phase/chunk-a0bf5787dc735c5e131e036265914c388cc0758a0f46d34833e193bbd41d4f89/own-a0bf5787dc735-25972-97b0ca1be57e49b5b6f6ef9ae58f8bb9.txt
70c38985d643814dafd4586387228fac174d9fa95bf5bc1be7d61241f313aac7  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-1/run.trx
007b6bc977921d3d3599ddccd30d1e02f6d5e34ab42646a903d5272d74f68bdc  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
007b6bc977921d3d3599ddccd30d1e02f6d5e34ab42646a903d5272d74f68bdc  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-2/_6434b33729aa_2026-12-28_07_39_31.9285887/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
406953c5a0f409e5f4db4f1cc8644256a47676ba48c868e58740c62f36ed5229  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-2/console.log
153a4e20ceaff82d7d7381c6f6278f1715979e3c9e6b556bc45c9615f0309d1c  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-2/phase/chunk-87588d638939f0b8d2584535b937ca194b249113917e9e76437d8575f84120f0/cases-604-cb46cdecd5b94a89a138933b85571349.jsonl
a1e9e0c58d71c89653ffff4d9f8fde2ecbfcd33ced420aaa6b92079e109122e1  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-2/phase/chunk-87588d638939f0b8d2584535b937ca194b249113917e9e76437d8575f84120f0/own-87588d638939f-604-cb46cdecd5b94a89a138933b85571349.txt
6bead8e2ec7b20743923d476686971f40d183e840eab570b9b4e866457a6d5fe  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-2/run.trx
323ab40004370632c6396ff79e6cc6563fa41fb72acadf7d9a81cc752e939206  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
323ab40004370632c6396ff79e6cc6563fa41fb72acadf7d9a81cc752e939206  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-3/_6434b33729aa_2026-12-28_07_39_53.2954839/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
739c8c292ee8c8cad5262d60520b7cfd072be9772a43c762fd745e7c1d6f65f7  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-3/console.log
a7b2b4b3ecfab52a0422e0388da8b404df865ee801d295c56ec0639d24b3bdf7  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-3/phase/chunk-2f198507227b4f99ef2ee00c35e3db7e2ed6a9655d31131deda889578b36d0b3/cases-2420-4d2656e0f6f647d198e305288172c9f4.jsonl
af70cb42cd31e0da7882da7edb59616eba53ce85bb3759b751b73a21b89a9dc0  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-3/phase/chunk-2f198507227b4f99ef2ee00c35e3db7e2ed6a9655d31131deda889578b36d0b3/own-2f198507227b4-2420-4d2656e0f6f647d198e305288172c9f4.txt
17e5428cf210e4957422333a45b4300d1bde6a29f4bbcd04b1170d96f73e676d  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-3/run.trx
48267de625c0144db4b58284eec594c390887ec0580334be51d57654f629dbdd  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
48267de625c0144db4b58284eec594c390887ec0580334be51d57654f629dbdd  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-4/_6434b33729aa_2026-12-28_07_45_12.6957146/In/6434b33729aa/Antiphon.Tests-linux-net9.0-report.html
8a8b1964567d28366f9c820c3165d0ea53424e83988b814ba1f398cf742d4963  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-4/console.log
082bff48883d803baf9933a999456fd3ef6781ef05837843cab60098a151a957  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-4/phase/chunk-747e09eee1a78e943efce17da1aaa52dd0cfe2637f93336d6931ce2d60a6bb58/cases-20302-7813c0294d084ac8bc9b1e8b58347821.jsonl
4a0e531ff7f4143d0053f46b77aa54c60982b32dc96930544122dfac0df416a4  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-4/phase/chunk-747e09eee1a78e943efce17da1aaa52dd0cfe2637f93336d6931ce2d60a6bb58/own-747e09eee1a78-20302-7813c0294d084ac8bc9b1e8b58347821.txt
297601a1f0b7d96de16eb777451cefbbc74cbcc00f5a997fe23bf4101c5f9553  linux/Antiphon.Tests/20261228-073229-ff4a/rows/CP-4/run.trx
c936a36de2bc131c7554998727680a23c024d2e3a5dab27401e893a020e5cb21  linux/Antiphon.Tests/20261228-073229-ff4a/state.history.jsonl
a6c4341338ec6e4a87bdcabe844bf2972379a7d52644c47cff0f047d392a1a91  linux/Antiphon.Tests/20261228-073229-ff4a/state.json
0fab1562ed40d357395b25cb3735fa3cab382c528117256ab2c26383986d229d  linux/Antiphon.Tests/20261228-073229-ff4a/tool-copy-authority.json
2dc7fc4b48ba9a57b2358522a8fd5f7f3b81ffe4ace8e3f0cf1444048e171f7d  linux/Antiphon.Tests/20261228-073229-ff4a/tool-removal-started.json
41041fc6ef9530c19b3db26ccf885d7dda2c4a545606f72ee7c3c5172aa7e769  linux/Antiphon.Tests/discovery.json
2f0d4c3d7033a9b1b078063dddd97ebaeb94327086c5e912a8436c6f0b2c22b3  linux/holder.json
```
