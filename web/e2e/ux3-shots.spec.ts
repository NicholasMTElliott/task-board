import { test, projectUrl, samplePng, type Seed } from "./fixtures";

// UX3 slice 0: reference screenshots of the desktop board at 1280 and 1440 wide. Run it before a UX3 change
// (default folder `ux3-before`) and again after, with UX3_SHOTS=ux3-after, to compare. Nothing is asserted: the
// files land in the gitignored test-results/screens folder.

const DIR = `test-results/screens/${process.env.UX3_SHOTS ?? "ux3-before"}`;
const WIDTHS = [1280, 1440];

async function stage(seed: Seed) {
  // Designed: a design to approve.
  const designed = await seed.card("Greeter CLI", "Designed", { priority: "P1" });
  await seed.section(designed, "design", "Print a greeting.\n\n- Read the name from argv\n- Default to 'world'");

  // Step Review: step 2 waiting for the owner.
  const review = await seed.card("Greeting feature", "Step Review", { priority: "P2" });
  await seed.contract(review, "approved");
  const [s1, s2] = await seed.steps(review, [
    { title: "Add greet function", status: "accepted" },
    { title: "Show greeting on home", needsOwner: true, status: "presented", proof: "Screenshot" },
    { title: "Document greeting", status: "queued", check: null },
  ]);
  await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added greet()." });
  const a = await seed.attempt(s2, { status: "presented", verdict: "Greeting shows at the top of home.", check: "pass", checkOutput: "Passed! 12 tests" });
  await seed.evidence(a, "image", "Home with the greeting", samplePng(480, 270), "image/png", 0);

  // Error: a failed run.
  const failed = await seed.card("Import customer records", "Error", { priority: "P0" });
  await seed.event(failed, "step", "The agent could not start: the image is missing.", { step: "create_design", state: "Ready for Design", outcome: "ERROR" });

  // A working card and a queued one, plus an approval waiting.
  const working = await seed.card("Being designed", "Ready for Design");
  await seed.claim(working);
  await seed.card("Waiting its turn", "Ready for Design");
  await seed.card("Approve the exporter", "Tested", { priority: "P3" });
  return { designed, review, failed, working };
}

test.describe("UX3 reference screenshots", () => {
  for (const width of WIDTHS) {
    test(`desktop ${width}`, async ({ owner, seed }) => {
      const ids = await stage(seed);
      await owner.setViewportSize({ width, height: 900 });
      const shots: [string, string][] = [
        ["home", projectUrl(seed)],
        ["designed", projectUrl(seed, ids.designed)],
        ["step-review", projectUrl(seed, ids.review)],
        ["error", projectUrl(seed, ids.failed)],
        ["working", projectUrl(seed, ids.working)],
      ];
      for (const [name, url] of shots) {
        await owner.goto(url);
        await owner.locator("main h1, main h2").first().waitFor();
        await owner.evaluate(() => document.fonts.ready);
        await owner.screenshot({ path: `${DIR}/${name}-${width}.png`, fullPage: true });
      }
    });
  }
});
