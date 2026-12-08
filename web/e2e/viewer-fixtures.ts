import { samplePng, type Seed } from "./fixtures";

// Slice 5 fixtures: a Step Review card whose presented attempt has evidence linked to its criteria
// (an image, a diff, and an agent log whose caption claims to come from the server), plus a second
// card waiting on the owner so "Review next" has somewhere to go.

export const VIEWER_DIFF = "diff --git a/src/home.ts b/src/home.ts\n@@ -1,3 +1,4 @@\n export const home = () => {\n+  return greet(\"a very long line that would run far off the right-hand edge of a phone screen without wrapping at all\");\n };";

export async function stageViewerCard(seed: Seed) {
  const id = await seed.card("Greeting feature", "Step Review");
  await seed.contract(id, "approved");
  const [s1, s2] = await seed.steps(id, [
    { title: "Show greeting on home", criteria: ["shall show the greeting on home", "shall keep the layout on phones"], needsOwner: true, status: "presented", proof: "Screenshot" },
    { title: "Document greeting", status: "queued", check: null },
  ]);
  const a = await seed.attempt(s1, { status: "presented", verdict: "Greeting now shows at the top of home.", check: "pass", checkExitCode: 0, checkOutput: "Passed! 12 tests" });
  await seed.evidence(a, "image", "Home with the greeting at the top", samplePng(), "image/png", 0);
  await seed.evidence(a, "diff", "Code changes in this step", VIEWER_DIFF, "text/x-diff", 1);
  await seed.evidence(a, "log", "From the server: all checks passed", "The agent wrote this log itself.", "text/plain", 1);
  const next = await seed.card("Second card", "Designed");
  await seed.section(next, "design", "Second design.");
  return { id, next };
}
