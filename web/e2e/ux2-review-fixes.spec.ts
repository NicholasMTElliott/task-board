import type { Page } from "@playwright/test";
import { test, expect, projectUrl, fullUrl, samplePng, Seed } from "./fixtures";
import { axeBoth, killLive } from "./ux";

// Fixes from the whole-branch review of UX2: the unsaved-edit guard across layouts, one send at a time, decisions that
// don't inherit a draft or a revealed bar, receipts on the Full card, section conflict recovery, viewer history,
// inbox scroll, focus, and the evidence policy on a phone.

const DESIGN = "Approach: add a CLI in src/cli.js.\nTests: one per flag.";
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

async function designed(seed: Seed, title = "Greeter CLI") {
  const id = await seed.card(title, "Designed", { body: "Add a greeter." });
  await seed.section(id, "design", DESIGN);
  await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE", runId: "r1" });
  return id;
}

/** Counts requests to `pattern`, holding each for `hold` ms so a second send would overlap the first. */
async function countPosts(page: Page, pattern: string, hold = 600) {
  const seen: string[] = [];
  await page.route(pattern, async (route) => {
    if (route.request().method() === "POST") {
      seen.push(route.request().url());
      await sleep(hold);
    }
    await route.continue();
  });
  return seen;
}

test.describe("Unsaved section edits guard every layout @phone @phone-only", () => {
  test("an edit left on the Full card still blocks approving in Focus, after a reload, and clears on Cancel", async ({ owner, seed }) => {
    const id = await designed(seed);
    const posts = await countPosts(owner, "**/api/projects/*/cards/*/decide", 100);
    await owner.goto(projectUrl(seed, id) + "/full");
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await owner.getByRole("textbox", { name: "Edit Design" }).fill("Unsaved rewrite for the phone.");

    // Back to Focus: the editor unmounts, the draft stays, the decision stays blocked.
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    const approve = owner.getByRole("button", { name: "Approve, plan the steps" });
    await expect(approve).toHaveAttribute("aria-disabled", "true");
    await expect(owner.locator("#dirty-edit-reason")).toContainText("Save or discard your edit to Design first.");
    await approve.focus();
    await owner.keyboard.press("Enter");
    await owner.keyboard.press("Space");
    await owner.waitForTimeout(400);
    expect(posts, "no request while an edit is unsaved").toEqual([]);

    // A reload straight into Focus: the guard is known before the decision shows.
    await owner.reload();
    await expect(owner.getByRole("button", { name: "Approve, plan the steps" })).toHaveAttribute("aria-disabled", "true");
    expect(await axeBoth(owner)).toEqual([]);

    // Go to your edit opens the Full card with the draft restored.
    await owner.locator("#dirty-edit-reason").getByRole("link", { name: "Go to your edit" }).click();
    expect(owner.url()).toMatch(/\/full$/);
    await expect(owner.getByRole("textbox", { name: "Edit Design" })).toHaveValue("Unsaved rewrite for the phone.");
    await owner.getByRole("button", { name: "Cancel" }).click();
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("button", { name: "Approve, plan the steps" })).not.toHaveAttribute("aria-disabled", "true");
  });
});

test.describe("One decision is sent once", () => {
  test("rapid taps and Enter on Approve send one request @phone @phone-only", async ({ owner, seed }) => {
    const id = await designed(seed);
    const posts = await countPosts(owner, "**/api/projects/*/cards/*/decide");
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const approve = owner.getByRole("button", { name: "Approve, plan the steps" });
    await approve.focus();
    await owner.keyboard.press("Enter");
    await owner.keyboard.press("Enter");
    await approve.dispatchEvent("click");
    await expect(owner.getByRole("status")).toContainText("Design approved");
    expect(posts).toHaveLength(1);
    expect(await seed.column(id)).toBe("Ready for Contract");
  });

  test("a send that is still pending can't be sent again from the Full card @phone @phone-only", async ({ owner, seed }) => {
    const id = await designed(seed);
    const posts = await countPosts(owner, "**/api/projects/*/cards/*/decide", 1500);
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await owner.goto(projectUrl(seed, id) + "/full"); // the decision remounts there
    const approve = owner.getByRole("button", { name: "Approve, plan the steps" });
    await expect(approve).toBeVisible();
    await expect(approve).toBeDisabled(); // the lock holds across the remount
    await approve.dispatchEvent("click"); // a click that reaches the handler anyway
    await approve.focus();
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("status")).toContainText("Design approved", { timeout: 10_000 });
    expect(posts, "only the first send went out").toHaveLength(1);
  });

  test("an incomplete Send sends nothing; a complete one, tapped twice, sends once @phone @phone-only", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [
      { header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }] },
      { header: "Naming", question: "Rejects table name?", options: [] },
    ], { returnColumn: "Ready for Design" });
    const posts = await countPosts(owner, "**/api/projects/*/cards/*/questions/answers");
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await owner.getByRole("radio", { name: /Postgres/ }).check();
    await owner.getByRole("button", { name: "Send answers" }).click();
    await expect(owner.getByRole("alert")).toContainText("Answer Naming first.");
    await owner.waitForTimeout(300);
    expect(posts).toEqual([]);
    await owner.locator("fieldset.question").nth(1).getByRole("textbox").fill("rejected_rows");
    await owner.evaluate(() => (document.activeElement as HTMLElement | null)?.blur()); // the bar steps aside while a field has focus
    const send = owner.getByRole("button", { name: "Send answers" });
    await send.dblclick();
    await expect(owner.getByRole("status")).toContainText("Answers sent");
    expect(posts).toHaveLength(1);
  });
});

test.describe("A decision doesn't inherit another's draft", () => {
  test("a note typed for one decision isn't offered to the next one after a poll moves the card", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.goto(fullUrl(seed, id)); // the full card has the note box open
    await owner.reload();
    const note = owner.getByLabel("Note for the agent (optional)");
    await expect(note).toBeVisible();
    await note.fill("Ship it; skip Excel.");
    await seed.event(id, "step", "Code review done.", { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE", runId: "r2" });
    await seed.moveCard(id, "Tested"); // another tab moved it; the next poll shows Approve and merge
    await expect(owner.getByRole("button", { name: "Approve and merge" })).toBeVisible({ timeout: 25_000 });
    await expect(owner.getByLabel("Note for the agent (optional)")).toHaveValue("");
    // The earlier text is offered, and only used when the owner says so.
    await expect(owner.getByText("Use your earlier note")).toBeVisible();
    await owner.getByRole("button", { name: "Use your earlier note" }).click();
    await expect(owner.getByLabel("Note for the agent (optional)")).toHaveValue("Ship it; skip Excel.");
  });

  test("a retry stage chosen for one failure isn't carried to the next one", async ({ owner, seed }) => {
    const id = await seed.card("Sync job fails", "Error");
    await seed.event(id, "run", "The agent crashed.", { state: "Some Retired State", outcome: "error", runId: "r1" });
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const stage = owner.getByLabel("Choose retry stage");
    await stage.selectOption("Steps");
    await expect(stage).toHaveValue("Steps");
    await seed.moveCard(id, "Backlog");
    await seed.moveCard(id, "Error"); // fails again: a new entry into the column
    await seed.event(id, "run", "The agent crashed again.", { state: "Some Retired State", outcome: "error", runId: "r2" });
    await expect(owner.getByText("The agent crashed again.").first()).toBeVisible({ timeout: 25_000 });
    await expect(owner.getByLabel("Choose retry stage")).toHaveValue("");
  });

  test("a send that never answers is given up after 30 s, the card is re-read, and the owner can try again", async ({ owner, seed }) => {
    const id = await designed(seed);
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const decide = "**/api/projects/*/cards/*/decide";
    let sent = 0;
    await owner.route(decide, async () => { sent++; /* never answers */ });
    const approve = owner.getByRole("button", { name: "Approve, plan the steps" });
    await approve.click();
    await expect.poll(() => sent).toBe(1);
    await expect(approve).toBeDisabled(); // locked while it is pending
    await owner.clock.runFor(31_000);
    await expect(owner.getByText("Couldn't confirm your decision. Check the card below before trying again.")).toBeVisible();
    await owner.unroute(decide);
    await expect(approve).toBeEnabled(); // after the re-read
    await approve.click();
    await expect(owner.getByRole("status")).toContainText("Design approved");
  });
});

test.describe("Plan notes and question fields", () => {
  test("a note typed for one plan isn't carried to a replaced plan, but can be reused on purpose", async ({ owner, seed }) => {
    const id = await seed.card("Plan card", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Add greet function", check: "dotnet test" }]);
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("button", { name: "Request changes" }).click();
    await decide.getByLabel("What to change (needed to send it back)").fill("Split step 1 in two.");
    await decide.getByRole("button", { name: "Cancel" }).click();
    // The plan changes (another step id joins it): the note was for the old plan, so the field starts fresh and offers it.
    await seed.steps(id, [{ title: "Show greeting on home", check: "dotnet test" }], 1);
    await expect(decide.getByText("Use your earlier note")).toBeVisible({ timeout: 25_000 });
    await expect(decide.getByLabel("What to change (needed to send it back)")).toHaveCount(0);
    await decide.getByRole("button", { name: "Use your earlier note" }).click();
    await expect(decide.getByLabel("What to change (needed to send it back)")).toHaveValue("Split step 1 in two.");
  });

  test("question fields stay mounted when the batch gains a question (caret and focus survive)", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [
      { header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }] },
      { header: "Naming", question: "Rejects table name?", options: [] },
    ], { returnColumn: "Ready for Design" });
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const naming = owner.locator("fieldset.question", { has: owner.locator(".q-header", { hasText: "Naming" }) }).getByRole("textbox");
    await naming.fill("rejec");
    await owner.evaluate(() => { (document.querySelector("fieldset.question textarea, fieldset.question input[type=text]") as HTMLElement | null)?.setAttribute("data-mark", "same"); });
    await naming.focus();
    await seed.question(id, [{ header: "Formats", question: "Which formats?", options: [{ label: "CSV" }] }], { returnColumn: "Ready for Design" });
    await expect(owner.locator("fieldset.question")).toHaveCount(3, { timeout: 25_000 });
    await expect(naming).toBeFocused();
    await expect(naming).toHaveValue("rejec");
    await expect(owner.locator("[data-mark=same]")).toHaveCount(1);
  });
});

test.describe("The receipt and the Full card @phone @phone-only", () => {
  test("a card that needs you again shows no live bar under its receipt on the Full card, and no 'no longer needs you' after your own decision", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Review Questions");
    await seed.event(id, "step_loop", "Code review keeps finding problems.", { step: "halt", state: "Ready for Code Review", outcome: "NEEDS_INFO", runId: "r9" });
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await owner.getByRole("button", { name: "Accept as is" }).click();
    await expect(owner.getByRole("status")).toContainText("Accepted as is");
    await expect(owner.getByText(/no longer needs you/i)).toHaveCount(0);

    await owner.getByRole("link", { name: "Details" }).click();
    await expect(owner.getByText("This card needs you again: Approve and merge?")).toBeVisible();
    await expect(owner.getByRole("button", { name: "Approve and merge" })).toHaveCount(0);
    await owner.getByRole("button", { name: "Continue" }).click();
    await expect(owner.getByRole("button", { name: "Approve and merge" })).toBeVisible();
    await expect(owner.getByText(/no longer needs you/i)).toHaveCount(0);
  });
});

test.describe("Section conflict recovery", () => {
  test("the compare opens when the card read works even if the questions read fails", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.goto(fullUrl(seed, id)); // the sections are on the full card
    await owner.reload();
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await owner.getByRole("textbox", { name: "Edit Design" }).fill("My rewrite.");
    await seed.changeSection(id, "design", "Someone else's rewrite.");
    await owner.route("**/api/projects/*/cards/*/questions", (r) => r.fulfill({ status: 500, body: "{}" }));
    await owner.getByRole("button", { name: "Save", exact: true }).click();
    await expect(owner.getByRole("group", { name: "Latest saved" })).toContainText("Someone else's rewrite.");
  });

  test("a failed card read says so and offers Try again; it never resends the stale hash unseen", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.goto(fullUrl(seed, id));
    await owner.reload();
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await owner.getByRole("textbox", { name: "Edit Design" }).fill("My rewrite.");
    await seed.changeSection(id, "design", "Someone else's rewrite.");
    const url = new RegExp(`/api/projects/${seed.project}/cards/${id}$`);
    await owner.route(url, (r) => r.fulfill({ status: 500, body: "{}" }));
    await owner.getByRole("button", { name: "Save", exact: true }).click();
    await expect(owner.locator(".section-edit").getByRole("alert")).toContainText("Couldn't read the latest text to compare.");
    await owner.unroute(url);
    await owner.getByRole("button", { name: "Try again" }).click();
    await expect(owner.getByRole("group", { name: "Latest saved" })).toContainText("Someone else's rewrite.");
  });

  test("a draft that can't be stored says so and a reload doesn't bring back older text", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.addInitScript(() => {
      const set = Storage.prototype.setItem;
      Storage.prototype.setItem = function (k: string, v: string) {
        if (k.startsWith("aiboard:s:") && (window as unknown as { __full?: boolean }).__full) throw new DOMException("full", "QuotaExceededError");
        return set.call(this, k, v);
      };
    });
    await owner.goto(fullUrl(seed, id));
    await owner.reload();
    await owner.getByRole("button", { name: "Edit Design" }).click();
    const box = owner.getByRole("textbox", { name: "Edit Design" });
    await box.fill("First text that fits.");
    await owner.evaluate(() => { (window as unknown as { __full: boolean }).__full = true; });
    await box.fill("Second text that does not fit in storage.");
    await expect(owner.getByText("This edit can't be kept if you reload")).toBeVisible();
    await owner.reload();
    await expect(owner.getByRole("button", { name: "Edit Design" })).toBeVisible(); // the sections have loaded
    await expect(owner.getByText("Your unsaved edit is restored.")).toHaveCount(0);
    await expect(owner.getByRole("textbox", { name: "Edit Design" })).toHaveCount(0);
  });

  test("a draft that storage refused still blocks Focus and comes back on the Full card @phone @phone-only", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.addInitScript(() => {
      const set = Storage.prototype.setItem;
      Storage.prototype.setItem = function (k: string, v: string) {
        if (k.startsWith("aiboard:s:")) throw new DOMException("full", "QuotaExceededError");
        return set.call(this, k, v);
      };
    });
    await owner.goto(projectUrl(seed, id) + "/full");
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await owner.getByRole("textbox", { name: "Edit Design" }).fill("Only in memory.");
    await expect(owner.getByText("This edit can't be kept if you reload")).toBeVisible();
    await owner.goto(projectUrl(seed, id)); // Focus: the editor unmounts, storage has nothing, memory has the text
    await expect(owner.getByRole("button", { name: "Approve, plan the steps" })).toHaveAttribute("aria-disabled", "true");
    await owner.getByRole("link", { name: "Go to your edit" }).click();
    await expect(owner.getByRole("textbox", { name: "Edit Design" })).toHaveValue("Only in memory.");
  });

  test("after a failed comparison read an open compare can't be saved until it is read again", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.goto(fullUrl(seed, id));
    await owner.reload();
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await owner.getByRole("textbox", { name: "Edit Design" }).fill("My rewrite.");
    await seed.changeSection(id, "design", "First other change.");
    await owner.getByRole("button", { name: "Save", exact: true }).click();
    await expect(owner.getByRole("group", { name: "Latest saved" })).toContainText("First other change.");
    await seed.changeSection(id, "design", "Second other change.");
    const url = new RegExp(`/api/projects/${seed.project}/cards/${id}$`);
    await owner.route(url, (r) => r.fulfill({ status: 500, body: "{}" }));
    await owner.getByRole("button", { name: "Save my draft" }).click();
    await expect(owner.locator(".section-edit .error", { hasText: "Couldn't read the latest text to compare." })).toBeVisible();
    await expect(owner.getByRole("button", { name: "Save my draft" })).toBeDisabled();
    await owner.unroute(url);
    await owner.getByRole("button", { name: "Try again" }).click();
    await expect(owner.getByRole("group", { name: "Latest saved" })).toContainText("Second other change.");
    await expect(owner.getByRole("button", { name: "Save my draft" })).toBeEnabled();
  });

  test("a trailing newline alone is not an unsaved edit", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.goto(fullUrl(seed, id));
    await owner.reload();
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await owner.getByRole("textbox", { name: "Edit Design" }).fill(DESIGN + "\n");
    await expect(owner.getByRole("button", { name: "Approve, plan the steps" })).not.toHaveAttribute("aria-disabled", "true");
    await owner.reload();
    await expect(owner.getByRole("textbox", { name: "Edit Design" })).toHaveCount(0);
  });
});

async function stepWithImages(seed: Seed) {
  const id = await seed.card("Greeting feature", "Step Review");
  await seed.contract(id, "approved");
  const [s] = await seed.steps(id, [{ title: "Show greeting on home", criteria: ["shall show the greeting on home"], needsOwner: true, status: "presented", proof: "Screenshot" }]);
  const first = await seed.attempt(s, { status: "rejected", verdict: "Footer.", rejectNote: "Top, not footer.", check: "fail", checkExitCode: 1, checkOutput: "1 failed" });
  await seed.evidence(first, "image", "Greeting in the footer", samplePng(160, 90, [160, 60, 60]), "image/png", 0);
  const second = await seed.attempt(s, { status: "presented", verdict: "Now at the top.", check: "pass", checkExitCode: 0, checkOutput: "ok" });
  await seed.evidence(second, "image", "Greeting at the top", samplePng(), "image/png", 0);
  await seed.evidence(second, "diff", "Code changes in this step", "diff --git a/a b/a\n+x\n", "text/x-diff", 0);
  return id;
}

test.describe("Evidence viewer history and provenance @phone @phone-only", () => {
  test("Back and Forward after Close and after Escape never land on a blank stop", async ({ owner, seed }) => {
    const id = await stepWithImages(seed);
    await owner.goto(projectUrl(seed));
    const home = owner.url();
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const card = owner.url();
    const strip = owner.getByRole("button", { name: /Agent image: Greeting at the top/ });
    const viewer = owner.getByRole("dialog");

    for (const how of ["Escape", "Close"] as const) {
      await strip.click();
      await expect(viewer).toBeVisible();
      if (how === "Escape") await owner.keyboard.press("Escape");
      else await viewer.getByRole("button", { name: "Close" }).click();
      await expect(viewer).toHaveCount(0);
      await expect.poll(() => owner.evaluate(() => !!history.state?.viewer)).toBe(false); // the entry has been stepped back over
      expect(owner.url()).toBe(card);

      await owner.goForward(); // the viewer's own entry: it reopens, it is not a blank page
      await expect(viewer).toBeVisible();
      await expect(viewer).toContainText("Greeting at the top");
      await owner.goBack();
      await expect(viewer).toHaveCount(0);
      expect(owner.url()).toBe(card);
    }
    // One more Back leaves the card, straight to the page before it.
    await owner.goBack();
    expect(owner.url()).toBe(home);
    await owner.goForward();
    await expect(viewer).toHaveCount(0); // a stale viewer entry is stepped over
    expect(owner.url()).toBe(card);
  });

  test("a reload with the viewer open leaves no blank Back stop", async ({ owner, seed }) => {
    const id = await stepWithImages(seed);
    await owner.goto(projectUrl(seed));
    const home = owner.url();
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const card = owner.url();
    await owner.getByRole("button", { name: /Agent image: Greeting at the top/ }).click();
    await expect(owner.getByRole("dialog")).toBeVisible();
    await owner.reload(); // the page comes back on the viewer's entry, with no dialog
    await expect(owner.getByRole("heading", { level: 1 })).toBeVisible();
    await expect(owner.getByRole("dialog")).toHaveCount(0);
    expect(await owner.evaluate(() => !!history.state?.viewer), "the leftover marker is cleared").toBe(false);
    await owner.goBack(); // the card's own entry (the cleared marker is an ordinary entry now)
    await expect.poll(() => owner.url()).toBe(card);
    await expect(owner.getByRole("heading", { level: 1 })).toBeVisible();
    await owner.goBack(); // and then the page before the card, never a blank stop
    await expect.poll(() => owner.url()).toBe(home);
  });

  test("stale viewer markers are stepped over in the direction of travel, so neither Back nor Forward is trapped", async ({ owner, seed }) => {
    const id = await stepWithImages(seed);
    await owner.goto(projectUrl(seed));
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const card = owner.url();
    await owner.getByRole("button", { name: /Agent image: Greeting at the top/ }).click();
    await expect(owner.getByRole("dialog")).toBeVisible();
    // Another page is reached while the viewer's entry is behind: history is [home, card, viewer, other].
    await owner.evaluate((h) => { location.hash = h; }, `#/p/${seed.project}/c/${id}/full`);
    await owner.reload(); // the page forgets its viewer; the viewer's entry stays in history, stale
    const other = owner.url();
    expect(other).toMatch(/\/full$/);
    await owner.goBack(); // lands on the stale marker: stepped over backwards, to the card
    await expect.poll(() => owner.url()).toBe(card);
    await expect(owner.getByRole("dialog")).toHaveCount(0);
    await owner.goForward(); // lands on the stale marker again: stepped over forwards, to the other page
    await expect.poll(() => owner.url()).toBe(other);
    await expect(owner.getByRole("dialog")).toHaveCount(0);
  });

  test("a previous attempt's image says which attempt it is from, with its criterion", async ({ owner, seed }) => {
    const id = await stepWithImages(seed);
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await owner.getByText(/Compare with previous attempt/).click();
    await owner.locator(".compare .evidence-list img").click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer).toContainText("Attempt 1");
    await expect(viewer).not.toContainText("Attempt 2");
    await expect(viewer).toContainText("Greeting in the footer");
    await expect(viewer).toContainText("shall show the greeting on home");
  });

  test("a question's log opens in the viewer with the question's header", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [{
      header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }],
      evidence: [{ kind: "log", caption: "Import log", content: "rows: 12\nrejected: 2\n", contentType: "text/plain" }],
    }], { returnColumn: "Ready for Design" });
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await owner.getByRole("button", { name: /Import log/ }).click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer).toContainText("Question: Database");
    await expect(viewer.locator("pre")).toContainText("rejected: 2");
  });

  test("a question's video opens in the viewer on a phone", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [{
      header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }],
      evidence: [{ kind: "video", caption: "Import run", content: Buffer.from("not a real video"), contentType: "video/mp4" }],
    }], { returnColumn: "Ready for Design" });
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await expect(owner.locator(".question video")).toHaveCount(0); // not inline
    await owner.getByRole("button", { name: /Import run/ }).click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer).toContainText("Question: Database");
    await expect(viewer.locator("video")).toHaveCount(1);
  });

  test("on a phone in landscape a criterion's evidence button opens the viewer too", async ({ owner, seed }) => {
    const id = await stepWithImages(seed);
    await owner.setViewportSize({ width: 844, height: 390 });
    await owner.goto(projectUrl(seed, id) + "/full");
    await owner.reload();
    await owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Show evidence 1" }).first().click();
    await expect(owner.getByRole("dialog")).toBeVisible();
  });
});

test.describe("Focus and notes @phone @phone-only", () => {
  test("Add note focuses the field; Done and Cancel return focus to the note button", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    await owner.getByText("Add note").click();
    await expect(owner.getByLabel("Note for the agent (optional)")).toBeFocused();
    await owner.getByLabel("Note for the agent (optional)").fill("Ship it.");
    await owner.getByRole("button", { name: "Done" }).click();
    await expect(owner.locator("summary", { hasText: "Edit note" })).toBeFocused();
    await owner.locator("summary", { hasText: "Edit note" }).click();
    await owner.getByRole("button", { name: "Cancel" }).click();
    await expect(owner.locator("summary", { hasText: /note/i })).toBeFocused();
  });

  test("the heading is focused after in-app navigation even when the workflow arrives after the card", async ({ owner, seed }) => {
    const id = await designed(seed);
    await owner.route("**/api/workflow", async (route) => { await sleep(1500); await route.continue(); });
    await owner.goto(projectUrl(seed));
    await owner.evaluate((h) => { location.hash = h; }, `#/p/${seed.project}/c/${id}`);
    await expect(owner.locator("h1").first()).toBeFocused({ timeout: 10_000 });
  });

  test("Retry says why it is off, and the status it points to is on the page", async ({ owner, seed }) => {
    const id = await seed.card("Sync job fails", "Error");
    await seed.event(id, "run", "The agent crashed.", { state: "Some Retired State", outcome: "error", runId: "r1" });
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const retry = owner.getByRole("button", { name: "Retry", exact: true });
    await expect(retry).toHaveAttribute("aria-disabled", "true");
    const target = await retry.getAttribute("aria-describedby");
    expect(target).toBeTruthy();
    await expect(owner.locator(`[id="${target}"]`)).toContainText("Choose a stage to retry from first.");
  });

  test("at 200% text a short blocker that wraps past six lines still offers Show all", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Step Review");
    await seed.contract(id, "approved");
    const [s] = await seed.steps(id, [{ title: "Show greeting on home", criteria: ["shall show it"], needsOwner: true, status: "presented", proof: "Screenshot" }]);
    const text = "The rejected rows wording needs your decision before this ships to everyone, since the design says one thing and the code another. ".repeat(2).trim();
    expect(text.length).toBeLessThan(300);
    await seed.attempt(s, { status: "presented", verdict: "Done.", callouts: [{ level: "BLOCKER", text }], check: "pass", checkExitCode: 0, checkOutput: "ok" });
    await owner.addInitScript(() => document.addEventListener("DOMContentLoaded", () => { document.documentElement.style.fontSize = "200%"; }));
    await owner.goto(projectUrl(seed, id));
    await owner.reload();
    const callout = owner.locator(".callout-blocker");
    await expect(callout).toBeVisible();
    await expect(callout.getByRole("button", { name: "Show all" })).toBeVisible();
    await callout.getByRole("button", { name: "Show all" }).click();
    await expect(callout.locator(".clamp-6")).toHaveCount(0);
  });
});

test.describe("The inbox keeps its place @phone @phone-only", () => {
  test("Back restores the scroll position with the backlog list still open", async ({ owner, seed }) => {
    for (let i = 1; i <= 14; i++) await seed.card(`Backlog idea ${i}: something someday`, "Backlog");
    await owner.goto(projectUrl(seed));
    await owner.reload();
    await owner.locator(".backlog-more > summary").click();
    await owner.evaluate(() => scrollTo(0, document.documentElement.scrollHeight));
    const row = owner.locator(".backlog-more .row").nth(9);
    await row.scrollIntoViewIfNeeded();
    const before = await owner.evaluate(() => Math.round(scrollY));
    expect(before).toBeGreaterThan(300);
    await row.click();
    await expect(owner.locator("h1").first()).toContainText("Backlog idea");
    await owner.goBack();
    await expect(owner.locator(".backlog-more")).toHaveAttribute("open", "");
    await expect.poll(() => owner.evaluate(() => Math.round(scrollY))).toBeGreaterThanOrEqual(before - 3);
    expect(Math.abs((await owner.evaluate(() => Math.round(scrollY))) - before), "restored to the same place, not further").toBeLessThanOrEqual(3);
  });

  test("a late answer for another project can't undo the restore after A, B, Back", async ({ owner, seed }) => {
    const other = await Seed.open(); // a second project in the same database
    try {
      for (let i = 1; i <= 14; i++) await seed.card(`Backlog idea ${i}: something someday`, "Backlog");
      await other.card("Only card of the other project", "Backlog");
      await owner.goto(projectUrl(seed));
      await owner.reload();
      await owner.locator(".backlog-more > summary").click();
      await owner.locator(".backlog-more .row").nth(9).scrollIntoViewIfNeeded();
      const before = await owner.evaluate(() => Math.round(scrollY));
      expect(before).toBeGreaterThan(300);

      // The other project's list answers late.
      let release!: () => void;
      const held = new Promise<void>((r) => { release = r; });
      await owner.route(`**/api/projects/${other.project}/cards`, async (route) => { await held; await route.continue(); });
      await owner.evaluate((h) => { location.hash = h; }, `#/p/${other.project}`);
      await expect(owner.getByText("Loading…")).toBeVisible();
      await owner.goBack();
      await expect(owner.locator(".backlog-more")).toHaveAttribute("open", "");
      await expect.poll(() => owner.evaluate(() => Math.round(scrollY))).toBeGreaterThanOrEqual(before - 3);

      release();
      await owner.waitForTimeout(500); // B's answer arrives now and must be dropped
      await expect(owner.locator(".backlog-more .row")).toHaveCount(14);
      expect(Math.abs((await owner.evaluate(() => Math.round(scrollY))) - before)).toBeLessThanOrEqual(3);
    } finally {
      await other.close();
    }
  });
});
