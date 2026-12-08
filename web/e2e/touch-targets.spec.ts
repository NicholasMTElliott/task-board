import type { Page } from "@playwright/test";
import { test, expect, projectUrl, samplePng, type Seed } from "./fixtures";
import { axeBoth, inFirstViewport, tapTargets, zoomText } from "./ux";

// UX2 slice 2: every control a thumb has to hit is at least 44 px on a phone (48 for the main action), the viewport
// reaches under the notch, and nothing scrolls sideways at 200% text. Runs at 390 (phone-390) and 412 (phone) wide.
// Also checks the helpers in ux.ts against known-good and known-bad pages.
// Chromium cannot emulate safe-area insets (env() = 0): the iOS home indicator and notch are a manual check.

test.describe("Touch targets and safe areas @phone-only", () => {
  test.use({ actionTimeout: 10_000 });

  /** A hash-only goto keeps the old page state, so seeding between screens needs a reload. */
  async function open(page: Page, url: string) {
    await page.goto(url);
    await page.reload();
    await expect(page.locator("h1, .home").first()).toBeVisible();
  }

  async function expectBigEnough(page: Page, what: string) {
    expect(await tapTargets(page), `${what}: controls under 44 px`).toEqual([]);
  }

  async function openAllDetails(page: Page) {
    await page.locator("details").evaluateAll((els) => els.forEach((e) => ((e as HTMLDetailsElement).open = true)));
  }

  /** A step awaiting review: attempt 2 with evidence, a BLOCKER and a server check, plus a queued step and an accepted one. */
  async function stepReview(seed: Seed) {
    const id = await seed.card("Greeting feature with a progress meter and a rejected rows report", "Step Review", { priority: "P1", estimate: 3 });
    await seed.contract(id, "approved");
    const [s1, s2] = await seed.steps(id, [
      { title: "Add the streaming row parser", status: "accepted" },
      { title: "Show the import progress on the home screen", criteria: ["shall show the progress at the top of home", "shall list rejected rows"], needsOwner: true, status: "presented" },
      { title: "Document the import format", status: "queued", check: null },
    ]);
    await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added the parser." });
    const first = await seed.attempt(s2, { status: "rejected", verdict: "Footer.", rejectNote: "Top, not footer.", check: "fail", checkExitCode: 1, checkOutput: "1 failed" });
    await seed.evidence(first, "image", "Progress in the footer", samplePng(160, 90, [160, 60, 60]), "image/png");
    const a = await seed.attempt(s2, {
      status: "presented", verdict: "Progress now shows at the top of home.", ownerNote: "Top, not footer.",
      callouts: [{ level: "BLOCKER", text: "Skipped or Rejected?" }, { level: "NOTE", text: "Font unchanged." }], check: "pass", checkExitCode: 0, checkOutput: "Passed! 31 tests",
    });
    await seed.evidence(a, "image", "Home with the progress at the top", samplePng(320, 180), "image/png", 0);
    await seed.evidence(a, "diff", "Code changes in this step", "diff --git a/x b/x\n+hello\n", "text/x-diff");
    return id;
  }

  test("Home: the top bar, tiles, lane summaries and the New card form", async ({ owner, seed }) => {
    const err = await seed.card("Nightly sync fails after the database upgrade", "Error", { priority: "P0" });
    await seed.event(err, "run", "The agent crashed.", { state: "Ready for Design", outcome: "error", runId: "r1" });
    const q = await seed.card("Import customer records", "Design Questions", { priority: "P1" });
    await seed.question(q, [{ header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }] }], { returnColumn: "Ready for Design" });
    await stepReview(seed);
    await seed.card("Approve the exporter", "Tested", { priority: "P2" });
    await seed.claim(await seed.card("Design the billing reader", "Ready for Design"));
    for (let i = 1; i <= 7; i++) await seed.card(`Backlog idea ${i}`, "Backlog");
    for (const t of ["Ship the greeter", "Fix the date picker"]) await seed.card(t, "Done");

    await open(owner, projectUrl(seed));
    await expect(owner.locator(".decision").first()).toBeVisible();
    await expectBigEnough(owner, "Home, lanes collapsed");
    await owner.locator(".lane-backlog summary").click();
    await owner.locator(".lane-done summary").click();
    await expectBigEnough(owner, "Home, lanes expanded");
    await owner.getByRole("button", { name: "New card" }).click();
    await expect(owner.getByRole("group", { name: "Card type" })).toBeVisible();
    await expectBigEnough(owner, "Home, New card form");
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("Ticket: step review, with its timeline and details opened", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, projectUrl(seed, id));
    await expect(owner.getByRole("region", { name: "Decision" })).toBeVisible();
    await expectBigEnough(owner, "step review");
    await openAllDetails(owner);
    await expectBigEnough(owner, "step review, details open");
    await owner.getByRole("button", { name: "Request changes" }).click();
    await expectBigEnough(owner, "step review, changes composer");
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("Ticket: the receipt after a decision has big targets", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await seed.card("Approve the exporter rewrite", "Tested", { priority: "P1" });
    await open(owner, projectUrl(seed, id));
    await owner.getByRole("button", { name: /^Accept step 2/ }).click();
    await expect(owner.locator(".receipt")).toBeVisible();
    await expect(owner.getByRole("link", { name: /^Review next:/ })).toBeVisible();
    await expectBigEnough(owner, "receipt");
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("Ticket: questions, plan review, design approval, error and backlog", async ({ owner, seed }) => {
    const qc = await seed.card("Import customer records", "Design Questions", { priority: "P1" });
    await seed.question(qc, [
      { header: "Database", question: "Which database should the import use?", context: "Postgres already runs.",
        options: [{ label: "Postgres", description: "Existing.", pros: ["Running"], cons: ["Needs DB"], recommended: true }, { label: "SQLite file" }],
        evidence: [{ kind: "image", caption: "Where imports are stored", content: samplePng(), contentType: "image/png" }] },
      { header: "Formats", question: "Which formats?", multiSelect: true, options: [{ label: "CSV" }, { label: "JSON" }] },
      { header: "Naming", question: "What should the rejects table be called?", options: [] },
    ], { returnColumn: "Ready for Design" });
    await open(owner, projectUrl(seed, qc));
    await expect(owner.locator(".ask")).toBeVisible();
    await owner.getByRole("radio", { name: /Postgres/ }).check();
    await expectBigEnough(owner, "questions");

    const plan = await seed.card("Greeting feature", "Contract Review", { priority: "P2" });
    await seed.contract(plan, "proposed");
    await seed.steps(plan, [{ title: "Add the parser", criteria: ["shall parse"] }, { title: "Document", check: null }]);
    await open(owner, projectUrl(seed, plan));
    await expect(owner.getByRole("button", { name: "Approve plan" })).toBeVisible();
    await expectBigEnough(owner, "plan review");

    const des = await seed.card("Import customer records from the legacy billing exports", "Designed", { priority: "P1" });
    await seed.section(des, "design", "Approach: stream each export through a row parser.");
    await seed.event(des, "step", "Design: stream the export.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE", runId: "r1" });
    const blocker = await seed.card("Import DB schema", "Tested");
    await seed.depend(des, blocker);
    await open(owner, projectUrl(seed, des));
    await expect(owner.locator(".dependency-note")).toBeVisible();
    await expectBigEnough(owner, "design approval in Focus (dependency note, Read design, Add note)");
    await owner.getByText("Add note").click();
    await expectBigEnough(owner, "design approval in Focus, note open");
    // The sections and manual moves live on the Full card.
    await open(owner, projectUrl(seed, des) + "/full");
    await expect(owner.locator(".dependency-note")).toBeVisible();
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await expectBigEnough(owner, "design approval with a dependency note and the section editor");
    await owner.getByRole("button", { name: "Cancel" }).click();
    await owner.locator("details.details > summary").click();
    await expectBigEnough(owner, "design approval, details open (Move to)");

    const failed = await seed.card("Nightly sync fails", "Error", { priority: "P0" });
    await seed.event(failed, "run", "The agent crashed: out of memory.", { state: "Ready for Design", outcome: "error", runId: "r1" });
    await open(owner, projectUrl(seed, failed));
    await expect(owner.locator(".ask")).toBeVisible();
    await expectBigEnough(owner, "error ticket");

    const bl = await seed.card("Someday: dark mode", "Backlog", { body: "Would be nice." });
    await open(owner, projectUrl(seed, bl));
    await expect(owner.locator(".ask")).toBeVisible();
    await expectBigEnough(owner, "backlog ticket");

    const story = await seed.card("Customer import epic", "Waiting for Tasks", { type: "story" });
    for (const [t, c] of [["Parse exports", "Done"], ["Rejects table", "Steps"]] as const) await seed.card(t, c, { parent: story });
    await open(owner, projectUrl(seed, story));
    await expect(owner.getByRole("heading", { name: "Tasks" })).toBeVisible();
    await expectBigEnough(owner, "story with children");
  });

  test("the viewport reaches under the notch and a sticky bar can reserve space", async ({ owner, seed }) => {
    await open(owner, projectUrl(seed));
    const meta = await owner.locator('meta[name="viewport"]').getAttribute("content");
    expect(meta).toContain("viewport-fit=cover");
    expect(meta).toContain("interactive-widget=resizes-content");
    const css = await owner.evaluate(() => ({
      scrollPad: parseFloat(getComputedStyle(document.documentElement).scrollPaddingBottom),
      left: parseFloat(getComputedStyle(document.querySelector(".shell")!).paddingLeft),
      right: parseFloat(getComputedStyle(document.querySelector(".shell")!).paddingRight),
    }));
    expect(css.scrollPad, "scroll-padding-bottom keeps focused fields clear of the bar").toBeGreaterThanOrEqual(12);
    expect(css.left).toBeGreaterThanOrEqual(20); // at least 1.25rem even with no inset
    expect(css.right).toBeGreaterThanOrEqual(20);
  });

  test("at 200% text Home, a step review and the questions do not scroll sideways", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await seed.card("Approve me", "Tested", { priority: "P0" });
    const qc = await seed.card("Import customer records", "Design Questions");
    await seed.question(qc, [{ header: "Database", question: "Which database should the import use for staged rows?", options: [{ label: "Postgres" }, { label: "SQLite file" }] }], { returnColumn: "Ready for Design" });
    for (const url of [projectUrl(seed), projectUrl(seed, id), projectUrl(seed, qc)]) {
      await open(owner, url);
      await zoomText(owner, 2);
      await owner.waitForLoadState("networkidle");
      expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth), `overflow at 200% on ${url}`).toBeLessThanOrEqual(0);
      await expectBigEnough(owner, `200% text on ${url}`);
    }
  });

  test("helpers: inFirstViewport accepts what is on the first screen and rejects what is not", async ({ owner, seed }) => {
    const id = await stepReview(seed);
    await open(owner, projectUrl(seed, id) + "/full"); // the Full card has the comment box far below the first screen
    await inFirstViewport(owner.locator(".need-count"), "need-count"); // the wordmark is not shown on a phone (one-row top bar)
    await expect(inFirstViewport(owner.locator(".comment-box button"), "Post comment")).rejects.toThrow(/Post comment/);
    // Scrolled pages are never "first viewport".
    await owner.locator(".comment-box button").scrollIntoViewIfNeeded();
    await expect(inFirstViewport(owner.locator(".need-count"), "need-count after scrolling")).rejects.toThrow(/at the top/);
  });

  test("helpers: tapTargets reports a small control and ignores a link inside a sentence", async ({ owner, seed }) => {
    await open(owner, projectUrl(seed));
    await owner.evaluate(() => {
      const box = document.createElement("div");
      box.id = "probe";
      const small = document.createElement("button");
      small.textContent = "Tiny";
      small.style.minWidth = "0"; small.style.minHeight = "0"; small.style.width = "20px"; small.style.height = "20px"; small.style.padding = "0";
      const p = document.createElement("p");
      p.append("See ");
      const a = document.createElement("a");
      a.href = "#/x"; a.textContent = "this link"; a.style.display = "inline";
      p.append(a, " for more.");
      box.append(small, p);
      document.querySelector("main")!.append(box);
    });
    const found = await tapTargets(owner.locator("#probe"));
    expect(found.map((f) => f.target)).toEqual([expect.stringContaining("Tiny")]);
    expect(found[0].width).toBeLessThan(44);
  });
});
