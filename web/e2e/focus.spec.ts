import type { Page } from "@playwright/test";
import { test, expect, projectUrl, samplePng, type Seed } from "./fixtures";
import { axeBoth, inFirstViewport, tapTargets, zoomText } from "./ux";

// UX2 slices 3 and 4: on a phone a card that needs a decision opens in Focus (its heading, the proof summary, the
// check and any blocker, and a pinned bar with the actions), and the Full card is one tap away. Runs at 390 and 412 wide.
// Chromium cannot emulate the soft keyboard or safe-area insets: those stay manual checks.

const AGENT = [
  "I reviewed the existing import code in src/import/ and the three related tickets. The current loader reads whole files into memory, which is fine for the sample data but will not survive the 2 GB exports the billing team described.",
  "Approach: stream each export through a row parser, validate against the schema, and write batches of 500 rows inside one transaction per file.",
].join("\n\n");
const LONG_TITLE = "Import customer records from the legacy billing exports, including archived accounts, partial refunds and multi-currency invoices";

async function design(seed: Seed, title = LONG_TITLE) {
  const id = await seed.card(title, "Designed", { priority: "P1", estimate: 5, body: "As the billing team we need to load the legacy exports." });
  await seed.section(id, "design", AGENT);
  await seed.event(id, "step", AGENT, { step: "create_design", state: "Ready for Design", outcome: "COMPLETE", runId: "r1" });
  await seed.event(id, "gate", "Gate passed.", { step: "gate_check", state: "Ready for Design", outcome: "COMPLETE", runId: "r1" });
  return id;
}

async function plan(seed: Seed) {
  const id = await seed.card("Greeting feature with a progress meter and a rejected rows report", "Contract Review", { priority: "P2" });
  await seed.contract(id, "proposed");
  await seed.steps(id, [
    { title: "Add the streaming row parser for legacy exports", criteria: ["shall read a 2 GB file in constant memory"], check: "dotnet test --filter Parser" },
    { title: "Write batches inside one transaction per file", criteria: ["shall roll back a failed file"], check: "dotnet test --filter Batch" },
    { title: "Show the import progress and rejects on home", criteria: ["shall show progress at the top"], needsOwner: true, proof: "Screenshot of home" },
    { title: "Document the import format", criteria: ["shall list every column"], check: null },
  ]);
  return id;
}

/** The heaviest first screen: a long ask, a long verdict, the owner's earlier request, a passed check, a BLOCKER and a CAUTION. */
async function stepReview(seed: Seed, title = "Greeting feature with a progress meter and a rejected rows report") {
  const id = await seed.card(title, "Step Review", { priority: "P1", estimate: 3 });
  await seed.contract(id, "approved");
  const [s1, s2, s3] = await seed.steps(id, [
    { title: "Add the streaming row parser for legacy exports", status: "accepted" },
    { title: "Show the import progress and the rejects count on the home screen", criteria: ["shall show the progress at the top of home", "shall keep the layout usable on phones", "shall list rejected rows with their reason"], needsOwner: true, status: "presented", proof: "Screenshot of home" },
    { title: "Document the import format", status: "queued", check: null },
  ]);
  void s3;
  await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added the parser and 14 tests." });
  const first = await seed.attempt(s2, { status: "rejected", verdict: "Progress shows in the footer.", rejectNote: "Put the progress at the top of the page.", check: "fail", checkExitCode: 1, checkOutput: "1 test failed" });
  await seed.evidence(first, "image", "Progress in the footer", samplePng(160, 90, [160, 60, 60]), "image/png");
  const a2 = await seed.attempt(s2, {
    status: "presented",
    verdict: "Progress now shows at the top of home, with the rejected count beside it. " + AGENT.split("\n\n")[0],
    ownerNote: "Put the progress at the top of the page, not the footer. Also say how many rows were rejected.",
    callouts: [
      { level: "BLOCKER", text: "The rejected-rows wording needs your OK: 'Skipped' or 'Rejected'? I used 'Rejected' but the design says 'Skipped'." },
      { level: "CAUTION", text: "The progress bar flickers once on slow connections." },
      { level: "NOTE", text: "Font size unchanged." },
    ],
    check: "pass", checkExitCode: 0, checkOutput: "Passed! 31 tests",
  });
  await seed.evidence(a2, "image", "Home with the progress at the top", samplePng(320, 180), "image/png", 0);
  await seed.evidence(a2, "diff", "Code changes in this step", "diff --git a/src/greet.ts b/src/greet.ts\n+export const greet = 1;\n", "text/x-diff");
  await seed.evidence(a2, "log", "Server check: dotnet test -> PASS", "Passed! 31 tests", "text/plain");
  return id;
}

async function tested(seed: Seed, title = "Approve the exporter rewrite and the new column mapping") {
  const id = await seed.card(title, "Tested", { priority: "P2", estimate: 3 });
  await seed.event(id, "step", "Code review: the exporter now streams rows and the mapping table is covered by tests. " + AGENT.split("\n\n")[0], { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE", runId: "r5" });
  await seed.event(id, "gate", "Gate passed.", { step: "gate_check", state: "Ready for Code Review", outcome: "COMPLETE", runId: "r5" });
  return id;
}

async function open(page: Page, seed: Seed, id: string, suffix = "") {
  await page.goto(projectUrl(seed, id) + suffix);
  await page.reload();
  await expect(page.locator("h1").first()).toBeVisible();
}

/** Tab through the page: every control that takes focus must be on screen and not covered by the pinned bar. */
async function expectTabStopsClear(page: Page, stops = 25) {
  for (let i = 0; i < stops; i++) {
    await page.keyboard.press("Tab");
    const r = await page.evaluate(() => {
      const el = document.activeElement as HTMLElement | null;
      if (!el || el === document.body) return null;
      const b = el.getBoundingClientRect();
      if (b.width === 0 || b.height === 0) return { name: el.tagName, covered: false };
      const hit = document.elementFromPoint(Math.min(Math.max(b.left + b.width / 2, 0), innerWidth - 1), Math.min(Math.max(b.top + b.height / 2, 0), innerHeight - 1));
      const onScreen = b.top >= -1 && b.bottom <= innerHeight + 1;
      return { name: `${el.tagName} ${(el.textContent ?? "").trim().slice(0, 30)}`, covered: !(hit && (el === hit || el.contains(hit))), onScreen };
    });
    if (r === null) break;
    expect(r.covered, `Tab stop "${r.name}" is covered by something`).toBe(false);
    if ("onScreen" in r) expect(r.onScreen, `Tab stop "${r.name}" is on screen`).toBe(true);
  }
}

test.describe("Focus layout on a phone @phone-only", () => {
  test.use({ actionTimeout: 10_000 });

  test("design approval: question, proof, reading and the bar fit the first screen", async ({ owner, seed }) => {
    const id = await design(seed);
    await open(owner, seed, id);
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    await inFirstViewport(owner.locator(".focus-head h1"), "the title");
    await inFirstViewport(owner.getByRole("heading", { name: "Approve the design?" }), "the question");
    await inFirstViewport(owner.getByRole("button", { name: "Approve, plan the steps" }), "the main action");
    await inFirstViewport(owner.getByRole("button", { name: "Redo design" }), "the other action");
    // The main action is last in the bar, after the secondary one.
    const names = await owner.locator(".decision-bar button").allInnerTexts();
    expect(names).toEqual(["Redo design", "Approve, plan the steps"]);
    // The long result is clamped, the design is one tap away, the full card is linked.
    await expect(owner.getByText("Read full result")).toBeVisible();
    await owner.getByText("Read design").click();
    await expect(owner.locator("details", { hasText: "Read design" }).locator("pre")).toBeVisible();
    await expect(owner.locator("details", { hasText: "Read design" }).locator("pre")).toContainText("Approach: stream each export");
    await expect(owner.getByRole("link", { name: /^Card/ })).toHaveAttribute("href", new RegExp(`/c/${id}/full$`));
    expect(await tapTargets(owner), "controls under 44 px").toEqual([]);
  });

  test("the consequence is said before the main action; a note goes with the move", async ({ owner, seed }) => {
    const id = await tested(seed);
    await open(owner, seed, id);
    await expect(owner.getByText("Approval queues the merge.")).toBeVisible();
    await owner.getByText("Add note").click();
    await owner.getByLabel("Note for the agent (optional)").fill("Ship it on Monday.");
    await owner.getByRole("button", { name: "Done" }).click();
    await expect(owner.getByText("Edit note")).toBeVisible();
    await owner.getByRole("button", { name: "Approve and merge" }).click();
    await expect(owner.getByRole("status")).toContainText("Answer sent. Approved.");
    await expect.poll(() => seed.column(id)).toBe("Approved");
    expect((await seed.comments(id)).map((c) => c.body)).toEqual(["Ship it on Monday."]);
  });

  test("Cancel on the note puts back what was there", async ({ owner, seed }) => {
    const id = await tested(seed);
    await open(owner, seed, id);
    await owner.getByText("Add note").click();
    await owner.getByLabel("Note for the agent (optional)").fill("First thought.");
    await owner.getByRole("button", { name: "Done" }).click();
    await owner.getByText(/Edit note/).click();
    await owner.getByLabel("Note for the agent (optional)").fill("Second thought.");
    await owner.getByRole("button", { name: "Cancel" }).click();
    await owner.getByText(/Edit note/).click();
    await expect(owner.getByLabel("Note for the agent (optional)")).toHaveValue("First thought.");
  });

  test("plan review: the summary, the mode and the bar are on the first screen; the rest is folded", async ({ owner, seed }) => {
    const id = await plan(seed);
    await open(owner, seed, id);
    await inFirstViewport(owner.getByRole("heading", { name: "Approve this plan?" }), "the question");
    await inFirstViewport(owner.getByRole("radio", { name: "Only planned stops" }), "the approval mode");
    await inFirstViewport(owner.getByRole("button", { name: "Approve plan" }), "the main action");
    await expect(owner.getByText("Planned stops (2)")).toBeVisible();
    await expect(owner.getByText("All 4 step titles")).toBeVisible();
    await owner.getByText("All 4 step titles").click();
    await expect(owner.locator("details", { hasText: "All 4 step titles" }).getByText("Document the import format")).toBeVisible();
    expect(await tapTargets(owner), "controls under 44 px").toEqual([]);
    await owner.getByRole("button", { name: "Approve plan" }).click();
    await expect(owner.getByRole("status")).toContainText("Plan approved.");
    await expect.poll(() => seed.column(id)).toBe("Steps");
  });

  test("step review: heading, check, blocker and the main action are on the first screen", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide).toBeVisible();
    await inFirstViewport(owner.locator(".focus-head h1"), "the title");
    await inFirstViewport(decide.getByRole("heading", { name: /^Accept step 2/ }), "the question");
    await inFirstViewport(decide.locator(".check-line"), "the check result");
    await inFirstViewport(decide.locator(".callout-blocker"), "the BLOCKER");
    await inFirstViewport(decide.locator(".callout-caution"), "the CAUTION");
    await inFirstViewport(decide.getByRole("button", { name: "Accept step 2" }), "the main action");
    await inFirstViewport(decide.getByRole("button", { name: "Request changes" }), "Request changes");
    // The note stays folded, the evidence is a strip of big buttons, the criteria are folded.
    await expect(decide.getByText("1 note")).toBeVisible();
    await expect(decide.getByRole("button", { name: /Agent image: Home with the progress at the top/ })).toBeVisible();
    await expect(decide.getByRole("button", { name: /Server diff: 2 files, \+10 −3/ })).toBeVisible();
    await expect(decide.getByText(/3 criteria, 2 without linked evidence/)).toBeVisible();
    expect(await tapTargets(owner), "controls under 44 px").toEqual([]);
  });

  test("keyboard: no control that takes focus is under the bar", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    await expect(owner.locator(".decision-bar")).toBeVisible();
    await expectTabStopsClear(owner, 30);
  });

  test("a strip button opens the evidence viewer with the step position; Escape returns focus to it; the unlinked criteria are named", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    const strip = owner.getByRole("button", { name: /Agent image: Home with the progress at the top/ });
    await strip.click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer).toBeVisible();
    await expect(viewer).toContainText("Step 2 of 3 · Attempt");
    await expect(viewer.locator("img")).toBeVisible();
    await owner.keyboard.press("Escape");
    await expect(viewer).toHaveCount(0);
    await expect(strip).toBeFocused();
    await owner.getByText(/criteri(on|a)/).first().click();
    await expect(owner.locator(".criteria .none").first()).toContainText("No evidence linked");
  });

  test("Request changes quotes the step, keeps the text on Cancel and on View proof, and restores focus", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    await owner.getByRole("button", { name: "Request changes" }).click();
    const note = owner.getByLabel("What to change (needed to send it back)");
    await expect(note).toBeFocused();
    await expect(owner.locator(".composer-quote")).toContainText("Step 2: Show the import progress");
    await expect(owner.locator(".composer-quote")).toContainText("shall keep the layout usable on phones");
    await expect(owner.locator(".decision-bar")).toHaveCount(0); // the bar steps aside while writing
    await note.fill("Say 'Skipped', as the design does.");

    // Cancel: text kept, focus back on Request changes.
    await owner.getByRole("button", { name: "Cancel" }).click();
    await expect(owner.getByRole("button", { name: "Request changes" })).toBeFocused();
    await owner.getByRole("button", { name: "Request changes" }).click();
    await expect(note).toHaveValue("Say 'Skipped', as the design does.");

    // View proof: the field minimises, the text is kept, Continue note brings it back.
    await owner.getByRole("button", { name: "View proof" }).click();
    await expect(owner.getByText("Your note is kept")).toBeVisible();
    await expect(owner.locator(".decision-bar")).toBeVisible();
    await expect(owner.locator(".proof-summary")).toBeFocused();
    await owner.getByRole("button", { name: "Continue note" }).click();
    await expect(note).toBeFocused();
    await expect(note).toHaveValue("Say 'Skipped', as the design does.");

    await owner.getByRole("button", { name: "Send back with changes" }).click();
    await expect(owner.getByRole("status")).toContainText("Sent back.");
    await expect.poll(async () => (await seed.comments(id)).map((c) => c.body).join("\n")).toContain("Say 'Skipped', as the design does.");
  });

  test("a note restored after a reload starts minimised, with the bar still showing", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    await owner.getByRole("button", { name: "Request changes" }).click();
    await owner.getByLabel("What to change (needed to send it back)").fill("Keep this across a reload.");
    await owner.reload();
    await expect(owner.getByText("Your note is kept")).toBeVisible();
    await expect(owner.getByRole("button", { name: "Accept step 2" })).toBeVisible();
    await owner.getByRole("button", { name: "Continue note" }).click();
    await expect(owner.getByLabel("What to change (needed to send it back)")).toHaveValue("Keep this across a reload.");
  });

  test("Request changes without a note says what is missing", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    await owner.getByRole("button", { name: "Request changes" }).click();
    await owner.getByRole("button", { name: "Send back with changes" }).click();
    await expect(owner.getByRole("alert").filter({ hasText: "Say what to change first." })).toBeVisible();
  });

  test("a failed attempt opens its answer field at once with the retry inside it", async ({ owner, seed }) => {
    const id = await seed.card("Add the streaming row parser", "Step Review");
    await seed.contract(id, "approved");
    const [s] = await seed.steps(id, [{ title: "Add the parser", status: "failed" }]);
    await seed.attempt(s, { status: "failed", verdict: "The agent could not decide how to name the table.", check: "none" });
    await open(owner, seed, id);
    await expect(owner.getByLabel("Your answer for the agent")).toBeVisible();
    await expect(owner.getByRole("button", { name: "Retry with this answer" })).toBeVisible();
    await expect(owner.getByRole("button", { name: "Cancel" })).toHaveCount(0);
    await expect(owner.locator(".decision-bar")).toHaveCount(0);
  });

  test("a decision shows a receipt; Review next has focus and Enter opens the next card in Focus", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    const other = await tested(seed, "Approve the exporter rewrite");
    await open(owner, seed, id);
    await owner.getByRole("button", { name: "Accept step 2" }).click();
    const next = owner.getByRole("link", { name: /^Review next:/ });
    await expect(next).toBeVisible();
    await expect(next).toBeFocused();
    await expect(owner.locator(".decision-bar")).toHaveCount(0); // no bar while a receipt shows
    await expect(owner.getByRole("link", { name: "Back to inbox" })).toBeVisible();
    await expect(owner.getByRole("link", { name: "Details" })).toHaveAttribute("href", new RegExp(`/c/${id}/full$`));
    expect(await tapTargets(owner.locator(".receipt")), "receipt controls under 44 px").toEqual([]);
    await owner.keyboard.press("Enter");
    await expect(owner).toHaveURL(new RegExp(`/c/${other}$`));
    await expect(owner.locator(".focus-head h1")).toBeFocused();
    await expect(owner.locator(".focus-head h1")).toContainText("Approve the exporter rewrite");
  });

  test("an empty queue: Back to inbox has focus", async ({ owner, seed }) => {
    const id = await design(seed, "Greeter CLI");
    await open(owner, seed, id);
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.getByText("Nothing else needs you right now.")).toBeVisible();
    await expect(owner.getByRole("link", { name: "Back to inbox" })).toBeFocused();
  });

  test("the Full card is one tap away, shows sections and a way back; Back returns to Focus", async ({ owner, seed }) => {
    const id = await design(seed);
    await open(owner, seed, id);
    await owner.getByRole("link", { name: /^Card/ }).click();
    await expect(owner).toHaveURL(new RegExp(`/c/${id}/full$`));
    await expect(owner.locator("h1")).toBeFocused();
    await expect(owner.getByRole("heading", { name: "Card sections" })).toBeVisible();
    await expect(owner.getByRole("region", { name: "Decision" })).toBeVisible(); // the decision is on the Full card too
    await expect(owner.getByRole("link", { name: "Back to decision" })).toBeVisible();
    await owner.goBack();
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    await expect(owner.locator(".focus-head h1")).toBeFocused();
    // Focus ↔ Full keeps the typed note (same ticket).
    await owner.getByText("Add note").click();
    await owner.getByLabel("Note for the agent (optional)").fill("Keep me.");
    await owner.getByRole("link", { name: /^Card/ }).click();
    await owner.getByRole("link", { name: "Back to decision" }).click();
    await owner.getByText(/Edit note/).click();
    await expect(owner.getByLabel("Note for the agent (optional)")).toHaveValue("Keep me.");
  });

  test("Back from Focus goes to the inbox", async ({ owner, seed }) => {
    const id = await design(seed);
    await owner.goto(projectUrl(seed));
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await owner.getByRole("link", { name: "Inbox", exact: true }).click();
    await expect(owner).toHaveURL(new RegExp(`/#/p/${seed.project}$`));
  });

  test("a card that moves away while open says so and shows no bar", async ({ owner, seed }) => {
    const id = await design(seed);
    await seed.card("Approve the exporter", "Tested");
    await open(owner, seed, id);
    await expect(owner.locator(".decision-bar")).toBeVisible();
    await seed.moveCard(id, "Ready for Design"); // an agent (or another tab) took it
    const notice = owner.getByText(/This card no longer needs you: it's in Ready for Design/);
    await expect(notice).toBeVisible({ timeout: 20_000 });
    await expect(owner.locator(".decision-bar")).toHaveCount(0);
    await expect(owner.getByRole("link", { name: "Full card" })).toBeVisible();
    await expect(owner.getByRole("link", { name: /^Review next:/ })).toBeVisible();
  });

  test("a card that is working when it opens uses the ordinary layout", async ({ owner, seed }) => {
    const id = await design(seed);
    await seed.claim(id);
    await open(owner, seed, id);
    await expect(owner.locator(".working-note")).toBeVisible();
    await expect(owner.locator(".ticket-focus")).toHaveCount(0);
  });

  test("a card that is not a decision (Waiting for Tasks) uses the ordinary layout", async ({ owner, seed }) => {
    const id = await seed.card("Customer import", "Waiting for Tasks", { type: "story" });
    await open(owner, seed, id);
    await expect(owner.locator(".ticket-focus")).toHaveCount(0);
    await expect(owner.getByRole("heading", { name: /Customer import/ })).toBeVisible();
  });

  test("unconfirmed open questions: the actions say why they are off and do nothing", async ({ owner, seed }) => {
    const id = await design(seed);
    let fail = false;
    await owner.route("**/api/projects/*/cards/*/questions", (route) => (fail ? route.fulfill({ status: 500, body: "{}" }) : route.continue()));
    await open(owner, seed, id);
    await expect(owner.locator(".decision-bar")).toBeVisible();
    fail = true;
    await owner.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
    const approve = owner.getByRole("button", { name: "Approve, plan the steps" });
    await expect(owner.getByText("Can't send until this refreshes.").first()).toBeVisible({ timeout: 20_000 });
    await expect(approve).toBeDisabled(); // aria-disabled counts
    await expect(approve).toHaveAttribute("aria-describedby", /.+/);
    // Every activation is intercepted: no decision request may leave the page while the actions are off.
    const sent: string[] = [];
    await owner.route("**/api/projects/*/cards/*/decide", (route) => { sent.push(route.request().method()); return route.continue(); });
    await approve.click({ force: true });
    await approve.focus();
    await owner.keyboard.press("Enter");
    await approve.dispatchEvent("click");
    await owner.evaluate(() => new Promise((r) => setTimeout(r, 300))); // a request would have left by now
    expect(sent).toEqual([]);
    expect(await seed.column(id)).toBe("Designed");
  });

  test("200% text: only Review proof shows until the proof has been seen, then the actions", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await owner.addInitScript(() => document.addEventListener("DOMContentLoaded", () => { document.documentElement.style.fontSize = "200%"; }));
    await open(owner, seed, id);
    const bar = owner.locator(".decision-bar");
    await expect(bar.getByRole("button", { name: "Review proof" })).toBeVisible();
    await expect(owner.getByRole("button", { name: "Accept step 2" })).toHaveCount(0);
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth), "sideways overflow").toBeLessThanOrEqual(0);
    await bar.getByRole("button", { name: "Review proof" }).click();
    await expect(owner.getByRole("button", { name: "Accept step 2" })).toBeFocused();
    await expect(owner.getByRole("button", { name: "Review proof" })).toHaveCount(0);
    // One-way: scrolling back to the top does not hide the actions again.
    await owner.evaluate(() => scrollTo(0, 0));
    await expect(owner.getByRole("button", { name: "Accept step 2" })).toBeVisible();
    await owner.screenshot({ path: "test-results/screens/ux2-review-proof-200.png" });
  });

  test("scrolling the proof summary past the bar reveals the actions at 200% text", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await owner.addInitScript(() => document.addEventListener("DOMContentLoaded", () => { document.documentElement.style.fontSize = "200%"; }));
    await open(owner, seed, id);
    await expect(owner.getByRole("button", { name: "Review proof" })).toBeVisible();
    await owner.evaluate(() => scrollTo(0, document.querySelector(".proof-end")!.getBoundingClientRect().top + scrollY - innerHeight / 2));
    await expect(owner.getByRole("button", { name: "Accept step 2" })).toBeVisible();
  });

  test("landscape: the bar is part of the page and Accept is reachable", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await owner.setViewportSize({ width: 844, height: 390 });
    await open(owner, seed, id);
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    const bar = owner.locator(".decision-bar");
    await expect(bar).toBeVisible();
    await expect(bar).not.toHaveClass(/sticky/);
    const accept = owner.getByRole("button", { name: "Accept step 2" });
    await accept.scrollIntoViewIfNeeded();
    await expect(accept).toBeInViewport();
    await accept.click();
    await expect(owner.getByRole("status")).toContainText("Step 2 accepted.");
  });

  test("the bar is pinned while the page scrolls and keeps the page's last line reachable", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    await owner.getByText(/3 criteria/).click();
    await owner.evaluate(() => scrollTo(0, document.documentElement.scrollHeight));
    const bar = owner.locator(".decision-bar");
    await expect(bar).toHaveClass(/sticky/);
    const r = await bar.evaluate((el) => ({
      bottom: el.getBoundingClientRect().bottom, h: innerHeight, barH: el.getBoundingClientRect().height,
      pad: parseFloat(getComputedStyle(document.documentElement).scrollPaddingBottom),
    }));
    expect(r.bottom).toBeLessThanOrEqual(r.h + 1);
    expect(r.pad, "scroll padding clears the measured bar height").toBeGreaterThanOrEqual(r.barH - 1);
    await expect(owner.getByRole("button", { name: "Accept step 2" })).toBeInViewport();
  });

  test("axe: design, plan and step review, light and dark", async ({ owner, seed }) => {
    const d = await design(seed);
    const p = await plan(seed);
    const s = await stepReview(seed);
    for (const [what, id] of [["design", d], ["plan", p], ["step", s]] as const) {
      await open(owner, seed, id);
      await expect(owner.locator(".decision-bar")).toBeVisible();
      expect(await axeBoth(owner), `axe on the ${what} decision`).toEqual([]);
    }
  });

  test("screenshots: step review first screen, light and dark", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, seed, id);
    await expect(owner.locator(".decision-bar")).toBeVisible();
    for (const scheme of ["light", "dark"] as const) {
      await owner.emulateMedia({ colorScheme: scheme });
      await owner.screenshot({ path: `test-results/screens/ux2-focus-step-${scheme}.png` });
    }
  });

  test("at 200% text nothing scrolls sideways in Focus and the targets stay 44 px", async ({ owner, seed }) => {
    const id = await design(seed);
    await open(owner, seed, id);
    await zoomText(owner, 2);
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
    expect(await tapTargets(owner)).toEqual([]);
  });
});
