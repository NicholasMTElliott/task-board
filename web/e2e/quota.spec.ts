import type { Page } from "@playwright/test";
import { test, expect, fullUrl, projectUrl, type Seed } from "./fixtures";
import { axeBoth, settled, tapTargets, waitLive, zoomText } from "./ux";

// P4-3: a card waiting for a provider's quota. The server decides who waits (QuotaGate, tested in the API tests); these specs
// cover what the owner sees: why the card waits and until when, what they can do, and that the page follows the quota live.
// The "ask" decision needs a workflow with a fallback, which the shipped one has none of, so those specs answer the card
// requests with a wait the server would send (the decision endpoint itself is covered by the API tests).

const waiting = (seed: Seed) => seed.card("Design the greeter", "Ready for Design");

// A time today reads "00:06"; one on another day adds the date ("Sun 13 Dec, 00:06"). Seeded resets are an hour or so
// ahead, so near midnight they land tomorrow: accept both.
const AT = String.raw`(?:[A-Z][a-z]{2} \d{1,2} [A-Z][a-z]{2}, )?\d\d:\d\d`;

test.describe("A card waiting for quota", () => {
  test("says why and until when on Home, the Agents pane and its own page, and offers only what makes sense", async ({ owner, seed }) => {
    const id = await waiting(seed);
    const open = await seed.card("Greeter design", "Designed");
    await seed.section(open, "design", "Print a greeting.");
    await seed.quotaOut({ resetsInMinutes: 90 });

    await owner.goto(projectUrl(seed));
    const tile = owner.locator("a.row", { hasText: "Design the greeter" });
    await expect(tile.locator(".tag")).toHaveText(new RegExp(`Waiting for Claude quota · resets ${AT}`));
    await expect(tile.locator(".tag")).toHaveClass(/tag-queued/);

    // The split's Agents pane names the quota, not "queued".
    await owner.goto(projectUrl(seed, open));
    await expect(owner.getByTestId("inbox-pane").getByText("design waiting for Claude quota")).toBeVisible();

    // The card: status, no Wait button (nothing to choose), Try now.
    await owner.goto(projectUrl(seed, id));
    const status = owner.locator(".quota-status");
    await expect(status).toHaveText(new RegExp(String.raw`Claude quota is out until ${AT}\. Other cards keep running\.`));
    await expect(owner.getByRole("button", { name: "Wait", exact: true })).toHaveCount(0);
    await expect(owner.getByRole("button", { name: /^Use .* for this run$/ })).toHaveCount(0);
    await expect(owner.getByRole("button", { name: "Try now" })).toBeVisible();
    await expect(owner.locator(".ticket-head .tag")).toHaveText(/Waiting for Claude quota/);
    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/p4-3-wait-card.png", fullPage: true });
  });

  test("an unknown reset says so; a reset on another day names the day", async ({ owner, seed }) => {
    const id = await waiting(seed);
    await seed.quotaOut({ resetsInMinutes: null });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".quota-status")).toHaveText(new RegExp(String.raw`Claude quota is out, reset time unknown \(trying again at ${AT}\)\.`));
    await expect(owner.locator(".ticket-head .tag")).toHaveText(/reset time unknown, trying again at/);

    await seed.quotaOut({ resetsInMinutes: 30 * 60, limitType: "seven_day" });
    await owner.reload();
    // Not today: "Mon 14 Dec, 09:00" in the owner's local time.
    await expect(owner.locator(".quota-status")).toHaveText(/Claude quota is out until [A-Z][a-z]{2} \d{1,2} [A-Z][a-z]{2}, \d\d:\d\d\./);
    await expect(owner.locator(".ticket-head .tag")).toHaveText(/resets [A-Z][a-z]{2} \d{1,2} [A-Z][a-z]{2}, \d\d:\d\d/);
  });

  test("Try now lets one run go: the card stops waiting", async ({ owner, seed }) => {
    const id = await waiting(seed);
    await seed.quotaOut({ resetsInMinutes: 90 });
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Try now" }).click();
    await expect(owner.getByText("Asked to try Claude again now.").first()).toBeVisible();
    // The account is probe-open: the next run is the probe, so the card is plainly queued again.
    await expect(owner.locator(".ticket-head .tag")).toHaveText("Queued for an agent");
    await expect(owner.locator(".quota-status")).toHaveCount(0);
  });

  test("follows the quota live: it appears and clears without a reload", async ({ owner, seed }) => {
    await waiting(seed);
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    const tag = owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag");
    await expect(tag).toHaveText("Queued for an agent");
    await seed.quotaOut({ resetsInMinutes: 60 });
    await expect(tag).toHaveText(/Waiting for Claude quota/, { timeout: 6_000 });
    await seed.quotaBack();
    await expect(tag).toHaveText("Queued for an agent", { timeout: 6_000 });
  });

  test("a probe another run holds keeps the card waiting; a free probe does not", async ({ owner, seed }) => {
    const id = await waiting(seed);
    await seed.quotaOut({ probeOpen: true });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket-head .tag")).toHaveText("Queued for an agent"); // the primary is the probe
    await seed.quotaOut({ probeOpen: true, slotTaken: true });
    await owner.reload();
    await expect(owner.locator(".ticket-head .tag")).toHaveText(/Waiting for Claude quota/);
  });
});

// ── The question (policy ask): answered by a stand-in for the server's card responses ──

type Mock = { decided: "wait" | "substitute" | null; posts: { choice: string; episode: string }[] };
const EPISODE = "2026-12-12T10:00:00.0000000Z";

function waitFor(decided: Mock["decided"]) {
  const reset = new Date(Date.now() + 2 * 3600_000).toISOString();
  return {
    reason: "quota", family: "claude", provider: "Claude", resetsAt: reset, nextTryAt: reset, limitType: "five_hour", policy: "ask",
    needsOwner: decided === null, canSubstitute: true, substituteProvider: "Codex", decided, episode: EPISODE,
  };
}

/** Makes card `id` ask the owner, the way the server does for a role with `onQuotaOut: ask` and a Codex fallback. */
async function askAboutQuota(page: Page, id: string): Promise<Mock> {
  const mock: Mock = { decided: null, posts: [] };
  await page.route(/\/api\/projects\/[^/]+\/cards$/, async (route) => {
    if (route.request().method() !== "GET") return route.continue();
    const res = await route.fetch();
    if (!res.ok()) return route.fulfill({ response: res });
    const cards = await res.json();
    for (const c of cards) if (c.id === id) c.wait = waitFor(mock.decided);
    await route.fulfill({ response: res, json: cards });
  });
  await page.route(new RegExp(`/api/projects/[^/]+/cards/${id}$`), async (route) => {
    if (route.request().method() !== "GET") return route.continue();
    const res = await route.fetch();
    if (!res.ok()) return route.fulfill({ response: res });
    const detail = await res.json();
    detail.card.wait = waitFor(mock.decided);
    await route.fulfill({ response: res, json: detail });
  });
  await page.route(new RegExp(`/api/projects/[^/]+/cards/${id}/quota-decision$`), async (route) => {
    const body = route.request().postDataJSON() as { choice: string; episode: string };
    mock.posts.push(body);
    if (body.choice === "wait" || body.choice === "substitute") mock.decided = body.choice;
    await route.fulfill({ status: 204 });
  });
  return mock;
}

test.describe("A card that asks about quota", () => {
  test("is in Needs you with the question; Wait and Use Codex send the decision for this episode", async ({ owner, seed }) => {
    const id = await seed.card("Design the greeter", "Ready for Design", { priority: "P1" });
    const mock = await askAboutQuota(owner, id);

    await owner.goto(projectUrl(seed));
    const tile = owner.locator("a.decision", { hasText: "Design the greeter" });
    await expect(tile.locator(".decision-ask")).toHaveText(new RegExp(String.raw`Claude quota is out until ${AT}\. Wait, or run this step on Codex\?`));

    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket-focus")).toBeVisible(); // a decision card: the split on a wide screen
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText(new RegExp(String.raw`Claude quota is out until ${AT}\. Wait, or run this step on Codex\?`));
    await expect(decide.getByRole("button", { name: "Use Codex for this run" })).toBeVisible();
    // Focus (phone and split) keeps Try now one tap away, under More.
    await expect(decide.getByRole("button", { name: "Try now" })).toBeHidden();
    await expect(decide.getByText("More", { exact: true })).toBeVisible();
    expect(await axeBoth(owner)).toEqual([]);

    // Keyboard: Wait has focus and Enter sends it.
    const wait = decide.getByRole("button", { name: "Wait", exact: true });
    await wait.focus();
    await owner.keyboard.press("Enter");
    await expect(owner.getByText("Waiting for Claude quota. Other cards keep running.")).toBeVisible();
    expect(mock.posts).toEqual([{ choice: "wait", episode: EPISODE }]);
    await settled(owner);
    // Asked once: the card now waits quietly, and can still be moved to the alternative.
    await owner.goto(projectUrl(seed));
    await expect(owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag")).toHaveText(/Waiting for Claude quota/);

    await owner.goto(fullUrl(seed, id));
    await owner.getByRole("button", { name: "Use Codex for this run" }).click();
    expect(mock.posts.at(-1)).toEqual({ choice: "substitute", episode: EPISODE });
    await expect(owner.getByText(/runs once on Codex when an agent picks it up/)).toBeVisible();
    await owner.goto(projectUrl(seed));
    await expect(owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag")).toHaveText("Will run on Codex");
  });

  test("a refused decision (the quota changed) says so and re-reads", async ({ owner, seed }) => {
    const id = await seed.card("Design the greeter", "Ready for Design");
    await askAboutQuota(owner, id);
    await owner.route(new RegExp(`/api/projects/[^/]+/cards/${id}/quota-decision$`), (route) =>
      route.fulfill({ status: 409, json: { error: "The quota state changed since you opened this card. Its current state is shown now." } }));
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Wait", exact: true }).click();
    await expect(owner.getByRole("alert").first()).toContainText("The quota state changed");
  });

  test("on a phone the question is Focus with Wait and the alternative in the bar, Try now folded @phone-only", async ({ owner, seed }) => {
    const id = await seed.card("Design the greeter", "Ready for Design");
    const mock = await askAboutQuota(owner, id);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toBeVisible();
    const bar = decide.getByRole("group", { name: "Decide" });
    await expect(bar.getByRole("button", { name: "Use Codex for this run" })).toBeVisible();
    await expect(bar.getByRole("button", { name: "Wait", exact: true })).toBeVisible();
    // Try now is one tap away, not in the bar (L2).
    await expect(bar.getByRole("button", { name: "Try now" })).toHaveCount(0);
    await decide.getByText("More", { exact: true }).click();
    await expect(decide.getByRole("button", { name: "Try now" })).toBeVisible();

    expect(await tapTargets(decide)).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await zoomText(owner, 2);
    await expect(bar.getByRole("button", { name: "Wait", exact: true })).toBeVisible();
    await zoomText(owner, 1);
    await owner.screenshot({ path: "test-results/screens/p4-3-ask-phone.png" });

    await bar.getByRole("button", { name: "Wait", exact: true }).click();
    expect(mock.posts).toEqual([{ choice: "wait", episode: EPISODE }]);
  });
});
