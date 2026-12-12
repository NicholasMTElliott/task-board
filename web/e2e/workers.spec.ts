import { test, expect, projectUrl, type Seed } from "./fixtures";
import { axeBoth, killLive, settled, tapTargets, waitLive, zoomText } from "./ux";

// P4-1a: the Workers screen (#/p/{project}/workers) and the top bar's link. Display only: it shows what the registry knows
// (worker rows, the card each holds) and never says a card was taken over before its lease ends.

const workersUrl = (s: Seed) => `/#/p/${s.project}/workers`;

/** The page is no wider than the screen. */
async function noSideScroll(page: import("@playwright/test").Page) {
  const w = await page.evaluate(() => ({ scroll: document.documentElement.scrollWidth, inner: innerWidth }));
  expect(w.scroll, `page is ${w.scroll}px wide on a ${w.inner}px screen`).toBeLessThanOrEqual(w.inner);
}

async function stage(seed: Seed) {
  const idle = await seed.worker("Idle worker", { seenSecondsAgo: 3 });
  const busy = await seed.worker("Busy worker", { seenSecondsAgo: 5 });
  const stopping = await seed.worker("Stopping worker", { state: "stopping", seenSecondsAgo: 4 });
  const silent = await seed.worker("Silent worker", { seenSecondsAgo: 100, startedMinutesAgo: 90 });
  await seed.worker("Old worker", { state: "stopped", seenSecondsAgo: 3600, startedMinutesAgo: 200 });
  const working = await seed.card("Add audit logging", "Ready for Design");
  await seed.claimBy(working, busy, { secondsLeft: 100, minutesAgo: 4 });
  const held = await seed.card("Fix the login page", "Ready for Design");
  await seed.claimBy(held, silent, { secondsLeft: 70, minutesAgo: 6 });
  return { idle, busy, stopping, silent, working, held };
}

test.describe("Workers screen", () => {
  test("lists every worker with its state in words, its card, last seen, and folds the stopped ones @phone", async ({ owner, seed }) => {
    const s = await stage(seed);
    await owner.goto(workersUrl(seed));
    await expect(owner.getByRole("heading", { level: 1, name: "Workers" })).toBeVisible();
    await expect(owner.getByTestId("worker-list").getByTestId("worker")).toHaveCount(4); // the stopped one is folded in its own list

    const row = (name: string) => owner.getByTestId("worker").filter({ has: owner.getByRole("heading", { name, exact: true }) });
    // state as text, never colour alone
    await expect(row("Idle worker").getByTestId("worker-status")).toHaveText(/Running · waiting for work/);
    await expect(row("Busy worker").getByTestId("worker-status")).toHaveText(/Running/);
    await expect(row("Stopping worker").getByTestId("worker-status")).toHaveText(/Stopping/);
    await expect(row("Silent worker").getByTestId("worker-status")).toHaveText(/Not responding/);
    await expect(row("Idle worker")).toHaveAttribute("data-status", "running");
    await expect(row("Silent worker")).toHaveAttribute("data-status", "lost");

    // the card a worker holds, as a link; a not-responding worker's card says when it is retried (from the lease, not a guess)
    await expect(row("Busy worker").getByTestId("worker-card")).toContainText(`Working on #${s.working} Add audit logging`);
    await expect(row("Busy worker").getByTestId("worker-card")).toContainText("design");
    await expect(row("Busy worker").getByRole("link", { name: /Add audit logging/ })).toHaveAttribute("href", `#/p/${seed.project}/c/${s.working}`);
    await expect(row("Silent worker").getByTestId("worker-card")).toContainText(`Held #${s.held} Fix the login page`);
    await expect(row("Silent worker").getByTestId("worker-retry")).toHaveText(`Card #${s.held} will be retried in about 2 min.`);
    await expect(row("Idle worker").getByTestId("worker-card")).toHaveCount(0);

    const lastSeen = (name: string) => row(name).locator(".worker-facts div", { has: owner.getByText("Last seen", { exact: true }) }).locator("dd");
    await expect(lastSeen("Busy worker")).toHaveText("under a minute ago");
    await expect(lastSeen("Silent worker")).toHaveText("1 min ago");
    await expect(row("Busy worker")).toContainText("BUILD-PC · Windows 11");
    await expect(row("Busy worker")).toContainText("1.0.0+abc1234");

    // the stopped one is folded; opening shows it
    const folded = owner.getByTestId("stopped-workers");
    await expect(folded.locator("summary")).toHaveText("Stopped workers (1)");
    await expect(folded.getByRole("heading", { name: "Old worker" })).toBeHidden();
    await folded.locator("summary").click();
    await expect(folded.getByRole("heading", { name: "Old worker" })).toBeVisible();
    await expect(folded.getByTestId("worker-status")).toHaveText(/Stopped/);

    await noSideScroll(owner);
    expect(await tapTargets(owner.getByTestId("worker-list"))).toEqual([]);
    expect(await tapTargets(folded.locator("summary"))).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]); // light and dark
    await owner.screenshot({ path: `test-results/screens/p4-1a/workers-${test.info().project.name}.png`, fullPage: true });
  });

  test("the empty state says what to do @phone", async ({ owner, seed }) => {
    await owner.goto(workersUrl(seed));
    await expect(owner.getByTestId("workers-empty")).toContainText("No worker is running. Cards that need an agent will wait.");
    await expect(owner.getByTestId("workers-empty")).toContainText("-WorkerOnly");
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("a worker that goes quiet turns not responding when the page asks again, not before", async ({ owner, seed }) => {
    await seed.worker("Quiet one", { seenSecondsAgo: 40 }); // 5 s from the limit when the page reads it
    await owner.goto(workersUrl(seed));
    const row = owner.getByTestId("worker");
    await expect(row.getByTestId("worker-status")).toHaveText(/Running/);
    // Heartbeats send no message, so the page cannot know the worker still beats: it asks the server once the limit could have
    // passed, keeps the server's status until the answer, and the server (the database clock) says not responding.
    await expect(row).toHaveAttribute("data-status", "lost", { timeout: 25_000 });
    await expect(row.getByTestId("worker-status")).toHaveText(/Not responding/);
  });

  test("a worker that keeps beating stays Running for over 70 s, on the page and in the top bar (no flapping)", async ({ owner, seed }) => {
    test.setTimeout(150_000);
    const w = await seed.worker("Steady worker", { seenSecondsAgo: 2 });
    await owner.goto(workersUrl(seed));
    const row = owner.getByTestId("worker");
    await expect(row).toHaveAttribute("data-status", "running");
    await expect(owner.getByTestId("workers-link")).toHaveText("1 worker");
    // Beats every 10 s on the database clock; nothing notifies. Past 45 s since the page's last answer the page must not guess.
    for (let i = 0; i < 8; i++) {
      await seed.updateWorker(w, { seenSecondsAgo: 0 });
      await owner.waitForTimeout(10_000);
      await expect(row).toHaveAttribute("data-status", "running", { timeout: 1_000 });
      await expect(owner.getByTestId("workers-link")).toHaveText("1 worker", { timeout: 1_000 });
    }
  });

  test("a call that claims a card after the page opened shows the card on its worker @phone", async ({ owner, seed }) => {
    const w = await seed.worker("Claiming worker");
    await owner.goto(workersUrl(seed));
    await waitLive(owner);
    await expect(owner.getByTestId("worker-card")).toHaveCount(0);
    const c = await seed.card("Claimed after load", "Ready for Design");
    await seed.claimBy(c, w);
    await expect(owner.getByTestId("worker-card")).toContainText(`#${c} Claimed after load`);
    await seed.release(c); // the claim ends: the card leaves the worker row
    await expect(owner.getByTestId("worker-card")).toHaveCount(0);
  });

  test("a signed-out answer shows the sign-in banner @phone", async ({ owner, seed }) => {
    await owner.route("**/api/projects/*/workers", (r) => r.fulfill({ status: 401, body: "{}", contentType: "application/json" }));
    await owner.goto(workersUrl(seed));
    await expect(owner.getByRole("alert").filter({ hasText: "You are signed out" })).toBeVisible();
  });

  test("a long name, host and card title wrap: no side scroll, even at 200% text; plain text only @phone", async ({ owner, seed }) => {
    const longName = "W".repeat(100);
    const hostile = `<img src=x onerror=alert(1)> ${"title ".repeat(35)}`.slice(0, 200);
    const w = await seed.worker(longName, { host: "H".repeat(60), seenSecondsAgo: 2 });
    const c = await seed.card(hostile, "Ready for Design");
    await seed.claimBy(c, w);
    await owner.goto(workersUrl(seed));
    await expect(owner.getByTestId("worker")).toHaveCount(1);
    await expect(owner.getByTestId("worker-card")).toContainText("<img src=x onerror=alert(1)>");
    await expect(owner.locator("img[src='x']")).toHaveCount(0);
    await noSideScroll(owner);
    await zoomText(owner, 2);
    await noSideScroll(owner);
    await zoomText(owner, 1);
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("keyboard: Tab reaches the card link, Enter opens the card @phone", async ({ owner, seed }) => {
    const w = await seed.worker("Busy worker");
    const c = await seed.card("Add audit logging", "Ready for Design");
    await seed.claimBy(c, w);
    await owner.goto(workersUrl(seed));
    const link = owner.getByRole("link", { name: /Add audit logging/ });
    await owner.getByRole("link", { name: "Back to inbox" }).focus();
    await owner.keyboard.press("Tab"); // a real Tab: the next stop after the crumb is the worker's card
    await expect(link).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner).toHaveURL(new RegExp(`#/p/${seed.project}/c/${c}$`));
  });

  test("live: a new worker, a state change and a silent worker show without a reload, and focus stays put @phone", async ({ owner, seed }) => {
    const a = await seed.worker("First worker", { seenSecondsAgo: 2 });
    const c = await seed.card("Add audit logging", "Ready for Design");
    await seed.claimBy(c, a);
    await owner.goto(workersUrl(seed));
    await waitLive(owner);
    await expect(owner.getByTestId("worker")).toHaveCount(1);
    const link = owner.getByRole("link", { name: /Add audit logging/ });
    await link.focus();

    await seed.worker("Second worker");
    await expect(owner.getByTestId("worker")).toHaveCount(2);
    await expect(link).toBeFocused(); // a live update never moves focus

    await seed.updateWorker(a, { state: "stopping" });
    await expect(owner.getByTestId("worker").filter({ has: owner.getByRole("heading", { name: "First worker" }) }).getByTestId("worker-status")).toHaveText(/Finishing its card, then stopping/);

    // the sweeper's lost mark: the row stops reporting, then is marked
    await seed.updateWorker(a, { seenSecondsAgo: 120, lost: true });
    await expect(owner.getByTestId("worker").filter({ has: owner.getByRole("heading", { name: "First worker" }) })).toHaveAttribute("data-status", "lost");
    await expect(link).toBeFocused();

    // a heartbeat clears it
    await seed.updateWorker(a, { seenSecondsAgo: 1, lost: false });
    await expect(owner.getByTestId("worker").filter({ has: owner.getByRole("heading", { name: "First worker" }) })).toHaveAttribute("data-status", "stopping");
    await seed.removeWorker(a);
    await expect(owner.getByTestId("worker")).toHaveCount(1);
  });

  test("without the stream the 10 s poll still brings a new worker @phone", async ({ owner, seed }) => {
    await killLive(owner);
    await seed.worker("First worker");
    await owner.goto(workersUrl(seed));
    await expect(owner.getByTestId("worker")).toHaveCount(1);
    await seed.worker("Second worker");
    await expect(owner.getByTestId("worker")).toHaveCount(2, { timeout: 20_000 });
  });

  test("a failed read keeps what was shown and offers Try again @phone", async ({ owner, seed }) => {
    await killLive(owner); // the 10 s poll is the only trigger, so the failing read is the poll's
    await seed.worker("First worker");
    await owner.goto(workersUrl(seed));
    await expect(owner.getByTestId("worker")).toHaveCount(1);
    await owner.route("**/api/projects/*/workers", (r) => r.fulfill({ status: 500, body: "{}", contentType: "application/json" }));
    await expect(owner.getByTestId("workers-failed")).toContainText("Couldn't refresh the workers", { timeout: 20_000 });
    await expect(owner.getByTestId("worker")).toHaveCount(1); // what was shown stays
    await owner.unroute("**/api/projects/*/workers");
    await owner.getByRole("button", { name: "Try again" }).click();
    await expect(owner.getByTestId("workers-failed")).toHaveCount(0);
    await expect(owner.getByTestId("worker")).toHaveCount(1);
  });
});

test.describe("Top bar link", () => {
  test("desktop: the count of running workers, and a warning only when cards wait and no agent works", async ({ owner, seed }) => {
    await owner.goto(projectUrl(seed));
    await expect(owner.getByTestId("workers-link")).toHaveText("0 workers");
    await expect(owner.getByTestId("workers-link")).not.toHaveClass(/warn/); // nothing is waiting for an agent yet: no warning words

    const queued = await seed.card("Waiting for an agent", "Ready for Design");
    await owner.reload();
    await expect(owner.getByTestId("workers-link")).toHaveClass(/warn/);
    await expect(owner.getByTestId("workers-link")).toHaveText("No worker running");

    // a card being worked on means somebody is alive: the warning goes (the registry may just be slow)
    await seed.claim(queued);
    await owner.reload();
    await expect(owner.getByTestId("workers-link")).not.toHaveClass(/warn/);
    await expect(owner.getByTestId("workers-link")).toHaveText("0 workers");

    await seed.worker("Worker one");
    await owner.reload();
    await expect(owner.getByTestId("workers-link")).toHaveText("1 worker");
    await seed.worker("Worker two");
    await owner.reload();
    await expect(owner.getByTestId("workers-link")).toHaveText("2 workers");
    await owner.getByTestId("workers-link").click();
    await expect(owner.getByRole("heading", { level: 1, name: "Workers" })).toBeVisible();
    await expect(owner.getByRole("heading", { level: 1, name: "Workers" })).toBeFocused(); // in-app navigation moves focus once
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("a stopping or silent worker does not count as running", async ({ owner, seed }) => {
    await seed.worker("Stopping", { state: "stopping" });
    await seed.worker("Silent", { seenSecondsAgo: 300 });
    await seed.worker("Old", { state: "stopped", seenSecondsAgo: 5000 });
    await owner.goto(projectUrl(seed));
    await expect(owner.getByTestId("workers-link")).toHaveText("1 worker finishing"); // no running worker, and no card waiting: no warning
    await expect(owner.getByTestId("workers-link")).not.toHaveClass(/warn/);
  });

  test("phone: the link and the warning are in the Account panel @phone-only", async ({ owner, seed }) => {
    await seed.card("Waiting for an agent", "Ready for Design");
    await owner.goto(projectUrl(seed));
    await settled(owner);
    await expect(owner.getByTestId("workers-link")).toBeHidden(); // folded away
    await owner.getByText("Account", { exact: true }).click();
    const link = owner.getByTestId("workers-link");
    await expect(link).toBeVisible();
    await expect(link).toHaveText("No worker running");
    await expect(link).toHaveClass(/warn/);
    expect(await tapTargets(owner.locator(".account-panel"))).toEqual([]);
    await noSideScroll(owner);
    expect(await axeBoth(owner)).toEqual([]);
    await link.click();
    await expect(owner.getByRole("heading", { level: 1, name: "Workers" })).toBeVisible();
  });
});
