import { test, expect, projectUrl, fullUrl, axe } from "./fixtures";
import { killLive, liveState, waitLive } from "./ux";

// UX3 batch A2: the seams the live stream is built on. Nothing here depends on a stream: live status is
// "off", the poll is 10 s, elapsed time shows on working cards and a decision defers background reads.
// (The split layout has its own spec, split.spec.ts.)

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

    await owner.goto(fullUrl(seed, parent)); // the child list is on the full card (a Backlog story opens as the split)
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
    // The fake browser clock jumps ahead but the server's real clock does not: a list read that finished during the jump would
    // re-learn the server's time (from its Date header) and undo it. Hold the polls' reads, so the only thing that changes
    // the text is the minute clock.
    let release!: () => void;
    const held = new Promise<void>((r) => { release = r; });
    let reads = 0;
    // (The Workers read counts too: its answer carries the same Date header.)
    await owner.route(/\/api\/projects\/[^/]+\/(cards|workers)$/, async (route) => {
      if (route.request().method() === "GET") { reads++; await held; }
      await route.continue();
    });
    try {
      await owner.clock.runFor(125_000);
      const after = Number((await tag.innerText()).match(/(\d+) min/)![1]);
      // The text is re-rendered on the minute boundaries of the server clock, so a 125 s jump shows at least one more minute
      // (the last boundary is up to 60 s before the end), usually two.
      expect(after).toBeGreaterThanOrEqual(before + 1);
      expect(reads, "polls came due (and were held): no list read completed during the advance").toBeGreaterThan(0);
    } finally {
      release();
    }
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

  test("without the kill switch the stream opens and the status becomes live", async ({ owner, seed }) => {
    await seed.card("First", "Tested");
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".need-count")).toBeVisible();
    await waitLive(owner);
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
