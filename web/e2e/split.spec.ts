import type { Page } from "@playwright/test";
import { test, expect, projectUrl, samplePng, type Seed } from "./fixtures";
import { axeBoth, settled, waitLive } from "./ux";

// UX3 slice 5: on a wide screen (64rem and up) a card that needs a decision opens as a split: the inbox pane on the left,
// the Focus decision on the right. Desktop project only (1280 wide); the edge is tested at 1024 and 1023.

const DESIGN = "Print a greeting.\n\n- Read the name from argv\n- Default to 'world'";

async function designed(seed: Seed, title: string, priority?: string) {
  const id = await seed.card(title, "Designed", { priority });
  await seed.section(id, "design", DESIGN);
  return id;
}

const pane = (page: Page) => page.getByTestId("inbox-pane");
const current = (page: Page) => page.locator('[aria-current="page"]');
const heading = (page: Page) => page.locator(".ticket-focus h1");

/** Where the keyboard is: the pane's rows are links, the bar's actions are buttons. */
const focusedIn = (page: Page, selector: string) => page.evaluate((s) => !!document.activeElement?.closest(s), selector);

test.describe("Split layout", () => {
  test("decision cards open as a split: Designed, Step Review, questions, Error and Backlog", async ({ owner, seed }) => {
    const d = await designed(seed, "Greeter CLI");

    const review = await seed.card("Greeting feature", "Step Review", { priority: "P2" });
    await seed.contract(review, "approved");
    const [s1] = await seed.steps(review, [{ title: "Show greeting on home", needsOwner: true, status: "presented", proof: "Screenshot" }]);
    await seed.attempt(s1, { status: "presented", verdict: "Greeting shows at the top of home.", check: "pass", checkOutput: "Passed! 12 tests" });

    const asking = await seed.card("Import tool", "Design Questions");
    await seed.question(asking, [{ header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }] }], { returnColumn: "Ready for Design" });

    const failed = await seed.card("Import customer records", "Error", { priority: "P0" });
    await seed.event(failed, "step", "The agent could not start: the image is missing.", { step: "create_design", state: "Ready for Design", outcome: "ERROR" });

    const backlog = await seed.card("Idea", "Backlog");

    for (const id of [d, review, asking, failed, backlog]) {
      await owner.goto(projectUrl(seed, id));
      await expect(owner.locator(".ticket-focus"), `card ${id} is Focus`).toBeVisible();
      await expect(pane(owner), `card ${id} has the pane`).toBeVisible();
      await expect(owner.locator(".split")).toHaveCount(1);
    }
  });

  test("a working card and a Done card are the full page, with no pane", async ({ owner, seed }) => {
    const working = await seed.card("Being designed", "Ready for Design");
    await seed.claim(working);
    const done = await seed.card("Shipped", "Done");
    for (const id of [working, done]) {
      await owner.goto(projectUrl(seed, id));
      await expect(owner.locator(".ticket-head")).toBeVisible();
      await expect(owner.locator(".ticket-focus")).toHaveCount(0);
      await expect(pane(owner)).toHaveCount(0);
    }
  });

  test("the edge: 1024 wide is a split, 1023 is the full page", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI");
    await owner.setViewportSize({ width: 1024, height: 800 });
    await owner.goto(projectUrl(seed, id));
    await expect(pane(owner)).toBeVisible();
    await owner.setViewportSize({ width: 1023, height: 800 });
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await expect(owner.locator(".ticket")).toBeVisible();
    await expect(owner.locator(".ticket-focus")).toHaveCount(0);
    await expect(pane(owner)).toHaveCount(0);
  });

  test("/full is the full card with Back to decision; Exit focus goes there", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI");
    await owner.goto(projectUrl(seed, id) + "/full");
    await expect(owner.locator(".ticket-head")).toBeVisible();
    await expect(pane(owner)).toHaveCount(0);
    await expect(owner.getByRole("link", { name: "Back to decision" })).toBeVisible();
    await owner.getByRole("link", { name: "Back to decision" }).click();
    await expect(pane(owner)).toBeVisible();
    await owner.getByRole("link", { name: "Exit focus" }).click();
    await expect(owner.locator(".ticket-head")).toBeVisible();
    await expect(owner).toHaveURL(/\/full$/);
    await expect(pane(owner)).toHaveCount(0);
  });

  test("the header names the place in the queue; the pane lists Needs you in rank order, then Agents", async ({ owner, seed }) => {
    const b = await designed(seed, "Beta task", "P2");
    const a = await designed(seed, "Alpha task", "P0");
    const working = await seed.card("Being designed", "Ready for Design");
    await seed.claim(working, { minutesAgo: 12 });
    await seed.card("Waiting its turn", "Approved");
    await owner.goto(projectUrl(seed, b));
    await expect(pane(owner).getByRole("heading", { name: "Needs you (2)" })).toBeVisible();
    const rows = pane(owner).locator("ol > li");
    await expect(rows).toHaveCount(2);
    await expect(rows.nth(0)).toContainText("Alpha task");
    await expect(rows.nth(1)).toContainText("Beta task");
    await expect(rows.nth(0)).toContainText("First: priority P0.");
    await expect(owner.locator(".focus-kicker")).toHaveText("Review 2 of 2");
    await expect(pane(owner).getByRole("heading", { name: "Agents" })).toBeVisible();
    await expect(pane(owner).getByRole("link", { name: /Being designed/ })).toContainText(/design · 1[12] min/);
    await expect(pane(owner).getByRole("link", { name: /Waiting its turn/ })).toContainText("merge queued");
    void a;
  });

  test("aria-current marks the open card and follows the selection", async ({ owner, seed }) => {
    const a = await designed(seed, "Alpha task", "P0");
    const b = await designed(seed, "Beta task", "P1");
    await owner.goto(projectUrl(seed, a));
    await expect(current(owner)).toHaveCount(1);
    await expect(current(owner)).toContainText("Alpha task");
    await pane(owner).getByRole("link", { name: /Beta task/ }).click();
    await expect(heading(owner)).toContainText("Beta task");
    await expect(current(owner)).toHaveCount(1);
    await expect(current(owner)).toContainText("Beta task");
    void b;
  });
});

test.describe("Split keyboard path", () => {
  test("Skip to decision, a row, Review next: focus lands on the right heading and the list keeps its place", async ({ owner, seed }) => {
    // Enough cards that the pane scrolls on its own.
    const ids: string[] = [];
    for (let i = 0; i < 12; i++) ids.push(await designed(seed, `Task number ${String(i + 1).padStart(2, "0")}`, `P${i % 3}`));
    await owner.goto(projectUrl(seed, ids[0]));
    await expect(pane(owner)).toBeVisible();
    await expect(heading(owner)).toBeVisible();
    await settled(owner);
    const first = await current(owner).innerText();

    // Tab from the top bar (the count, then the Workers link): Skip to decision first, then the rows.
    await owner.locator(".need-count").focus();
    await owner.keyboard.press("Tab");
    await expect(owner.getByTestId("workers-link")).toBeFocused();
    await owner.keyboard.press("Tab");
    await expect(owner.getByRole("button", { name: "Skip to decision" })).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(heading(owner)).toBeFocused();

    await owner.getByRole("button", { name: "Skip to decision" }).focus();
    await owner.keyboard.press("Tab");
    await expect(pane(owner).getByRole("link").first()).toBeFocused();
    await expect(current(owner)).toHaveCount(1);
    expect(await current(owner).innerText()).toBe(first);

    // The pane scrolls on its own; keep it where it is for the rest of the walk.
    const scrollTop = await pane(owner).evaluate((el) => { el.scrollTop = 40; return el.scrollTop; });
    expect(scrollTop).toBe(40);

    // Enter on row 2: its heading is focused.
    await owner.keyboard.press("Tab");
    const second = pane(owner).getByRole("link").nth(1);
    await expect(second).toBeFocused();
    const secondText = (await second.innerText()).split("\n")[0];
    await owner.keyboard.press("Enter");
    await expect(heading(owner)).toBeFocused();
    await expect(heading(owner)).toContainText(secondText.replace(/^#\d+\s*/, "").trim());
    await expect(current(owner)).toContainText(secondText.replace(/^#\d+\s*/, "").trim());

    // Tab from the heading reaches the decision bar.
    for (let i = 0; i < 15 && !(await focusedIn(owner, ".decision-bar")); i++) await owner.keyboard.press("Tab");
    expect(await focusedIn(owner, ".decision-bar")).toBe(true);
    await owner.getByRole("button", { name: "Approve, plan the steps" }).focus();
    await owner.keyboard.press("Enter");

    // The receipt's Review next takes focus; Enter opens the next card, whose heading takes focus.
    const next = owner.getByRole("link", { name: /Review next/ });
    await expect(next).toBeFocused();
    const nextText = (await next.innerText()).replace(/^Review next:\s*#\d+\s*/, "").trim();
    await owner.keyboard.press("Enter");
    await expect(heading(owner)).toBeFocused();
    await expect(heading(owner)).toContainText(nextText);
    await expect(current(owner)).toContainText(nextText);
    expect(await pane(owner).evaluate((el) => el.scrollTop)).toBe(scrollTop);
  });

  test("typing a note keeps the bar visible; a question's video plays inline", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI");
    await owner.goto(projectUrl(seed, id));
    await owner.getByText("Add note").click();
    const note = owner.getByLabel("Note for the agent (optional)");
    await note.fill("Keep it short");
    await expect(note).toBeFocused();
    await expect(owner.getByRole("group", { name: "Decide" })).toBeVisible();
    await expect(owner.locator(".decision-bar.away")).toHaveCount(0);

    const q = await seed.card("Import tool", "Design Questions");
    await seed.question(q, [{
      header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }],
      evidence: [{ kind: "video", caption: "Import run", content: Buffer.from("not a real video"), contentType: "video/mp4" }],
    }], { returnColumn: "Ready for Design" });
    await owner.goto(projectUrl(seed, q));
    await owner.reload();
    await expect(owner.locator(".question video")).toHaveCount(1);
    await expect(owner.getByRole("dialog")).toHaveCount(0);
  });
});

test.describe("Split and live updates", () => {
  test("the open card moved on: NoLongerNeeds on the right and a pinned Open row in the pane", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI", "P0");
    await designed(seed, "Another card", "P1");
    await owner.goto(projectUrl(seed, id));
    await expect(heading(owner)).toBeVisible();
    await waitLive(owner);
    await seed.moveCard(id, "Ready for Contract");
    await expect(owner.getByText(/This card no longer needs you/)).toBeVisible({ timeout: 5_000 });
    const open = pane(owner).getByRole("region", { name: "Open" });
    await expect(open).toContainText("Greeter CLI");
    await expect(open).toContainText("now in Ready for Contract");
    await expect(open.locator('[aria-current="page"]')).toHaveCount(1);
    // Exactly one current link in the whole pane: the pinned card is not also listed under Agents (it is queued for an agent now).
    await expect(pane(owner).locator('[aria-current="page"]')).toHaveCount(1);
    await expect(pane(owner).getByRole("region", { name: "Agents" }).getByRole("link", { name: /Greeter CLI/ })).toHaveCount(0);
    await expect(pane(owner).locator("ol > li")).toHaveCount(1);
    await expect(owner.locator(".split")).toHaveCount(1); // no layout flip
    await owner.screenshot({ path: "test-results/screens/ux3-after/ux3-split-no-longer.png" });
    // Navigating away drops the pin.
    await pane(owner).getByRole("link", { name: /Another card/ }).click();
    await expect(heading(owner)).toContainText("Another card");
    await expect(pane(owner).getByRole("heading", { name: "Open" })).toHaveCount(0);
  });

  test("a new card arriving adds a row; the open decision and focus stay where they were", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI");
    await owner.goto(projectUrl(seed, id));
    await expect(heading(owner)).toBeVisible();
    await waitLive(owner);
    await owner.getByRole("button", { name: "Redo design" }).focus();
    await owner.evaluate(() => { (document.querySelector(".ticket-focus") as HTMLElement & { __same?: boolean }).__same = true; });
    await expect(pane(owner).locator("ol > li")).toHaveCount(1);
    await designed(seed, "Fresh arrival", "P0");
    await expect(pane(owner).locator("ol > li")).toHaveCount(2, { timeout: 5_000 });
    await expect(owner.getByRole("button", { name: "Redo design" })).toBeFocused();
    expect(await owner.evaluate(() => (document.querySelector(".ticket-focus") as HTMLElement & { __same?: boolean }).__same)).toBe(true);
    await expect(current(owner)).toContainText("Greeter CLI");
    await expect(owner.getByTestId("live-announcer")).toContainText("Fresh arrival");
  });

  test("an empty inbox says so; the receipt says nothing else needs you", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI");
    await owner.goto(projectUrl(seed, id));
    await expect(pane(owner)).toBeVisible();
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.locator(".receipt")).toContainText("Nothing else needs you right now.");
    await expect(pane(owner).getByText("Nothing to review. Agents will put work here when it needs a decision.")).toBeVisible({ timeout: 5_000 });
    await owner.screenshot({ path: "test-results/screens/ux3-after/ux3-split-empty.png" });
  });
});

test.describe("Split narrowing", () => {
  test("narrowed below 64rem after opening: the pane hides, the decision node and focus stay; widening brings the pane back", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI");
    await designed(seed, "Another card", "P1");
    await owner.goto(projectUrl(seed, id));
    await expect(pane(owner)).toBeVisible();
    const redo = owner.getByRole("button", { name: "Redo design" });
    await redo.focus();
    await owner.evaluate(() => { (document.querySelector(".ticket-focus") as HTMLElement & { __same?: boolean }).__same = true; });

    await owner.setViewportSize({ width: 640, height: 900 });
    await expect(pane(owner)).toBeHidden();
    await expect(redo).toBeFocused();
    expect(await owner.evaluate(() => (document.querySelector(".ticket-focus") as HTMLElement & { __same?: boolean }).__same)).toBe(true);
    expect(await owner.evaluate(() => getComputedStyle(document.querySelector(".split")!).display)).toBe("block");
    await owner.screenshot({ path: "test-results/screens/ux3-after/ux3-split-narrowed.png" });

    await owner.setViewportSize({ width: 1280, height: 900 });
    await expect(pane(owner)).toBeVisible();
    await expect(redo).toBeFocused();
  });
});

test.describe("Split accessibility and screenshots", () => {
  test("axe passes in light and dark at 1280", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI", "P0");
    await designed(seed, "Another card", "P1");
    const working = await seed.card("Being designed", "Ready for Design");
    await seed.claim(working, { minutesAgo: 5 });
    await owner.goto(projectUrl(seed, id));
    await expect(pane(owner)).toBeVisible();
    await settled(owner);
    expect(await axeBoth(owner)).toEqual([]);
  });

  for (const width of [1280, 1440]) {
    test(`screenshots at ${width}, light and dark`, async ({ owner, seed }) => {
      const id = await designed(seed, "Greeter CLI", "P0");
      await designed(seed, "Another card", "P1");
      const working = await seed.card("Being designed", "Ready for Design");
      await seed.claim(working, { minutesAgo: 12 });
      const review = await seed.card("Greeting feature", "Step Review", { priority: "P2" });
      await seed.contract(review, "approved");
      const [s1] = await seed.steps(review, [{ title: "Show greeting on home", needsOwner: true, status: "presented", proof: "Screenshot" }]);
      const a = await seed.attempt(s1, { status: "presented", verdict: "Greeting shows at the top of home.", check: "pass", checkOutput: "Passed! 12 tests" });
      await seed.evidence(a, "image", "Home with the greeting", samplePng(480, 270), "image/png", 0);
      await owner.setViewportSize({ width, height: 900 });
      const dir = "test-results/screens/ux3-after";
      for (const scheme of ["light", "dark"] as const) {
        await owner.emulateMedia({ colorScheme: scheme });
        await owner.goto(projectUrl(seed, id));
        await expect(pane(owner)).toBeVisible();
        await owner.evaluate(() => document.fonts.ready);
        await owner.screenshot({ path: `${dir}/ux3-split-${scheme}-${width}.png` });
        await owner.goto(projectUrl(seed, review));
        await expect(pane(owner)).toBeVisible();
        await owner.evaluate(() => document.fonts.ready);
        await owner.screenshot({ path: `${dir}/ux3-split-step-review-${scheme}-${width}.png` });
        await owner.goto(projectUrl(seed));
        await expect(owner.getByRole("heading", { name: "In progress" })).toBeVisible();
        await owner.screenshot({ path: `${dir}/ux3-home-elapsed-${scheme}-${width}.png`, fullPage: true });
      }
    });
  }

  test("receipt in the split", async ({ owner, seed }) => {
    const id = await designed(seed, "Greeter CLI", "P0");
    await designed(seed, "Another card", "P1");
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.getByRole("link", { name: /Review next/ })).toBeVisible();
    await owner.screenshot({ path: "test-results/screens/ux3-after/ux3-split-receipt.png" });
  });
});
