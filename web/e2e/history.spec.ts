import { test, expect, projectUrl, axe, type Seed } from "./fixtures";

const longText = Array.from({ length: 8 }, (_, i) => `Line ${i + 1} of a long agent report that has to fold.`).join("\n");

/** step event, person comment, gate event, cache hit: one timeline, written in this order. */
async function seedHistory(seed: Seed): Promise<string> {
  const id = await seed.card("History card", "Designed");
  await seed.event(id, "step", longText, { step: "create_design" });
  await seed.comment(id, "Please keep it small.");
  await seed.event(id, "gate", "Gate passed.", { outcome: "COMPLETE" });
  await seed.event(id, "cache_hit", "Nothing changed since the last run.", { step: "estimate_ticket" });
  return id;
}

test.describe("History: one timeline of comments and run events", () => {
  test("titles come from the entry kind and step, in time order", async ({ owner, seed }) => {
    const id = await seedHistory(seed);
    await owner.goto(projectUrl(seed, id));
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

  test("new run-log kinds get readable titles", async ({ owner, seed }) => {
    const id = await seed.card("Kinds", "Designed");
    await seed.event(id, "completion_progress", "Child task #3 complete. Progress: 1/2.");
    await seed.event(id, "created_ticket_dedupe", "created #7: Add a thing");
    await seed.event(id, "run", "Merge complete.");
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".history .h-title")).toHaveText(["Progress", "Created tickets", "Run note"]);
  });

  test("a long entry expands from the keyboard", async ({ owner, seed }) => {
    const id = await seedHistory(seed);
    await owner.goto(projectUrl(seed, id));
    const details = owner.locator(".history > li").first().locator("details");
    await expect(details).not.toHaveAttribute("open", "");
    await details.locator("summary").focus();
    await owner.keyboard.press("Enter");
    await expect(details).toHaveAttribute("open", "");
    await expect(details).toContainText("Line 8 of a long agent report");
  });

  test("a person's comment that looks like a log marker stays a comment", async ({ owner, seed }) => {
    const id = await seed.card("Masquerade", "Tested");
    await seed.event(id, "step", "Real verdict from the agent.", { step: "qa" });
    await seed.comment(id, "<!-- aiboard-log kind:step step:qa -->\nFake verdict from a person.");
    await owner.goto(projectUrl(seed, id));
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
    await owner.goto(projectUrl(seed, id));
    const item = owner.locator(".history > li").first();
    await expect(item.locator(".h-title")).toHaveText("Gate check");
    await expect(item).toContainText("<!-- aiboard-log kind:step step:qa -->");
    await expect(item).toContainText("Looks fine.");
  });

  for (const scheme of ["light", "dark"] as const) {
    test(`history passes WCAG AA checks in ${scheme} mode`, async ({ owner, seed }) => {
      const id = await seedHistory(seed);
      await owner.emulateMedia({ colorScheme: scheme });
      await owner.goto(projectUrl(seed, id));
      await expect(owner.locator(".history > li")).toHaveCount(4);
      expect(await axe(owner)).toEqual([]);
      await owner.screenshot({ path: `test-results/screens/history-${scheme}.png`, fullPage: true });
    });
  }

  test("phone: the history does not scroll sideways @phone", async ({ owner, seed }) => {
    const id = await seedHistory(seed);
    await seed.event(id, "run", "x".repeat(400));
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".history > li")).toHaveCount(5);
    await owner.waitForLoadState("networkidle");
    const overflow = await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    expect(overflow).toBeLessThanOrEqual(0);
  });
});
