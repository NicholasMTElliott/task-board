import { test, expect, projectUrl, killLiveListener } from "./fixtures";
import { axeBoth, killLive, liveState, msUntil, requestsTo, waitLive } from "./ux";

// UX3 slices 3a and 3b: the live stream on the client. The e2e API runs with a 2 s heartbeat, 1 s reconnect and 500 ms retry
// (playwright.config.ts). Every "nothing happened" check has a positive control next to it; every live test waits for
// `data-live="live"` before it writes.

const LIST = /\/api\/projects\/[^/]+\/cards$/;
const cardGet = (project: string, id: string) => new RegExp(`/api/projects/${project}/cards/${id}$`);
const median = (xs: number[]) => [...xs].sort((a, b) => a - b)[Math.floor(xs.length / 2)];

test.describe("Live stream: refetch", () => {
  test("a card moved behind the page's back shows within 5 s (five moves, median reported)", async ({ owner, seed }) => {
    const ids: string[] = [];
    for (let i = 1; i <= 5; i++) ids.push(await seed.card(`Review item ${i}`, "Ready for Design"));
    await owner.goto(projectUrl(seed));
    await waitLive(owner);

    const times: number[] = [];
    for (let i = 0; i < ids.length; i++) {
      const row = owner.locator(".lane-you .decision", { hasText: `Review item ${i + 1}` });
      times.push(await msUntil(owner, row, () => seed.moveCard(ids[i], "Designed"), 8_000));
    }
    const m = median(times);
    console.log(`UX3 move-to-screen over live (ms): ${times.join(", ")}  median ${m}  worst ${Math.max(...times)}`);
    test.info().annotations.push({ type: "move-to-screen-ms", description: `median ${m}, worst ${Math.max(...times)}, all ${times.join("/")}` });
    for (const t of times) expect(t).toBeLessThan(5_000);
  });

  test("a claim shows as working with elapsed time; a lease renewal makes no list request", async ({ owner, seed }) => {
    const id = await seed.card("Being designed", "Ready for Design");
    const other = await seed.card("Waiting for review", "Ready for Design");
    await owner.goto(projectUrl(seed));
    await waitLive(owner);

    await seed.claim(id, { minutesAgo: 0 });
    await expect(owner.locator(".lane-agents .row", { hasText: "Being designed" }).locator(".tag"))
      .toHaveText(/^Agent working · design · (under a minute|1 min)$/, { timeout: 5_000 });

    const lists = await requestsTo(owner, LIST, async () => {
      await seed.renew(id);
      await owner.waitForTimeout(2_000);
    });
    expect(lists, "a lease renewal triggers no card list read").toBe(0);

    // Positive control: the same wait with a real change does read the list.
    await seed.moveCard(other, "Designed");
    await expect(owner.locator(".lane-you .decision", { hasText: "Waiting for review" })).toBeVisible({ timeout: 5_000 });
  });

  test("an open decision is kept: a detail refetch never remounts it, moves focus or touches the note", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    const other = await seed.card("Another card", "Ready for Design");
    await owner.goto(projectUrl(seed, id));
    await waitLive(owner);
    await owner.getByText("Add note").click(); // the split's note is behind this disclosure
    const note = owner.getByLabel("Note for the agent (optional)");
    await note.fill("Please keep the greeting short");
    await note.evaluate((el) => { (el as HTMLElement & { __marker?: string }).__marker = "same-node"; });

    const detail = owner.waitForResponse((r) => r.request().method() === "GET" && cardGet(seed.project, id).test(r.url()), { timeout: 8_000 });
    const list = owner.waitForResponse((r) => r.request().method() === "GET" && LIST.test(r.url()), { timeout: 8_000 });
    await seed.event(id, "step", "Ran a check.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await seed.comment(id, "A comment from another tab");
    await seed.moveCard(other, "Designed");
    await detail;
    await list;
    // The new step result is now the proof for this decision (a comment is only on the full card, which the split doesn't show).
    await expect(owner.getByText("Ran a check.")).toBeVisible({ timeout: 5_000 });

    await expect(note).toBeFocused();
    await expect(note).toHaveValue("Please keep the greeting short");
    expect(await note.evaluate((el) => (el as HTMLElement & { __marker?: string }).__marker)).toBe("same-node");
  });

  test("a change while a decision is being sent never shows 'no longer needs you'", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    await waitLive(owner);
    await owner.evaluate(() => {
      const w = window as unknown as { __sawGone: boolean };
      w.__sawGone = false;
      new MutationObserver(() => {
        if (document.body.textContent?.includes("no longer needs you")) w.__sawGone = true;
      }).observe(document.body, { subtree: true, childList: true, characterData: true });
    });

    let release!: () => void;
    const held = new Promise<void>((r) => { release = r; });
    // The server records the decision (the card moves) but the answer is held back: the stream reports the move while the page is still sending.
    await owner.route(/\/decide$/, async (route) => {
      const response = await route.fetch();
      await held;
      await route.fulfill({ response });
    });
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect.poll(() => seed.column(id)).toBe("Ready for Contract");
    await owner.waitForTimeout(1_500);
    release();
    await expect(owner.locator(".receipt")).toBeVisible();
    await owner.waitForTimeout(1_000);
    expect(await owner.evaluate(() => (window as unknown as { __sawGone: boolean }).__sawGone)).toBe(false);
  });

  test("a live change during the settle read: no false 'couldn't refresh', one trailing read", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    await waitLive(owner);

    let armed = false;
    let delayed = false;
    let reads = 0;
    await owner.route(/\/decide$/, async (route) => {
      const response = await route.fetch();
      await route.fulfill({ response });
      armed = true;
    });
    await owner.route(cardGet(seed.project, id), async (route) => {
      if (route.request().method() === "GET" && armed) {
        reads++;
        if (!delayed) { delayed = true; await new Promise((r) => setTimeout(r, 1_500)); } // the settle read, held while the stream reports changes
      }
      await route.continue();
    });
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.locator(".receipt")).toBeVisible();
    await seed.event(id, "step", "More agent output.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });

    await expect(owner.getByText("Couldn't refresh this card after your decision.")).toHaveCount(0);
    await expect.poll(() => reads, { timeout: 8_000 }).toBeGreaterThanOrEqual(2);
    await owner.waitForTimeout(2_500);
    expect(reads, "the settle read plus one trailing read").toBe(2);
    await expect(owner.getByText("Couldn't refresh this card after your decision.")).toHaveCount(0);
  });
});

test.describe("Live stream: connection", () => {
  test("the server's listener dies: down, then live again; what changed in the gap shows and the list is read again", async ({ owner, seed }) => {
    const id = await seed.card("Arrives in the gap", "Ready for Design");
    await owner.goto(projectUrl(seed));
    await waitLive(owner);

    const reads: number[] = [];
    owner.on("request", (r) => { if (r.method() === "GET" && LIST.test(r.url())) reads.push(Date.now()); });
    expect(await killLiveListener()).toBeGreaterThan(0);
    await expect(owner.locator("header.topbar")).toHaveAttribute("data-live", "down", { timeout: 5_000 });
    await seed.moveCard(id, "Designed");
    await waitLive(owner, 8_000);
    const liveAt = Date.now();
    await expect(owner.locator(".lane-you .decision", { hasText: "Arrives in the gap" })).toBeVisible({ timeout: 5_000 });
    expect(reads.length, "a list read follows the listener's return").toBeGreaterThan(0);
    expect(reads.some((t) => t <= liveAt + 1_000)).toBe(true);
  });

  test("the client's stream ends: connecting, then live on the second hello; a change in between shows", async ({ owner, seed }) => {
    const id = await seed.card("Arrives between streams", "Ready for Design");
    let n = 0;
    let release!: () => void;
    const gate = new Promise<void>((r) => { release = r; });
    await owner.route(/\/api\/projects\/[^/]+\/live$/, async (route) => {
      n++;
      if (n === 1) {
        await route.fulfill({
          status: 200,
          headers: { "content-type": "text/event-stream", "cache-control": "no-cache" },
          body: `retry: 500\n\nevent: hello\ndata: {"serverTime":"${new Date().toISOString()}","live":true,"heartbeat":2}\n\n`,
        });
        return;
      }
      if (n === 2) await gate; // the second connection is held while the change is made
      await route.fallback();
    });
    await owner.goto(projectUrl(seed));
    // The first stream said hello and ended: the browser reconnects (500 ms) and that request is held, so the tab is "connecting".
    await expect.poll(() => n, { timeout: 8_000 }).toBeGreaterThanOrEqual(2);
    await expect(owner.locator("header.topbar")).toHaveAttribute("data-live", "connecting");
    await seed.moveCard(id, "Designed");
    release();
    const start = Date.now();
    await expect(owner.locator(".lane-you .decision", { hasText: "Arrives between streams" })).toBeVisible({ timeout: 5_000 });
    expect(Date.now() - start).toBeLessThan(5_000);
    await waitLive(owner);
  });

  test("a stream that goes quiet is recreated after 2.5 heartbeats", async ({ owner, seed }) => {
    await seed.card("Anything", "Tested");
    await owner.addInitScript(() => {
      const w = window as unknown as { __es: { closed: boolean }[] };
      w.__es = [];
      class Fake extends EventTarget {
        closed = false;
        readyState = 1;
        static CLOSED = 2;
        onerror: (() => void) | null = null;
        constructor() {
          super();
          w.__es.push(this);
          setTimeout(() => {
            const e = new Event("hello") as Event & { data: string };
            e.data = JSON.stringify({ serverTime: new Date().toISOString(), live: true, heartbeat: 2 });
            this.dispatchEvent(e);
          }, 50);
        }
        close() { this.closed = true; this.readyState = 2; }
      }
      (window as unknown as { EventSource: unknown }).EventSource = Fake;
    });
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    const at = Date.now();
    await expect.poll(() => owner.evaluate(() => (window as unknown as { __es: unknown[] }).__es.length), { timeout: 10_000 }).toBeGreaterThanOrEqual(2);
    const elapsed = Date.now() - at;
    expect(elapsed).toBeGreaterThan(3_500); // 2.5 x 2 s of silence first
    expect(await owner.evaluate(() => (window as unknown as { __es: { closed: boolean }[] }).__es[0].closed)).toBe(true);
  });

  test("a hidden tab fetches nothing; showing it reconciles once", async ({ owner, seed }) => {
    const id = await seed.card("Arrives while hidden", "Ready for Design");
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    const setVisibility = (v: "hidden" | "visible") => owner.evaluate((state) => {
      Object.defineProperty(document, "visibilityState", { value: state, configurable: true });
      document.dispatchEvent(new Event("visibilitychange"));
    }, v);

    await owner.waitForTimeout(1_200); // the `hello` reconcile (300 ms debounce) has been read
    await setVisibility("hidden");
    const whileHidden = await requestsTo(owner, LIST, async () => {
      await seed.moveCard(id, "Designed");
      await owner.waitForTimeout(2_000);
    });
    expect(whileHidden).toBe(0);
    await expect(owner.locator(".lane-you .decision", { hasText: "Arrives while hidden" })).toHaveCount(0);

    const onShow = await requestsTo(owner, LIST, async () => {
      await setVisibility("visible");
      await expect(owner.locator(".lane-you .decision", { hasText: "Arrives while hidden" })).toBeVisible({ timeout: 5_000 });
      await owner.waitForTimeout(1_500);
    });
    expect(onShow).toBe(1);
  });

  test("the kill switch keeps the poll path: no stream is opened, the 10 s poll still updates", async ({ owner, seed }) => {
    await seed.card("First", "Tested");
    await killLive(owner);
    await owner.clock.install();
    const streams = await requestsTo(owner, /\/live$/, async () => {
      await owner.goto(projectUrl(seed));
      await expect(owner.locator(".need-count")).toHaveText("1 needs you");
      expect(await liveState(owner)).toBe("off");
      await seed.card("Second", "Tested");
      await owner.clock.runFor(10_500);
      await expect(owner.locator(".need-count")).toHaveText("2 need you");
    });
    expect(streams).toBe(0);
  });

  test("no CSP violations, and axe is clean in light and dark while live", async ({ owner, seed }) => {
    await seed.card("Approve the importer", "Tested");
    const problems: string[] = [];
    owner.on("console", (m) => { if (/content security policy|refused to connect/i.test(m.text())) problems.push(m.text()); });
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    await owner.waitForTimeout(3_000); // a heartbeat or two
    expect(problems).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
  });
});

test.describe("Announcements and the failure note", () => {
  const announced = (page: import("@playwright/test").Page) =>
    page.evaluate(() => (window as unknown as { __said: string[] }).__said);
  async function watchAnnouncer(page: import("@playwright/test").Page) {
    await page.evaluate(() => {
      const w = window as unknown as { __said: string[] };
      w.__said = [];
      const el = document.querySelector('[data-testid="live-announcer"]')!;
      new MutationObserver(() => { const t = el.textContent ?? ""; if (t) w.__said.push(t); }).observe(el, { subtree: true, childList: true, characterData: true });
    });
  }

  test("a card that newly needs the owner is announced once, by name; the announcer is not a status role", async ({ owner, seed }) => {
    const id = await seed.card("Import database", "Ready for Design");
    await seed.card("Already waiting", "Tested");
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    await expect(owner.locator(".need-count")).toHaveText("1 needs you");
    await watchAnnouncer(owner);
    const announcer = owner.getByTestId("live-announcer");
    expect(await announcer.getAttribute("role")).toBeNull();
    expect(await announcer.getAttribute("aria-live")).toBe("polite");
    expect(await announced(owner)).toEqual([]); // first load: silent

    await seed.moveCard(id, "Tested");
    await expect(announcer).toHaveText(`1 more card needs you: #${id} Import database.`, { timeout: 8_000 });
    await owner.waitForTimeout(1_000);
    expect(await announced(owner)).toEqual([`1 more card needs you: #${id} Import database.`]);
  });

  test("two arrivals inside the merge window are one message", async ({ owner, seed }) => {
    const a = await seed.card("One", "Ready for Design");
    const b = await seed.card("Two", "Ready for Design");
    await seed.card("Three", "Ready for Design");
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    await watchAnnouncer(owner);
    await seed.moveCard(a, "Tested");
    await seed.moveCard(b, "Tested");
    await expect(owner.getByTestId("live-announcer")).not.toHaveText("", { timeout: 8_000 });
    await owner.waitForTimeout(1_000);
    expect(await announced(owner)).toEqual(["2 more cards need you."]);
  });

  test("the owner's own move, a lease renewal and a reorder are silent; a later real arrival is the only message", async ({ owner, seed }) => {
    const mine = await seed.card("Moved by me", "Ready for Design");
    const working = await seed.card("Being designed", "Ready for Design");
    const low = await seed.card("Low priority", "Tested", { priority: "P3" });
    const high = await seed.card("High priority", "Tested", { priority: "P1" });
    const arrival = await seed.card("Real arrival", "Ready for Design");
    await seed.claim(working, { minutesAgo: 0 });
    await owner.goto(projectUrl(seed, mine));
    await waitLive(owner);
    await watchAnnouncer(owner);

    // The owner moves the card into a "you" column from its own page.
    await owner.locator("details.details > summary").click();
    await owner.getByLabel("Move to column").selectOption("Tested");
    await owner.getByRole("button", { name: "Move", exact: true }).click();
    await expect(owner.locator(".receipt")).toBeVisible();
    // A renewal and a reorder (the list changes, the ids that need the owner do not).
    await seed.renew(working);
    await seed.setPriority(low, "P0");
    await seed.setPriority(high, "P2");
    await owner.waitForTimeout(3_500);
    expect(await announced(owner)).toEqual([]);

    // Positive control: a card arriving from elsewhere is announced.
    await seed.moveCard(arrival, "Tested");
    await expect(owner.getByTestId("live-announcer")).toHaveText(`1 more card needs you: #${arrival} Real arrival.`, { timeout: 8_000 });
    expect(await announced(owner)).toEqual([`1 more card needs you: #${arrival} Real arrival.`]);
  });

  test("a failed list read shows 'Can't reach the board. Retrying…' and clears on the next success", async ({ owner, seed }) => {
    const id = await seed.card("Moves later", "Ready for Design");
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    const note = owner.getByTestId("list-retry");
    await expect(note).toBeHidden();

    await owner.route(LIST, (route) => (route.request().method() === "GET" ? route.fulfill({ status: 500, body: "boom" }) : route.fallback()));
    await seed.moveCard(id, "Designed");
    await expect(note).toHaveText("Can't reach the board. Retrying…", { timeout: 5_000 });
    expect(await note.getAttribute("aria-live")).toBe("polite");
    await expect(owner.locator(".banner.error")).toHaveCount(0); // not a permanent banner

    await owner.unroute(LIST);
    await seed.card("Another", "Ready for Design"); // a list change: the next read works
    await expect(note).toBeHidden({ timeout: 5_000 });
    await expect(owner.locator(".lane-you .decision", { hasText: "Moves later" })).toBeVisible();
  });

  test("not live for 30 s: the top bar says so, quietly", async ({ owner, seed }) => {
    await seed.card("First", "Tested");
    await killLive(owner);
    await owner.clock.install();
    await owner.goto(projectUrl(seed));
    const note = owner.getByTestId("live-offline");
    await expect(note).toHaveCount(0);
    await owner.clock.runFor(31_000);
    await expect(note).toHaveText("Live updates off · checking every 10 s");
    expect(await note.evaluate((el) => !!el.closest("[aria-live], [role=status], [role=alert]"))).toBe(false);
  });
});
