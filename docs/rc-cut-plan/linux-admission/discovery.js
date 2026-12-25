// Mirrors RcImpactCredit.Companion/Case at the pin: builds the expected cases per project from source.
// usage: node discovery.js <repo> <sha> <project>
const fs = require("fs"), path = require("path");
const [repo, sha, project] = process.argv.slice(2);
const norm = s => s.replace(/[\s"]/g, "").replace(/True/g, "true").replace(/False/g, "false");
let cases = [];
if (project === "Antiphon.Tests") {
  for (const n of ["CheckpointOutputReleasesAndReusesSlot", "ReferenceFolderIsATrackedLinuxDefault", "TrackedReferenceFolderReachesSdk"])
    cases.push("C2368CheckpointSlotLayoutTests.C2368_" + n);
  cases.push("HealthEndpointTests.C495_VersionAdvertisesLandV2");
} else {
  cases.push("C0824WorkspaceSlotCustodyTests.C0824_UnpushedTipQuarantines",
    "C0824WorkspaceSlotCustodyTests.C0824_UnpushedReflogOnlyCommitQuarantines",
    "C0824WorkspaceSlotProcessScanTests.C0824_CwdHolderDefersThenQuarantines");
  for (const cls of ["C0824WorkspaceSlotResetTests", "C0824WorkspaceSlotRehomeTests"]) {
    const src = fs.readFileSync(path.join(repo, "tests", project, cls + ".cs"), "utf8");
    // restrict to the named class body: from its declaration to the next top-level class declaration
    const start = src.search(new RegExp("\\bclass\\s+" + cls + "\\b"));
    const rest = src.slice(start + 1);
    const next = rest.search(/\n(?:public |internal |file |sealed |static )*(?:sealed |static |partial )*class\s+\w+/);
    const body = next < 0 ? src.slice(start) : src.slice(start, start + 1 + next);
    const lines = body.split("\n");
    let attrs = [];
    for (const line of lines) {
      const t = line.trim();
      if (t.startsWith("[")) { attrs.push(t); continue; }
      const m = t.match(/^(?:public|internal|private)\s+(?:static\s+)?(?:async\s+)?[\w<>\[\],. ?]+\s+(\w+)\s*\(/);
      if (m) {
        if (attrs.some(a => a === "[Test]")) {
          const args = attrs.filter(a => a.startsWith("[Arguments(")).map(a => a.slice("[Arguments".length, a.lastIndexOf("]")));
          if (args.length === 0) cases.push(cls + "." + m[1]);
          else for (const a of args) cases.push(cls + "." + m[1] + norm(a));
        }
        attrs = [];
      } else if (t.length && !t.startsWith("//")) attrs = [];
    }
  }
}
cases.sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
process.stdout.write(JSON.stringify({ sha, cases }, null, 2) + "\n");
