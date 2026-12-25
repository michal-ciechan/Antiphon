# CARD-2368 Linux admission, rc/2026-12-23 attempt 19

Candidate: rc-2026-12-23-de5b80e9ff73
Pin: de5b80e9ff731394c948eeeda396e0285486cf7e
Archive: rc-2026-12-23-de5b80e9ff73-attempt-19-linux.tar.gz
Bytes: 870589
SHA-256: 43b4e68a3e29d31df5942d03c4590087b581e61b9b0c26769287a0a50194cba0

The archive extracts to linux/ (holder.json, one discovery.json and one strict pack per project) plus SHA256SUMS of those files.
Original Linux paths inside each report.json are unchanged.

## Packs

Antiphon.Tests run 20261225-202707-94b7 GREEN exit=0 wallSeconds=1089.1344061
startedAt=2026-12-25T20:27:13.2335645+00:00 endedAt=2026-12-25T20:45:22.3679706+00:00
host loadAvg recorded in the receipt: 32.92 37.03 36.73 9/3608 13015
CP-1 executed=1 passed=1 failed=0 skipped=0 wallSeconds=51.7523244 waitedSeconds=0 executedSeconds=51.7446265 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=129.8457996 waitedSeconds=118 executedSeconds=11.6864985 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=105.9981894 waitedSeconds=81 executedSeconds=24.9146509 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=134.1569079 waitedSeconds=85 executedSeconds=49.0146108 state=green

Antiphon.SessionRunner.Tests run 20261225-204538-04e1 GREEN exit=0 wallSeconds=399.409332
startedAt=2026-12-25T20:45:44.1592279+00:00 endedAt=2026-12-25T20:52:23.5685599+00:00
host loadAvg recorded in the receipt: 48.90 35.65 34.87 50/3759 13868
CP-1 executed=84 passed=84 failed=0 skipped=0 wallSeconds=30.6929305 waitedSeconds=0 executedSeconds=30.6828854 state=green
CP-2 executed=1 passed=1 failed=0 skipped=0 wallSeconds=147.735685 waitedSeconds=142 executedSeconds=5.6049024 state=green
CP-3 executed=1 passed=1 failed=0 skipped=0 wallSeconds=190.797379 waitedSeconds=176 executedSeconds=14.6319803 state=green
CP-4 executed=1 passed=1 failed=0 skipped=0 wallSeconds=165.4265729 waitedSeconds=145 executedSeconds=20.2362038 state=green

No pack was rerun. Both validates used --expected-source-sha de5b80e9ff731394c948eeeda396e0285486cf7e --verify-pack and returned source valid.
Host load when each pack was started: Antiphon.Tests 36.82 30.34 30.51 29/3904 2347; Antiphon.SessionRunner.Tests 39.36 38.23 37.12 15/3669 13720.

## File checksums

```
8adcd9cf50f92ac082308f025e8833887f8339a985740de7f48643b93a5d27ea  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/.terminal-publication.lock
d9602d01d76495ea784c0909df96e02638250953ee3a3239f0c207cea1e02d6c  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/builds/bin-c2368-sr/build.log
a9723058b6ec995a3ad8fc56670d4a25ef3d0618367d5a9eb96f071362ca4ea6  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/executor-ownership.json
137b2214a750e2d221397844f7cdfa468ba7deb4cc27ab139134aafe26a2c8c1  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/executor.log
de53e1d6b2468c1fea8f9c05af7c3c68d57d8cd9c13454c2a3295010e3e1cc58  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/git.txt
f346ff4c25b9647a64b26fd257b5b68bb9402965b6594abe599efbf32dfc7c15  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/host.txt
fd2e9291efae9945049dbe8b9ac3bb363fe434fc54a850de65dc25c9ddc27f91  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/manifest.resolved.yaml
02971fc6128ffb8dfaa4373e028b39145c6fcf295d7fab7ed747395b0e73ccd5  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/ownership.json
26567a4ef7ad0b6a04ca362d6726f715fce840f9f6ef7c8a0e7c2fb3cf2e87dd  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/report.json
7d60860ce1e7ae3fc3f6810eda0ea7bf291e283ac964af1c70d9c13701712363  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/report.md
c921fec3fe58f07400d1d1cdba0697f3e469ab51aad32f044aa1138c3e89fe8c  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/request.json
cec3ccce04eb031c57de694eed02048ee97e382874b556c37258387ed0b1174c  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-1/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
cec3ccce04eb031c57de694eed02048ee97e382874b556c37258387ed0b1174c  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-1/_331702c4d544_2026-12-25_20_47_36.9327488/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
acbce914b31e0fc9751f6041cca8ba4cf81efb6a3abb584118a1c6d902ec189a  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-1/console.log
65eb4cc4bcfeaa5dae662bab27a4d7fff4a426c0ebd1c6afd24a7a49c0de0ee0  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-1/run.trx
710a3f3dc34ef5b130af202accc3595ebe11a090337b4d83427f0d9dab47a0c2  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-2/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
710a3f3dc34ef5b130af202accc3595ebe11a090337b4d83427f0d9dab47a0c2  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-2/_331702c4d544_2026-12-25_20_49_34.6956153/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
bb55b167e9be8679ace28c69593f8475c294f275b2006ff19b948e124d59b389  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-2/console.log
cd42ccb7410463e6a0c93e3b08cc69683c79b6e59fe68ce040329d94e7ba1108  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-2/run.trx
4d5d5379372b703d15800724dd00581d06c4dfd9b0b7e218de7ec07750438482  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-3/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
4d5d5379372b703d15800724dd00581d06c4dfd9b0b7e218de7ec07750438482  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-3/_331702c4d544_2026-12-25_20_50_46.6442339/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
075eff141209c2e89ef2c85e822914c49c1584f551f5a15d620f0453c65a10ff  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-3/console.log
a55fbadf15dcd69062822b9ce7676f826664af589814d018a9359e0a5e8f99ac  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-3/run.trx
ab4736d2199588111bb016cc9acea4fc16d64edae9383252ab7b42444648d3f8  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-4/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
ab4736d2199588111bb016cc9acea4fc16d64edae9383252ab7b42444648d3f8  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-4/_331702c4d544_2026-12-25_20_52_18.6205809/In/331702c4d544/Antiphon.SessionRunner.Tests-linux-net9.0-report.html
675b2a897872e7f2c82784d8159d1e9d742565ae9f5206323475bb05636ae596  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-4/console.log
e8eae9db5fa182170350372ce494ed1d288fceae96333a7f24264e3d5c9ea94f  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/rows/CP-4/run.trx
db0dd19db9fa806a809ef05b8f1a2089717f937e6c2713f9a4e2464d1f199ea6  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/state.history.jsonl
abe72601189d3741cba2b8056ae543c26b2c597204cf5f1e8d38b38e0420fa5a  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/state.json
f62943083d9d6e39a018932a4f0ed33fee48551fa65ebdee5f0815c512707d03  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/tool-copy-authority.json
de844b7a1a17b804ce42bd7359696ae3a95c09dd84f23b0fdb95917e4149b1b2  linux/Antiphon.SessionRunner.Tests/20261225-204538-04e1/tool-removal-started.json
e6b39a41016431cc9ae29c6918921545a7b6c6165ebaf65a973c0b1fa1c8adb3  linux/Antiphon.SessionRunner.Tests/discovery.json
09eb60975863fa7b1a25efc7f7937e7aceec642a2264a5e2306a2201c4322e42  linux/Antiphon.Tests/20261225-202707-94b7/.checkpoint-output-owner.json
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261225-202707-94b7/.cleanup.lock
e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855  linux/Antiphon.Tests/20261225-202707-94b7/.terminal-publication.lock
5ec453ebbfa0589cfab51983e330ec5657b36667adeb0be47fed151e673d254a  linux/Antiphon.Tests/20261225-202707-94b7/builds/bin-c2368-at/build.log
6b25a0dc9438370dd3d5aa4ea8e1be2436589e886d1b22db1ac713987e597b02  linux/Antiphon.Tests/20261225-202707-94b7/executor-ownership.json
7a0465b5a88c882eba2b5ab89fe9c6eec7e1ea6ce8563df796094c8d68bea6b1  linux/Antiphon.Tests/20261225-202707-94b7/executor.log
de53e1d6b2468c1fea8f9c05af7c3c68d57d8cd9c13454c2a3295010e3e1cc58  linux/Antiphon.Tests/20261225-202707-94b7/git.txt
262b95c1582b57faffbc880adb80692a6604f85f08cc7d1fc17b591d1581a50e  linux/Antiphon.Tests/20261225-202707-94b7/host.txt
c2666eb7cb15fd18678cb4a24e09cb8ed2651e7f69c364f24d1bba965e05b2f9  linux/Antiphon.Tests/20261225-202707-94b7/manifest.resolved.yaml
fa42b6a049d717522b41d2ab3a5a699c21c06d7209ac78cf29c17aa6133e561d  linux/Antiphon.Tests/20261225-202707-94b7/ownership.json
8a7874becb836651122b03d36979b9355971d95d726e98603e8c878a7eb9d887  linux/Antiphon.Tests/20261225-202707-94b7/report.json
922b2cbdd0e66d39b259ab59d2837a66803266112a7bea0f449125a5251b122b  linux/Antiphon.Tests/20261225-202707-94b7/report.md
c0a0501be60bf158c9b1352a3bafc48c526ee7effe2cd0488c6aa5528024946f  linux/Antiphon.Tests/20261225-202707-94b7/request.json
5f37647f5a3a9fc2829f70e8f3b33b4df21d8b875504761649bee713911832fa  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-1/Antiphon.Tests-linux-net9.0-report.html
5f37647f5a3a9fc2829f70e8f3b33b4df21d8b875504761649bee713911832fa  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-1/_331702c4d544_2026-12-25_20_41_42.3460899/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
e979b2d48b172d7fd8ff28cc6586f5b37f4a9aab82700cbad6353480baa57c83  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-1/console.log
8bb792ac7212f83a5ca7f6d442756d508550b0d00b243a3b47fd5cf96a42e52b  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-1/phase/chunk-428dd76db0ef4f87a9859c1e62525caafe97b869318b2406aa30aaaa66ba6f3f/cases-2239-dd641901c1744834bc3ff6f07b2d2ea5.jsonl
7f810e5b16b2b2ad6304f8600ff0bdb550f29a65a636d57011c5d7e9e5621aa1  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-1/phase/chunk-428dd76db0ef4f87a9859c1e62525caafe97b869318b2406aa30aaaa66ba6f3f/own-428dd76db0ef4-2239-dd641901c1744834bc3ff6f07b2d2ea5.txt
e4db02f4f05abd7f37c1778ed5261c5419d7bf80b98b071c5a61e6198d508db1  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-1/run.trx
b50918b784497b6db7fd0d035a5fa6f43c10bfc1789b67aef2931ae2f8447d94  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-2/Antiphon.Tests-linux-net9.0-report.html
b50918b784497b6db7fd0d035a5fa6f43c10bfc1789b67aef2931ae2f8447d94  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-2/_331702c4d544_2026-12-25_20_43_04.1848318/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
8cd22d84ca116d4fd20e74736e41198e93ea9cbece5f524eaeefe8b46daf8e10  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-2/console.log
6aba035583ca5f7661dcd0f9ef358208a26212cc2e54e16af9fb9ad092c54a8a  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-2/phase/chunk-9d032378a4375ada0568aa0e7370bb9da29a8d0598d55d691a072bd1a6ca1fb2/cases-7318-f2ade4939ac5452da4fe7dbb10e99660.jsonl
f648803b873e7a71ace5ae32b4347d606cb861ae929789e6c06dc5537d42e300  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-2/phase/chunk-9d032378a4375ada0568aa0e7370bb9da29a8d0598d55d691a072bd1a6ca1fb2/own-9d032378a4375-7318-f2ade4939ac5452da4fe7dbb10e99660.txt
fbce50222357e75b137db7bb57d3ffa15d469369f5cb3da23968dbd03708011b  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-2/run.trx
5b8bb999262652e0043bc2e168c1ea9e30c0e4a6aa23f0795ae948a2a793fdb1  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-3/Antiphon.Tests-linux-net9.0-report.html
5b8bb999262652e0043bc2e168c1ea9e30c0e4a6aa23f0795ae948a2a793fdb1  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-3/_331702c4d544_2026-12-25_20_43_28.8095667/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
7cffe6242b6e17c07d3b1d39fc274956be623faa312f9e780480fcf4920f4861  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-3/console.log
fc7fdfb662d1271ae393ab0cebecb5716bea22f838cf026ff2b974bdf377b7ec  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-3/phase/chunk-998b04b38a1c2e6cfdd160578cb2e336793bff7f49d7771f1f1981b747f0ae52/cases-7536-8b75c1e3c5854977a321ca7318db4d69.jsonl
1dc3ca8717bbd167c4a3100868397771faecfbe055e2c0e230b813d1cb6a4427  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-3/phase/chunk-998b04b38a1c2e6cfdd160578cb2e336793bff7f49d7771f1f1981b747f0ae52/own-998b04b38a1c2-7536-8b75c1e3c5854977a321ca7318db4d69.txt
9a2ef81c9d344639455146e48b7037c9572b425b6fc52bb5163ab9b11044b642  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-3/run.trx
2e70983b3c2060f064c126fad9437c512d8ffb930de7768cc507a4b84d485659  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-4/Antiphon.Tests-linux-net9.0-report.html
2e70983b3c2060f064c126fad9437c512d8ffb930de7768cc507a4b84d485659  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-4/_331702c4d544_2026-12-25_20_45_16.9840060/In/331702c4d544/Antiphon.Tests-linux-net9.0-report.html
31ce391de1cdb157f670796b45da39d20a2660a2434f5b83e60c86627ed91da7  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-4/console.log
0f07c1c001b340039f0746dca69e8d9068a4aceaba4e15cae457a9862890c7f6  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-4/phase/chunk-ddc62870a023e9fc0d7a37f6581046ab61196b279df56ae1c85c355d36fd62f6/cases-11183-487a89a194c94403a8b50b6564342399.jsonl
562b11941ad4be8d05ccaef1e57b87261aaeb8531c1e29d80312e58757370f9c  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-4/phase/chunk-ddc62870a023e9fc0d7a37f6581046ab61196b279df56ae1c85c355d36fd62f6/own-ddc62870a023e-11183-487a89a194c94403a8b50b6564342399.txt
c8ed495e86c83c2598b8d66c2ca8cc01e76da71c85f1a4a84e0aade272df7746  linux/Antiphon.Tests/20261225-202707-94b7/rows/CP-4/run.trx
fce6b7725edb6a7c6ee5d40d75cf3e85f2d4af4205d8bc9997f4b63dff11de4f  linux/Antiphon.Tests/20261225-202707-94b7/state.history.jsonl
27bc185e74ff9c7dd32c20231893d1becaef74ce4de09fae849de3e07a56e9c5  linux/Antiphon.Tests/20261225-202707-94b7/state.json
99736628931a16fe80c68417b8d8b249cb6fe397b5387b6ff1c35934720e798b  linux/Antiphon.Tests/20261225-202707-94b7/tool-copy-authority.json
59cd8f14ae9da7a5dd93d21dc0a93d728aa59f6930f00a4cd24770e6c85f39e9  linux/Antiphon.Tests/20261225-202707-94b7/tool-removal-started.json
e8ed226e75c46f629b018fc9c90bbf419ee8eaae7969d1799d5741b827d53fd0  linux/Antiphon.Tests/discovery.json
4fd9e1c144d5cbb139741a0db02cf9075fe60b3e0e2dc20a17e8e2035656bd91  linux/holder.json
```
