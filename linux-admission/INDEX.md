# CARD-2368 Linux admission, rc/2026-12-23 attempt 18

Candidate: rc-2026-12-23-4cc0a91cf320
Pin: 4cc0a91cf320b7b677d77c533fafc8270ecf9273
Archive: rc-2026-12-23-4cc0a91cf320-attempt-18-linux.tar.gz
Bytes: 869915
SHA-256: 8522fdac67fffc229daece1f2419017b7fa95419c73b43444c85454fc0e52b96

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261225-190459-d722 GREEN exit=0 wallSeconds=440.9524605
startedAt=2026-12-25T19:05:08.962925+00:00 endedAt=2026-12-25T19:12:29.9153855+00:00
host loadAvg recorded in the receipt: 21.07 35.30 34.23 10/3454 28462
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=13.9326973 state=green
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=22.3166252 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=12.2934432 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=64.0670272 state=green

Antiphon.SessionRunner.Tests run 20261225-191245-5bbd GREEN exit=0 wallSeconds=77.960117
startedAt=2026-12-25T19:12:52.9811084+00:00 endedAt=2026-12-25T19:14:10.9412254+00:00
host loadAvg recorded in the receipt: 18.25 30.62 32.68 23/3591 4695
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=10.7589425 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=8.4505912 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=13.2857027 state=green
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=36.4902705 state=green

No pack was rerun. Both validates used --expected-source-sha 4cc0a91cf320b7b677d77c533fafc8270ecf9273 --verify-pack and returned source valid.

## File checksums

```
3c907b14e362f502ae4a7edb51b785286d8289b199c2a524e30cfffa05666404  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/.terminal-publication.lock
54145c4b72569ef5abdae53c476a92d9a9ee544668da2aebb2edbc5598acc8b3  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/builds/bin-c2368-sr/build.log
71e170eafb2bea1d694320bc8ac1fa3650e5291b10aaf7761dbbda9a5606649b  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/executor-ownership.json
49e19d65530796499fb094b0e3c4ef94069eda25620fdeef300fa9dd2430d7d6  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/executor.log
d48471240a6a3f36094578d9dc8044635d59b9a8a8ce19b2ef3be316424184a7  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/git.txt
2a62087522535dcad2686f706d1361a155066d399295db3908412da7c324f0f2  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/host.txt
96fdd24450caa445f1c2bd8a5e688df3402cf680340570d73d70e23635764648  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/manifest.resolved.yaml
8844e67958715e32625fe8aa71351bd73f66426681a5333ee6ca01a85777bbdd  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/ownership.json
9cddf7692fe9f7ce3d96e3f810b6683ee682f577495d3e40c1ad35c56b053105  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/report.json
63ca0eb7df698d20e8e0b054a09ee0f0cea5d5379517b08aa49edae664a6ec54  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/report.md
1e88cdb96d9174a330fabd9dd01a20f1a40bad2cd11d197589fa91ed0fed23db  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/request.json
4285f229e6e01db9356638fe0340a148ab54d2e80029d8794e47e7e1148dd418  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
4285f229e6e01db9356638fe0340a148ab54d2e80029d8794e47e7e1148dd418  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-1/_331702c4d544_2026-12-25_19_14_06.1571040/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
66edc0c390627871f6a1867c9cf4df7153a39dc7b6e16c5eecd889e2995c7663  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-1/console.log
15dbd2b185a7c1e07e1d0187018b50ce1c73e8b26ec8b9c5f52fa4af382cf6b9  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-1/run.trx
eb5d3be02a466a7e434548e4d8cda41b7ff17da09879a4d4226d05082cf999fa  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
eb5d3be02a466a7e434548e4d8cda41b7ff17da09879a4d4226d05082cf999fa  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-2/_331702c4d544_2026-12-25_19_13_40.4011816/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
9a69005d27c640bd47d92e83df4d48e836bbd13eca153268e22f3309f53da4fc  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-2/console.log
ebba5f0a74693a5eed6295dd2ecbe89fbd21baf81bffedeacacfa163d65e7eba  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-2/run.trx
fcc8559dd2eae82d0d7491951fb28def5f7f7603f00059490624868ea52b5b81  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
fcc8559dd2eae82d0d7491951fb28def5f7f7603f00059490624868ea52b5b81  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-3/_331702c4d544_2026-12-25_19_13_49.1870621/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
d3afa6f67bd9000183b99a36f128b6e191d8254d62a3ffd75142611fcceab3d3  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-3/console.log
813ed0688440c3820bcd5da10d4117ef0c9cdf70923672922ed7d97358504d36  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-3/run.trx
99e48ef4a7b7313d7509044b33d93d545bf2fb21af657f0886d5ea3861811ef0  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
99e48ef4a7b7313d7509044b33d93d545bf2fb21af657f0886d5ea3861811ef0  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-4/_331702c4d544_2026-12-25_19_14_01.9439033/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
5918bd6d43d7485e1c4b9691bfbe82ce701bca1c2a1eefc34ed1c579b9627187  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-4/console.log
cf37de1a742e165da6ab1a26f6f163f4f5d166918c7b405c849681241029ccf2  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/rows/CP-4/run.trx
da6c55f9b3388900d957147f3a191a20503cb66ae0b68913723f5374b7982153  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/state.history.jsonl
051c36fae33e27cdd8a49b838e00db3705e10b8ec422613841f540557afc2d2f  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/state.json
ddf6b7f497c57d1671def362e6dbbc4e654f0ae24189e14a8ee06d8b35d63728  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/tool-copy-authority.json
f2e12f17b24101c3a551fc831ff2ab96a2e448f52a7d92c58df45f20e42e03a9  linux/Antiphon.SessionRunner.Tests/20261225-191245-5bbd/tool-removal-started.json
142746344d02c4c0702aedd73a3b45ad681b1ddd6359f67f4e683dba5b6dd8b4  linux/Antiphon.SessionRunner.Tests/discovery.json
f935ab01ca3de0e446b3d6474404f32558aa2df9b0675533e79f615e515f209f  linux/Antiphon.Tests/20261225-190459-d722/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261225-190459-d722/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261225-190459-d722/.terminal-publication.lock
f8c5d4ed72d4fc067fa938b9a2d3b3ba9b79de4b5fed7c3aaa3cb3bb8ab786d2  linux/Antiphon.Tests/20261225-190459-d722/builds/bin-c2368-at/build.log
1e155d0612a67838009bb38bed888aab3cebe8b01df3b84e310da492c886ccad  linux/Antiphon.Tests/20261225-190459-d722/executor-ownership.json
683d0c6c9c38998458f5d65547d215a3e114b5e0deca58e4f86a01fafd9058c2  linux/Antiphon.Tests/20261225-190459-d722/executor.log
d48471240a6a3f36094578d9dc8044635d59b9a8a8ce19b2ef3be316424184a7  linux/Antiphon.Tests/20261225-190459-d722/git.txt
f03c12558666f61004481859615e1aadb87046765888976adc47d12e766397d3  linux/Antiphon.Tests/20261225-190459-d722/host.txt
8cdda95094ea91fa92f6767c195ad41eab05dd044a81e9cce68d00ec4a75893d  linux/Antiphon.Tests/20261225-190459-d722/manifest.resolved.yaml
7b57b3ddbdf33e9d8508e2915c8350b960209d2025d037c3e583e33719dbc70d  linux/Antiphon.Tests/20261225-190459-d722/ownership.json
f41e1d7619f9650d5ba3c411c41a6d2961fafd5bff67ed15932c08c69882c003  linux/Antiphon.Tests/20261225-190459-d722/report.json
6756137bb88578a7735f669c854b297cbd6c39559552065400e4b3f021c77170  linux/Antiphon.Tests/20261225-190459-d722/report.md
a021cb6a9cb7f58c33074112f8c13281abb1bdf2aa59bb2a7013a05a22617621  linux/Antiphon.Tests/20261225-190459-d722/request.json
a30fd82e887ad990affb5911b22b8af78435b5337cdc85100362f0d7c7ba3ab5  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
a30fd82e887ad990affb5911b22b8af78435b5337cdc85100362f0d7c7ba3ab5  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-1/_331702c4d544_2026-12-25_19_11_22.9003248/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
3195a26f3ebcda87b5ddfea609a584f1c0b3d85faa4dab2d1810ba09b0b45bae  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-1/console.log
369596e7e433f6919cb4cdfa4a9ff040c38f5a2a9b6dd6ee98569b0e5af8ba25  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-1/phase/chunk-85cfaea4a569f0e789ed608cac4f0d9e6a42123dadca93cc3198ad75bef4d115/cases-23076-b4e8a1e331f44693ae98ac0d7bd5e953.jsonl
298c3e85b08546276331979430a2ac42516a35a3639f54198bd0ce54de1949e8  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-1/phase/chunk-85cfaea4a569f0e789ed608cac4f0d9e6a42123dadca93cc3198ad75bef4d115/own-85cfaea4a569f-23076-b4e8a1e331f44693ae98ac0d7bd5e953.txt
2670d59547748d933af129f43a9029dddb741cc5dbed0e8eb594a2c3586076eb  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-1/run.trx
a9418cd4e2a27e0e6cdaa4a718d14c43328b340ff4939e4bb4e0b2d905eac55e  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
a9418cd4e2a27e0e6cdaa4a718d14c43328b340ff4939e4bb4e0b2d905eac55e  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-2/_331702c4d544_2026-12-25_19_11_14.5312159/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
b3f251699be7826ff8d809f9aecf1637604260809b8a5c5f2704d2caa1bd713e  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-2/console.log
56eab829321367f7d08733c827cb2b29729308db8d02c61d08ff9720e90daf8e  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-2/phase/chunk-c05c611a7b7c577202edd3d4df371397771d4784c2efae7e29b32251fb4321e5/cases-23077-0800cf377c6a4f458f4efe0f7b768487.jsonl
b119423387185f5a1a89a9ec6baf49a6ed50c9b27644c1abf0b2c665823b52e0  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-2/phase/chunk-c05c611a7b7c577202edd3d4df371397771d4784c2efae7e29b32251fb4321e5/own-c05c611a7b7c5-23077-0800cf377c6a4f458f4efe0f7b768487.txt
7aa4778f36aa50654aa28e5a8284dee4d3f45352863e459e00ac10d0f3c183d3  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-2/run.trx
d8a54c8af7abb4e943c4e441acc4352723b7ebf62997750928dec3a4a7110dfd  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
d8a54c8af7abb4e943c4e441acc4352723b7ebf62997750928dec3a4a7110dfd  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-3/_331702c4d544_2026-12-25_19_11_27.0543591/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
8849937b12347eb917a992d31700758adc46618276945d84b31378c4ddfdd288  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-3/console.log
e2b748b80d7ebec48f5ee42f99f8d292502ef8e34f4528c0260caaa4730beafb  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-3/phase/chunk-32f459fb1679103074ce2e2c5f91feb63eb882935d1281f7a1e633b09744103e/cases-24133-fda2d50398924d19903a00d0a6fce2c5.jsonl
6384b6fcfbec6108dc1507939dfd0f40b91adfa0d39f72d80ad3df7aafc8d4c8  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-3/phase/chunk-32f459fb1679103074ce2e2c5f91feb63eb882935d1281f7a1e633b09744103e/own-32f459fb16791-24133-fda2d50398924d19903a00d0a6fce2c5.txt
d83a760bebb7efd066b3423e69f61296266c9c324e8d6be1b0f0e56f3585cd5b  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-3/run.trx
b696364a7a7c9388e7d7c6a5f661070629086f920461d13e96309affad56bd5f  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
b696364a7a7c9388e7d7c6a5f661070629086f920461d13e96309affad56bd5f  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-4/_331702c4d544_2026-12-25_19_12_26.1238276/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
e844c2b80d2fe9a27a7982b8cb6e477117b747b2d6912479d8d5863f65915002  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-4/console.log
5376a70e06a3dc9858442d9af2ee74498de501570e3d40bc7e7a46b7228df342  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-4/phase/chunk-1d1d1998f55cb1245a40e0d6108c7508b12d4b21eb7dc0cb905e97ad2affc95b/cases-25920-1ed84feff0804c6bb4aa2713b260a805.jsonl
d70157bf1d33025c520060e98285d48c23354e35e6d94591e0b6dddc3ff83997  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-4/phase/chunk-1d1d1998f55cb1245a40e0d6108c7508b12d4b21eb7dc0cb905e97ad2affc95b/own-1d1d1998f55cb-25920-1ed84feff0804c6bb4aa2713b260a805.txt
defcb064ec3cdda15dbad44cc05bb28229cc6f875550f0c324b94df3bb9e7a6c  linux/Antiphon.Tests/20261225-190459-d722/rows/CP-4/run.trx
b39efd46f824f412a3e6b173caa351a16c1078d53fb510303bb3ca912a81fa6f  linux/Antiphon.Tests/20261225-190459-d722/state.history.jsonl
d681bb7a6058155e618dbad1c6653b54b9c420971122606306914b303f49ed0b  linux/Antiphon.Tests/20261225-190459-d722/state.json
c2d9c4283fa697e6be1b483caa7fa7b255c011b0152d0b99e53d42f94c26d99b  linux/Antiphon.Tests/20261225-190459-d722/tool-copy-authority.json
392840f5b8f25b33f94c01b68fff382ae38a3dfb37cd9aaf17dbae45d94dc322  linux/Antiphon.Tests/20261225-190459-d722/tool-removal-started.json
6a099c6fb1c7516924f3b6cfd881d1ab7dc87426bf7e771e1aa57cdf44d014be  linux/Antiphon.Tests/discovery.json
54f427d124bcc53114acd0776c509bab9d191b2de09a1bc0c6c0583c8bdd1859  linux/holder.json
```
