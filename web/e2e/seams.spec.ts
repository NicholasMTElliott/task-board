import { test, expect, projectUrl, axe } from "./fixtures";
import { forceSplit, killLive, liveState, settled } from "./ux";

// UX3 batch A2: the seams the live stream and the split are built on. Nothing here depends on a stream: live status is
// "off", the poll is 10 s, elapsed time shows on working cards, a decision defers background reads, and the split
// layout is reachable only when a browser opts in.

test.describe("Elapsed time on working cards", () => {
  test("Home, the ticket head and a parent's child row say how long the worker has had the card", async ({ owner, seed }) => {
    const parent = await seed.card("A story", "Backlog", { type: "story" });
    const child = await seed.card("Being designed", "Ready for Design", { parent });
    await seed.claim(child, { minutesAgo: 66 });

    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".lane-agents .row", { hasText: "Being designed" }).locator(".tag")).toHaveText(/^Agent working · design · 1 h [56] min$/);
    await owner.screenshot({ path: "test-results/screens/ux3-home-elapsed.png", fullPage: true });

    await owner.goto(projectUrl(seed, child));
    await expect(owner.locator(".ticket-head .tag")).toHaveText(/^Agent working · design · 1 h [56] min$/);
    await expect(owner.locator(".working-note")).toContainText("has been working on this since");

    await owner.goto(projectUrl(seed, parent));
    await expect(owner.locator("#children-h + .run-list .tag")).toHaveText(/^Agent working · design · 1 h [56] min$/);
    expect(await axe(owner)).toEqual([]);
    await owner.emulateMedia({ colorScheme: "dark" });
    expect(await axe(owner)).toEqual([]);
  });

  test("a fresh claim reads under a minute or 1 min, and the elapsed text is not in a live region", async ({ owner, seed }) => {
    const id = await seed.card("Being designed", "Ready for Design");
    await seed.claim(id, { minutesAgo: 0 });
    await owner.goto(projectUrl(seed));
    const tag = owner.locator(".lane-agents .row .tag");
    await expect(tag).toHaveText(/^Agent working · design · (under a minute|1 min)$/);
    expect(await tag.evaluate((el) => !!el.closest("[aria-live], [role=status], [role=alert]"))).toBe(false);
  });

  test("the minute ticks over without a reload", async ({ owner, seed }) => {
    const id = await seed.card("Being designed", "Ready for Design");
    await seed.claim(id, { minutesAgo: 10 });
    await killLive(owner);
    await owner.clock.install();
    await owner.goto(projectUrl(seed));
    const tag = owner.locator(".lane-agents .row .tag");
    await expect(tag).toHaveText(/^Agent working · design · (9|10|11) min$/);
    const before = Number((await tag.innerText()).match(/(\d+) min/)![1]);
    await owner.clock.runFor(125_000);
    const after = Number((await tag.innerText()).match(/(\d+) min/)![1]);
    expect(after).toBeGreaterThanOrEqual(before + 2);
  });
});

test.describe("Live status seam", () => {
  test("with no stream the top bar reports off and the 10 s poll still updates the list", async ({ owner, seed }) => {
    await seed.card("First", "Tested");
    await killLive(owner);
    await owner.clock.install();
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".need-count")).toHaveText("1 needs you");
    expect(await liveState(owner)).toBe("off");

    await seed.card("Second", "Tested");
    await owner.clock.runFor(10_500);
    await expect(owner.locator(".need-count")).toHaveText("2 need you");
  });

  test("the kill switch is optional: without it the status is off too (no stream yet)", async ({ owner, seed }) => {
    await seed.card("First", "Tested");
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".need-count")).toBeVisible();
    expect(await liveState(owner)).toBe("off");
  });
});

test.describe("Background reads wait for a decision", () => {
  test("the 10 s poll does not read the card while a decision is being sent; one read follows once it has settled", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await killLive(owner);
    await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide).toBeVisible();

    const cardGets = new RegExp(`/api/projects/${seed.project}/cards/${id}$`);
    let reads = 0;
    owner.on("request", (r) => { if (r.method() === "GET" && cardGets.test(r.url())) reads++; });
    let release!: () => void;
    const held = new Promise<void>((r) => { release = r; });
    await owner.route(/\/decide$/, async (route) => { await held; await route.continue(); });

    const start = reads;
    await decide.getByRole("button", { name: "Approve, plan the steps" }).click();
    await owner.clock.runFor(10_500); // the poll comes due while the decision is in flight
    await owner.clock.runFor(10_000);
    expect(reads, "no card read while the decision is being sent").toBe(start);

    release();
    await expect(owner.locator(".receipt")).toBeVisible();
    await expect(owner.getByText("Couldn't refresh this card after your decision.")).toHaveCount(0);
    // The settle read, then the one read the poll was owed.
    await expect.poll(() => reads).toBe(start + 2);
    await owner.clock.runFor(1_000);
    expect(reads).toBe(start + 2);
  });

  test("a poll that comes due with no decision in flight reads at once", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await killLive(owner);
    await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("region", { name: "Decision" })).toBeVisible();
    const cardGets = new RegExp(`/api/projects/${seed.project}/cards/${id}$`);
    let reads = 0;
    owner.on("request", (r) => { if (r.method() === "GET" && cardGets.test(r.url())) reads++; });
    await owner.clock.runFor(10_500);
    await expect.poll(() => reads).toBe(1);
  });
});

test.describe("Split layout seam", () => {
  test("off by default: a decision card is the same page at 1280 wide and shows no inbox pane", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket")).toBeVisible();
    await expect(owner.locator(".ticket-focus")).toHaveCount(0);
    await expect(owner.getByTestId("inbox-pane")).toHaveCount(0);
  });

  test("opted in: a decision card latches Focus on a wide screen and the app shows the (empty) inbox pane", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await forceSplit(owner);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    const pane = owner.getByRole("navigation", { name: "Inbox" });
    await expect(pane).toBeAttached(); // empty: no size yet, so Playwright calls it hidden
    await expect(pane).toBeEmpty();
    await expect(owner.locator(".split")).toHaveCount(1);
    await settled(owner);
    expect(await axe(owner)).toEqual([]);
  });

  test("opted in: /full is the page, with no pane; a working card is the page too", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    const working = await seed.card("Being designed", "Ready for Design");
    await seed.claim(working);
    await forceSplit(owner);
    await owner.goto(projectUrl(seed, id) + "/full");
    await expect(owner.locator(".ticket")).toBeVisible();
    await expect(owner.getByTestId("inbox-pane")).toHaveCount(0);
    await owner.goto(projectUrl(seed, working));
    await expect(owner.locator(".ticket-head")).toBeVisible();
    await expect(owner.getByTestId("inbox-pane")).toHaveCount(0);
  });

  test("opted in: leaving the card drops the pane, and Home has none", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await forceSplit(owner);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByTestId("inbox-pane")).toBeAttached();
    await owner.getByRole("link", { name: "Inbox" }).first().click();
    await expect(owner.getByRole("heading", { name: "Waiting on you" })).toBeVisible();
    await expect(owner.getByTestId("inbox-pane")).toHaveCount(0);
  });

  test("opted in but narrower than 64rem: the page is the card's own page, no pane", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await forceSplit(owner);
    await owner.setViewportSize({ width: 1023, height: 800 });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket")).toBeVisible();
    await expect(owner.locator(".ticket-focus")).toHaveCount(0);
    await expect(owner.getByTestId("inbox-pane")).toHaveCount(0);
  });
});
