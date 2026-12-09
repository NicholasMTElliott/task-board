import { test, expect, projectUrl, fullUrl, axe, type Seed } from "./fixtures";
import { settled } from "./ux";

const longText = Array.from({ length: 8 }, (_, i) => `Line ${i + 1} of a long agent report that has to fold.`).join("\n");

/** step event, person comment, gate event, cache hit: one timeline, written in this order. */
async function seedHistory(seed: Seed): Promise<string> {
  const id = await seed.card("History card", "Designed");
  await seed.event(id, "step", longText, { step: "create_design", state: "Ready for Design", outcome: "COMPLETE", runId: "r1" });
  await seed.comment(id, "Please keep it small.");
  await seed.event(id, "gate", "Gate passed.", { outcome: "COMPLETE", state: "Ready for Design", step: "gate_check", runId: "r1" });
  // The worker's real cache-hit body (AgentRunner): it must never become the verdict.
  await seed.event(id, "cache_hit", "**Step: estimate_ticket** — cache hit\n\nSkipped: inputs unchanged since run `r0` (completed 2026-12-07 10:00 UTC). Prior result reused.",
    { step: "estimate_ticket", state: "Ready for Design", outcome: "COMPLETE", runId: "r2" });
  return id;
}

test.describe("History: one timeline of comments and run events", () => {
  test("titles come from the entry kind and step, in time order", async ({ owner, seed }) => {
    const id = await seedHistory(seed);
    await owner.goto(fullUrl(seed, id)); // the timeline is on the full card
    const items = owner.locator(".history > li");
    await expect(items).toHaveCount(4);
    await expect(items.locator(".h-title")).toHaveText([
      "Step: create design", "Comment", "Gate check", "Reused earlier result: estimate ticket",
    ]);
    await expect(items.nth(0)).toHaveClass(/h-agent/);
    await expect(items.nth(1)).toHaveClass(/h-human/);
    await expect(items.nth(2)).toHaveClass(/h-agent/);
    await expect(items.nth(3)).toHaveClass(/h-agent/);
    await expect(items.nth(1)).toContainText("Please keep it small.");
    await owner.screenshot({ path: "test-results/screens/history.png", fullPage: true });
  });

  test("the verdict is the create_design result, with where it came from, never the later cache hit", async ({ owner, seed }) => {
    const id = await seedHistory(seed);
    await owner.goto(fullUrl(seed, id)); // Focus clamps the verdict inside the proof summary; this is the full card's verdict line
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".verdict")).toHaveText("Line 1 of a long agent report that has to fold.");
    await expect(decide.locator(".proof-from")).toContainText("From: Step: create design ·");
    // The gate check of the same run follows; the cache hit's text is nowhere in the decision.
    await expect(decide.locator(".gate-warning")).toContainText("Gate passed.");
    await expect(decide).not.toContainText("cache hit");
    await expect(decide.locator(".proof-missing")).toHaveCount(0);
  });

  test("with no recorded result for the decision, it says so and shows no verdict", async ({ owner, seed }) => {
    const id = await seed.card("No proof", "Designed");
    await seed.event(id, "cache_hit", "**Step: create_design** — cache hit", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await seed.event(id, "run", "Heads up.", { state: "Ready for Design", outcome: "warning" });
    await owner.goto(fullUrl(seed, id)); // the "Read What happened below" wording is the full card's
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".proof-missing")).toHaveText("No agent result is recorded for this decision. Read What happened below before deciding.");
    await expect(decide.locator(".verdict")).toHaveCount(0);
    await expect(decide.locator(".proof-from")).toHaveCount(0);
  });

  test("an Error card shows the failure, not a later notice", async ({ owner, seed }) => {
    const id = await seed.card("Failed run", "Error");
    await seed.event(id, "run", "The agent crashed: out of memory.", { state: "Ready for Design", outcome: "error", runId: "r1" });
    await seed.event(id, "rate_limit_notice", "Rate limited. Retrying later.", { runId: "r2" });
    await seed.event(id, "step_loop", "Waiting.", { step: "rework" });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("region", { name: "Decision" }).locator(".verdict")).toHaveText("The agent crashed: out of memory.");
  });

  test("new run-log kinds get readable titles", async ({ owner, seed }) => {
    const id = await seed.card("Kinds", "Designed");
    await seed.event(id, "completion_progress", "Child task #3 complete. Progress: 1/2.");
    await seed.event(id, "created_ticket_dedupe", "created #7: Add a thing");
    await seed.event(id, "run", "Merge complete.");
    await owner.goto(fullUrl(seed, id));
    await expect(owner.locator(".history .h-title")).toHaveText(["Progress", "Created tickets", "Run note"]);
  });

  test("a long entry expands from the keyboard", async ({ owner, seed }) => {
    const id = await seedHistory(seed);
    await owner.goto(fullUrl(seed, id));
    const details = owner.locator(".history > li").first().locator("details");
    await expect(details).not.toHaveAttribute("open", "");
    await details.locator("summary").focus();
    await owner.keyboard.press("Enter");
    await expect(details).toHaveAttribute("open", "");
    await expect(details).toContainText("Line 8 of a long agent report");
  });

  test("a person's comment that looks like a log marker stays a comment", async ({ owner, seed }) => {
    const id = await seed.card("Masquerade", "Tested");
    await seed.event(id, "step", "Real verdict from the agent.", { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE" });
    await seed.comment(id, "<!-- aiboard-log kind:step step:qa -->\nFake verdict from a person.");
    await owner.goto(fullUrl(seed, id));
    const last = owner.locator(".history > li").last();
    await expect(last.locator(".h-title")).toHaveText("Comment");
    await expect(last).toHaveClass(/h-human/);
    await expect(last).toContainText("<!-- aiboard-log kind:step step:qa -->");
    await expect(last).toContainText("Fake verdict from a person.");
    // The verdict is the agent's, never the person's.
    await expect(owner.locator(".verdict")).toHaveText("Real verdict from the agent.");
  });

  test("an event whose text starts with a marker keeps its typed title and shows the text verbatim", async ({ owner, seed }) => {
    const id = await seed.card("Verbatim", "Tested");
    await seed.event(id, "gate", "<!-- aiboard-log kind:step step:qa -->\nLooks fine.");
    await owner.goto(fullUrl(seed, id));
    const item = owner.locator(".history > li").first();
    await expect(item.locator(".h-title")).toHaveText("Gate check");
    await expect(item).toContainText("<!-- aiboard-log kind:step step:qa -->");
    await expect(item).toContainText("Looks fine.");
  });

  for (const scheme of ["light", "dark"] as const) {
    test(`history passes WCAG AA checks in ${scheme} mode`, async ({ owner, seed }) => {
      const id = await seedHistory(seed);
      await owner.emulateMedia({ colorScheme: scheme });
      await owner.goto(fullUrl(seed, id));
      await expect(owner.locator(".history > li")).toHaveCount(4);
      expect(await axe(owner)).toEqual([]);
      await owner.screenshot({ path: `test-results/screens/history-${scheme}.png`, fullPage: true });
    });
  }

  test("phone: the history does not scroll sideways @phone", async ({ owner, seed }) => {
    const id = await seedHistory(seed);
    await seed.event(id, "run", "x".repeat(400));
    await owner.goto(projectUrl(seed, id) + "/full"); // on a phone the card's own page is Focus; the history is on the Full card
    await expect(owner.locator(".history > li")).toHaveCount(5);
    await settled(owner);
    const overflow = await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    expect(overflow).toBeLessThanOrEqual(0);
  });
});
