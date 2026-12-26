# CARD-2368 Linux admission, rc/2026-12-26 fourth pin

Candidate: rc-2026-12-26-c8862401a555
Pin: c8862401a555ea17eae2c6c30fd6cdfaec5d0d41
Archive: rc-2026-12-26-c8862401a555-linux.tar.gz
Bytes: 867170
SHA-256: dc37dec7802413bcdefe49ba246177a61b331c3650f64829dba42055165faa82

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261226-143553-4b32 GREEN exit=0 wallSeconds=357.7587009
startedAt=2026-12-26T14:35:57.4592799+00:00 endedAt=2026-12-26T14:41:55.2179808+00:00
host loadAvg recorded in the receipt: 14.04 24.41 28.22 3/3551 3761
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=20.5554107 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=13.4515867 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=14.8082591 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=46.0781913 state=green

Antiphon.SessionRunner.Tests run 20261226-145500-322d GREEN exit=0 wallSeconds=148.2564616
startedAt=2026-12-26T14:55:06.862836+00:00 endedAt=2026-12-26T14:57:35.1192976+00:00
host loadAvg recorded in the receipt: 15.13 17.14 21.46 12/3556 6346
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=45.1097147 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=57.2987309 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=50.3242323 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=54.3131923 state=green

No pack was rerun. Both validates used --expected-source-sha c8862401a555ea17eae2c6c30fd6cdfaec5d0d41 --verify-pack and returned source valid.
checkpoints wait did not return after either executor had published phase=done exit=0. The tool/ executor image was removed before validate, which is the pack state verify-pack accepts. No test failed.

## File checksums

```
46d72d47e7b9564690505494123784ebaaf2badc91659afe3d8926dfe7c7da19  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/.checkpoint-output-owner.json
cb328aace33c59d5955fea2e259e4d22ef596f95c98dd5a77d1fb41d249d4d3c  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/builds/bin-c2368-sr/build.log
5197871d3f39f28f5b49a0af61b15c20dd17d0c3f6db9345a2ba554d58d93b20  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/executor-ownership.json
637c3447b49f0922f7d16ad9c9c2b53ae9038edd0831223e32b999026e56048e  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/executor.log
e8f5a04484e20ac89c39ff7ebc6bb14e9f14928006e60f42e69103edd940d5de  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/git.txt
5219738633d82bc2f2908403b4bf2dcf86c6451bb48b49bcb7c4a2b32ab5e8f0  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/host.txt
ff374a82024714f132ce88af3b631952cbaab042d06e21f9063587940ffe7951  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/manifest.resolved.yaml
b16f88e0ec9170dbdf63970841dbf9484879e128449b234d00b224c7fae27e28  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/ownership.json
87b958d031888c7acd004de0c2bfae0a00c7808fde175c20e8d322872d3ab797  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/report.json
558819d902e4b79cf61acc36344f30d3866872971aba080b1f7801b7a24ba529  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/report.md
897348021945df13b9ec7453547f2d63f6d66303c596a9734e80cb4d5638f11d  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/request.json
c7134fb32b277d02caa1582e1e0d7953fb4f087db29652c148bb77d5f4c07070  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
c7134fb32b277d02caa1582e1e0d7953fb4f087db29652c148bb77d5f4c07070  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-1/_14f0cc8a9d25_2026-12-26_14_56_24.0002413/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
65c4332042f8f399de640bfb1ee2dabecb5590ada9c9f9e68dcea212cece94d3  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-1/console.log
78869a17648cc22945e6122f5a8f9b4932052f73919d15b63de33540fc8ad2d0  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-1/run.trx
558dc1db80f8681b3f0257e7c9d8b9ae6c5c0940082de57ff2144742c6d9f9bc  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
558dc1db80f8681b3f0257e7c9d8b9ae6c5c0940082de57ff2144742c6d9f9bc  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-2/_14f0cc8a9d25_2026-12-26_14_56_36.1040871/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
5bd040887fc295d8d06eba3303b208cfb413060fa50f778cc34b400bb2ef4a1b  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-2/console.log
e4c03a41afe75817c3724de0e3a8aad8c6f1a268970a0eecaf427b3f6eccf76d  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-2/run.trx
f578e415dc27e43750e969e51ec1a5c1f5f672339241dc3e0d2a9303df48fba5  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
f578e415dc27e43750e969e51ec1a5c1f5f672339241dc3e0d2a9303df48fba5  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-3/_14f0cc8a9d25_2026-12-26_14_57_17.0702807/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
540d8a91d88f8feb7aaa1dca7e43662c349526b9352b9202130ddd9aeb669092  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-3/console.log
67a0bb4fabee0b0de5261ac7fc6545186aee2b37854522da40bc4dd0d7a68fd9  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-3/run.trx
71e1e0803354ca83fcc6a9a55ad326aaa956e891b3f5dffa12e5f08772d9324f  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
71e1e0803354ca83fcc6a9a55ad326aaa956e891b3f5dffa12e5f08772d9324f  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-4/_14f0cc8a9d25_2026-12-26_14_57_31.1586404/In/14f0cc8a9d25/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
750266f75c6ef791becb8ef4b5cb546907e98e4d475165cfd5cca612c65404d3  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-4/console.log
af017e7d86757995c45383cac1de8cfc381e0498e708328e9af581ef4e3d9e08  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/rows/CP-4/run.trx
bb3b158464f056e7319c663c17e821c36913644422e63756cfdcf5322ecfa114  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/state.history.jsonl
a7c638ed9100466a2b10b99979de79844f3671bfe07a4fe32b98e49af22c9b63  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/state.json
e456ab2a2577839428567bde43eb1c7bce9218612ec279464f02b00b0de5de3c  linux/Antiphon.SessionRunner.Tests/20261226-145500-322d/tool-copy-authority.json
a44ac83a31b6a36cac1a1d143adc9cabf2aa1efbd8ee034d9061b5bbcc2a7e8a  linux/Antiphon.SessionRunner.Tests/discovery.json
23e8d7e3cd4d808abfd89e99946c2d47e6d419256700ec92e049bb1582bc2f37  linux/Antiphon.Tests/20261226-143553-4b32/.checkpoint-output-owner.json
63b09800788c3d4cbd21014faf1087ad1db626cc67e6037d5788cb0b84bfb909  linux/Antiphon.Tests/20261226-143553-4b32/builds/bin-c2368-at/build.log
958a4b85443fecdf787a21e82275447d8ced2003decc7b33c1c2bdc29c7457ab  linux/Antiphon.Tests/20261226-143553-4b32/executor-ownership.json
fe2dfd34a99c67149778c4ab0120f9163db0762c044566a23d5c2b78e879c27c  linux/Antiphon.Tests/20261226-143553-4b32/executor.log
e8f5a04484e20ac89c39ff7ebc6bb14e9f14928006e60f42e69103edd940d5de  linux/Antiphon.Tests/20261226-143553-4b32/git.txt
9f16404664689c702b1a0302900e0226836c5a6634fb49b3bc41168e16afc21e  linux/Antiphon.Tests/20261226-143553-4b32/host.txt
f0cccbf841a8fd00eaacd07990f7038d4975e7b839dbd2015455aad0e2031f2d  linux/Antiphon.Tests/20261226-143553-4b32/manifest.resolved.yaml
06d0f7437d39237fb1d9c59a34fb4de7565b9ec8256a61d84a20098b18a0e7de  linux/Antiphon.Tests/20261226-143553-4b32/ownership.json
2e9fc9578608a915c67b1b62a1bcade13120416239f3826ba3a2720776b252ca  linux/Antiphon.Tests/20261226-143553-4b32/report.json
06bfde3bc83ef7b0efb16a9596edd518ee3eb4429cd44178be15c130f0bada69  linux/Antiphon.Tests/20261226-143553-4b32/report.md
f6aa8f6e5b61cb8755fb61052ff385a719d1159a572f8c6ef9f9baf7785cea0e  linux/Antiphon.Tests/20261226-143553-4b32/request.json
5b1a0e40978df2a76c54d2ea920a12edf75c262b8f79e24ca945f5ae606e3264  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
5b1a0e40978df2a76c54d2ea920a12edf75c262b8f79e24ca945f5ae606e3264  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-1/_14f0cc8a9d25_2026-12-26_14_41_07.0445930/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
d8780e3da87feb53793e838d164e2a6d698fe5fccf23458a31de01fd8577e29a  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-1/console.log
050ae1b231f8e421ee2a269b3a1bac625b2b1859821fb0b546d4e4db0ece7fb7  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-1/phase/chunk-68d16c6540263c27621dbe13f375643950d8f6877006a386fd9452c830652a35/cases-1393-30e682ec1e2c477690c07a0756f6b9ca.jsonl
dcc293793d069a02df1e9d8251347d20b720039b160440893f92bb8f9640282f  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-1/phase/chunk-68d16c6540263c27621dbe13f375643950d8f6877006a386fd9452c830652a35/own-68d16c6540263-1393-30e682ec1e2c477690c07a0756f6b9ca.txt
3dbdeabbf8b21ecaf610438032401cc19250b7534c9e76d6c45c33ab52aafb7a  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-1/run.trx
ae865b53d17b5879553db0004d1037406f6017526537294a63c3a9034086715f  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
ae865b53d17b5879553db0004d1037406f6017526537294a63c3a9034086715f  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-2/_14f0cc8a9d25_2026-12-26_14_40_59.8357349/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
c4a77525f6d0b215cb49cba25c031db9a1a38f0903c048f18dea7fad7a5423d3  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-2/console.log
959fdc8424b61db1aa8fb7e9ec53b282d8848b34b45eeb1d4f25624e3cfd7978  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-2/phase/chunk-3772ecea42ac3bb0e145302e0a28bab2aa2b7655653d4d6f4b77e02797954711/cases-1411-9b5e248cbd7c40fd9d958f2969c2906c.jsonl
f78476b0e4676f987496f50ed505fd1321ea01ad73936b6fce37d15db2bb3a97  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-2/phase/chunk-3772ecea42ac3bb0e145302e0a28bab2aa2b7655653d4d6f4b77e02797954711/own-3772ecea42ac3-1411-9b5e248cbd7c40fd9d958f2969c2906c.txt
3115554c9f9b436c78390481573afa12132eef3af5de441518c14c6f48bbad8a  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-2/run.trx
f41852d8e8d94674a8ef08e9c1c4326b9c6e7a2173326dd69177a3a88cd2e2d2  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
f41852d8e8d94674a8ef08e9c1c4326b9c6e7a2173326dd69177a3a88cd2e2d2  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-3/_14f0cc8a9d25_2026-12-26_14_41_14.7656784/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
714146d39ef16ccb66744fac5200b1fff7a16fb8f1c7df7f274dec6ac17aec91  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-3/console.log
42c8db3e8d3944b9e003010238d3daa04e0e0a67011f7257c770af7151387402  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-3/phase/chunk-100d51661d8924c29be0f40035740edfb16386d248bf6b8d4534139444a3998b/cases-1968-4881c8a9be674f4086790c4b19a8be93.jsonl
0b2886ef4ee0d80f799c2e12f1e0c385866ec918f274b99253e08c9920daba88  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-3/phase/chunk-100d51661d8924c29be0f40035740edfb16386d248bf6b8d4534139444a3998b/own-100d51661d892-1968-4881c8a9be674f4086790c4b19a8be93.txt
5c554b3be9bf87fab99d66c918c76f0d23c4bf49d3c13ed7496c878d577fe28c  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-3/run.trx
2ab3aab1b6d4de213cf263b6ab6b8ef0107c868b5c975a10e953561ffb0b0805  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
2ab3aab1b6d4de213cf263b6ab6b8ef0107c868b5c975a10e953561ffb0b0805  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-4/_14f0cc8a9d25_2026-12-26_14_41_52.7992485/In/14f0cc8a9d25/Antiphon.Tests-linux-net9.0-report.html
ed128fef1613afb7b6d3a095f26e4f124121eb40b971f2952e70cd2cc89e1ef3  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-4/console.log
bc2f8b4869ccceb125fe6156c46fd9e4244bdfaaedef66eee2a27a066257ff80  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-4/phase/chunk-91d90d0faba75089935865e85d129b9db4a2ad00d0ac6c86743e3ad6168df6b6/cases-2086-2ad0c454af0840f2bad5793824e8a26f.jsonl
71aaa9034ddd7cdabfafd17659cb1b1d74d1c37156dc6e5898d5efc46020c901  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-4/phase/chunk-91d90d0faba75089935865e85d129b9db4a2ad00d0ac6c86743e3ad6168df6b6/own-91d90d0faba75-2086-2ad0c454af0840f2bad5793824e8a26f.txt
a0e478a75102b1db3885fdc8caa9e0bfb2a64f55c4474544a2f3658aa7ece098  linux/Antiphon.Tests/20261226-143553-4b32/rows/CP-4/run.trx
ec8beff22ff3900476f0f695a7eeee85983d151c1693b8240874f51103bfa744  linux/Antiphon.Tests/20261226-143553-4b32/state.history.jsonl
05680a823f52ca61d68831d22eb1e9705faf57b766b1c003c5ef8b680b1e64bc  linux/Antiphon.Tests/20261226-143553-4b32/state.json
ea865ef6ef033b0dadba6461fa9bb900ec09bb0428627c682e1b87c602d75770  linux/Antiphon.Tests/20261226-143553-4b32/tool-copy-authority.json
08eb0ae1e4c6d32911749610d9c8af0c2d1930697e121520021a0cce31e1f109  linux/Antiphon.Tests/discovery.json
2b3b778b0e472d51db99a81cb6284b3aa8f7304210e063d97c6f09f6b28ae1ed  linux/holder.json
```
