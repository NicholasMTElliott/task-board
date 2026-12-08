import { test, expect, projectUrl } from "./fixtures";
import { axeBoth, tapTargets, zoomText } from "./ux";

// UX2 slice 7: Home compaction, the New card page and inbox Back.

const LONG = "A very long card title that keeps going so that it would take four or five lines on a phone if nobody clamped it to two lines";

/** Largest gap between the vertical centres of the boxes: controls on one row differ by a few px, wrapped ones by 40+. */
const centreSpread = (boxes: ({ y: number; height: number } | null)[]) => {
  const c = boxes.map((b) => b!.y + b!.height / 2);
  return Math.max(...c) - Math.min(...c);
};

test.describe("Home on a phone @phone-only", () => {
  test("the top bar is one row of 44 px controls; Account holds the email", async ({ owner, seed }) => {
    await seed.card("Design thing", "Designed");
    await owner.goto(projectUrl(seed));
    const bar = owner.locator(".topbar");
    await expect(bar.locator(".need-count")).toHaveText("1 needs you");
    const boxes = await Promise.all([".project-pick select", ".need-count", ".add-card", ".account > summary"].map((s) => bar.locator(s).boundingBox()));
    for (const b of boxes) expect(b, "every control is on screen").not.toBeNull();
    expect(centreSpread(boxes), "one row").toBeLessThan(14);
    const vw = await owner.evaluate(() => innerWidth);
    for (const b of boxes) expect(b!.x + b!.width).toBeLessThanOrEqual(vw + 0.5);
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
    expect(await tapTargets(bar)).toEqual([]);

    await expect(bar.getByText("owner@example.com")).toBeHidden();
    await bar.getByText("Account").click();
    await expect(bar.getByText("owner@example.com")).toBeVisible();
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("the top bar fits when nothing needs you; large text wraps it instead of crushing the picker", async ({ owner, seed }) => {
    await seed.card("Idea", "Backlog");
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".need-count")).toHaveText("Nothing needs you");
    const bar = owner.locator(".topbar");
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
    expect(await tapTargets(bar)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/ux2-home-topbar-empty.png" });
    await zoomText(owner, 2);
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(0);
    expect(await tapTargets(bar)).toEqual([]);
    const picker = await bar.locator(".project-pick select").boundingBox();
    expect(picker!.width, "the picker stays usable at 200% text").toBeGreaterThan(100);
  });

  test("one featured tile, the rest compact with the title clamped to two lines", async ({ owner, seed }) => {
    await seed.card(LONG, "Designed", { priority: "P1" });
    await seed.card(LONG + " second", "Designed", { priority: "P2" });
    await seed.card("Short one", "Designed");
    await owner.goto(projectUrl(seed));
    const tiles = owner.locator(".decision");
    await expect(tiles).toHaveCount(3);
    await expect(owner.locator(".decision.next")).toHaveCount(1);
    const [featured, compact, short] = await Promise.all([0, 1, 2].map((i) => tiles.nth(i).boundingBox()));
    expect(compact!.height, "compact tile is shorter than the featured one").toBeLessThan(featured!.height);
    const lines = await tiles.nth(1).locator(".decision-title").evaluate((el) => {
      const lh = parseFloat(getComputedStyle(el).lineHeight);
      return el.getBoundingClientRect().height / lh;
    });
    expect(lines).toBeLessThanOrEqual(2.05);
    await expect(tiles.nth(1).locator(".where-in")).toBeHidden();
    await expect(tiles.nth(1).locator(".decision-where")).toContainText("P2");
    expect(short!.height).toBeLessThanOrEqual(compact!.height);
    expect(await tapTargets(owner.locator(".lane-you"))).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/ux2-home-compact.png", fullPage: true });
  });

  test("Back from a ticket restores the inbox scroll position; a link starts at the top", async ({ owner, seed }) => {
    for (let i = 1; i <= 14; i++) await seed.card(`Review item number ${i}`, "Designed");
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".decision")).toHaveCount(14);
    await owner.evaluate(() => scrollTo(0, document.documentElement.scrollHeight));
    await expect.poll(() => owner.evaluate(() => scrollY)).toBeGreaterThan(300);
    const before = await owner.evaluate(() => Math.round(scrollY));
    await owner.locator(".decision").last().click();
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Review item number");
    expect(await owner.evaluate(() => scrollY), "a link lands at the top").toBe(0);

    await owner.goBack();
    await expect(owner.locator(".decision")).toHaveCount(14);
    await expect.poll(() => owner.evaluate(() => Math.round(scrollY))).toBeGreaterThanOrEqual(before - 2);
    expect(await owner.evaluate(() => Math.round(scrollY))).toBeLessThanOrEqual(before + 2);

    // Going forward again and back again keeps working.
    await owner.goForward();
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Review item number");
    await owner.goBack();
    await expect.poll(() => owner.evaluate(() => Math.round(scrollY))).toBeGreaterThanOrEqual(before - 2);
  });

  test("+ Card opens the New card page: heading focused, 44 px controls, Back works", async ({ owner, seed }) => {
    await seed.card("Design thing", "Designed");
    await owner.goto(projectUrl(seed));
    await owner.locator(".add-card").click();
    expect(owner.url()).toContain(`/#/p/${seed.project}/new`);
    await expect(owner.getByRole("heading", { level: 1, name: "New card" })).toBeFocused();
    await expect(owner.getByRole("group", { name: "Card type" })).toBeVisible();
    expect(await tapTargets(owner.locator("main"))).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/ux2-new-card-page.png" });
    await owner.goBack();
    await expect(owner.locator(".home")).toBeVisible();
    expect(owner.url()).not.toContain("/new");
  });

  test("Add to backlog returns to the inbox and says what was added", async ({ owner, seed }) => {
    await owner.goto(projectUrl(seed) + "/new");
    await owner.getByLabel("Title").fill("Brand new idea");
    await owner.getByLabel(/Story/).check();
    await owner.getByRole("button", { name: "Add to backlog" }).click();
    await expect(owner.locator(".home")).toBeVisible();
    await expect(owner.getByRole("status")).toHaveText(/^Added #\d+ to the backlog\.$/);
    expect(owner.url()).not.toContain("/new");
    await owner.locator(".lane-backlog summary, .lane-backlog").first().waitFor();
    await expect(owner.locator(".lane-backlog")).toContainText("Brand new idea");
  });
});

test.describe("New card page", () => {
  test("opens at desktop width too; Cancel returns to the inbox", async ({ owner, seed }) => {
    await owner.goto(projectUrl(seed) + "/new");
    await expect(owner.getByRole("heading", { level: 1, name: "New card" })).toBeFocused();
    await owner.getByRole("button", { name: "Cancel" }).click();
    await expect(owner.locator(".home")).toBeVisible();
    expect(owner.url()).not.toContain("/new");
    await expect(owner.getByRole("status")).toHaveCount(0);
  });
});
