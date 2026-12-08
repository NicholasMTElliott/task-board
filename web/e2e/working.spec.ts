import { test, expect, projectUrl, axe } from "./fixtures";

// B4: a card stays in its stage while a worker runs it. The claim is the "working" flag, so two
// cards in the same column can look different, and an expired claim stops looking busy.

test.describe("Working cards", () => {
  test("a claimed card is first under In progress, tagged with its stage; the unclaimed one is queued", async ({ owner, seed }) => {
    const queued = await seed.card("Waiting its turn", "Ready for Design");
    const working = await seed.card("Being designed", "Ready for Design");
    await seed.claim(working);

    await owner.goto(projectUrl(seed));
    const rows = owner.locator(".lane-agents .row");
    await expect(rows).toHaveCount(2);
    await expect(rows.nth(0)).toContainText("Being designed");
    await expect(rows.nth(0).locator(".tag")).toHaveText("Agent working · design");
    await expect(rows.nth(1)).toContainText("Waiting its turn");
    await expect(rows.nth(1).locator(".tag")).toHaveText("Queued for an agent");
    expect(queued).not.toBe(working);
    await owner.screenshot({ path: "test-results/screens/working-home.png", fullPage: true });
  });

  test("an expired claim reads as queued; an unclaimed Approved card is queued for an agent", async ({ owner, seed }) => {
    const dead = await seed.card("Worker died", "Ready for Design");
    await seed.claim(dead, { secondsLeft: -30 });
    await seed.card("Waiting to merge", "Approved");

    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".lane-agents .row", { hasText: "Worker died" }).locator(".tag")).toHaveText("Queued for an agent");
    await expect(owner.locator(".lane-agents .row", { hasText: "Waiting to merge" }).locator(".tag")).toHaveText("Queued for an agent");
  });

  test("the ticket says who is working and when it retries, with no decision or move controls", async ({ owner, seed }) => {
    const id = await seed.card("Being designed", "Ready for Design");
    await seed.claim(id, { by: "Logan on HOST" });

    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket-head .tag")).toHaveText("Agent working · design");
    const note = owner.locator(".working-note");
    await expect(note).toContainText("Logan on HOST has been working on this since");
    await expect(note).toContainText("it runs again after");
    await expect(owner.getByRole("region", { name: "Decision" })).toHaveCount(0);
    await owner.getByText("Details: full card text and manual moves").click();
    await expect(owner.getByRole("button", { name: "Move" })).toHaveCount(0);
    await expect(owner.getByLabel("Move to column")).toHaveCount(0);
    await owner.screenshot({ path: "test-results/screens/working-ticket.png", fullPage: true });
  });

  test("a running step shows Stopped; will retry without a live claim, Agent working with one", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Steps");
    const [step] = await seed.steps(id, [{ title: "Add greet function", status: "running" }]);
    await seed.attempt(step, { status: "running" });

    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".step .chip")).toHaveText("Stopped; will retry");

    await seed.claim(id);
    await owner.reload();
    await expect(owner.locator(".step .chip")).toHaveText("Agent working");
  });

  test("a move the API refuses shows its message in an alert", async ({ owner, seed }) => {
    const id = await seed.card("Approve me", "Tested");
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide).toBeVisible();
    await seed.claim(id); // a worker takes the card after the page loaded
    await decide.getByRole("button", { name: "Approve and merge" }).click();
    await expect(owner.getByRole("alert")).toContainText("An agent is working on this card");
    expect(await seed.column(id)).toBe("Tested");
  });

  test("keyboard: Tab reaches the working row, Enter opens the ticket", async ({ owner, seed }) => {
    const id = await seed.card("Being designed", "Ready for Design");
    await seed.claim(id);
    await owner.goto(projectUrl(seed));
    const row = owner.locator(".lane-agents .row", { hasText: "Being designed" });
    await expect(row).toBeVisible();
    for (let i = 0; i < 30; i++) {
      await owner.keyboard.press("Tab");
      if (await row.evaluate((el) => el === document.activeElement)) break;
    }
    await expect(row).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner).toHaveURL(new RegExp(`/c/${id}$`));
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Being designed");
  });

  for (const scheme of ["light", "dark"] as const) {
    test(`home and ticket pass WCAG AA with a working card (${scheme})`, async ({ owner, seed }) => {
      await owner.emulateMedia({ colorScheme: scheme });
      const id = await seed.card("Being designed", "Ready for Design");
      await seed.claim(id);
      await seed.card("Waiting its turn", "Ready for Design");
      await owner.goto(projectUrl(seed));
      await expect(owner.locator(".lane-agents .row").first()).toBeVisible();
      expect(await axe(owner)).toEqual([]);
      await owner.screenshot({ path: `test-results/screens/working-home-${scheme}.png`, fullPage: true });

      await owner.goto(projectUrl(seed, id));
      await expect(owner.locator(".working-note")).toBeVisible();
      expect(await axe(owner)).toEqual([]);
      await owner.screenshot({ path: `test-results/screens/working-ticket-${scheme}.png`, fullPage: true });
    });
  }

  test("phone: no sideways scroll and the tag wraps @phone", async ({ owner, seed }) => {
    const id = await seed.card("A card with a rather long title that must wrap on a narrow screen without scrolling sideways", "Ready for Implementation");
    await seed.claim(id, { by: "Cairns Fairbanks-Wetherington on A-VERY-LONG-MACHINE-NAME" });
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".lane-agents .tag")).toBeVisible();
    await owner.waitForLoadState("networkidle");
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);

    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".working-note")).toBeVisible();
    await owner.waitForLoadState("networkidle");
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  });
});
