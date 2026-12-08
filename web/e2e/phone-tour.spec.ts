import { test, expect, projectUrl, samplePng, type Seed } from "./fixtures";
import type { Page } from "@playwright/test";
import fs from "node:fs";
import path from "node:path";

// Phone tour: one full-page screenshot of every screen and decision state of the web board at phone
// size, light and dark, for an outside UX reviewer. Capture only: nothing here asserts app behaviour
// except "no sideways scroll", which is collected and checked at the end so every screenshot is made.
// Run: npm run test:e2e -- phone-tour.spec.ts --project=phone --project=phone-390
// Output: test-results/screens/{PHONE_TOUR_DIR ?? "phone-tour"}/{project}/ (full page + first-viewport "-fold" shots + INDEX.md).
// Set PHONE_TOUR_DIR=phone-tour-before to keep a baseline next to the current run.

const OUT_ROOT = path.join("test-results", "screens", process.env.PHONE_TOUR_DIR ?? "phone-tour");
let OUT = OUT_ROOT;

/** y (px from the top of the page) of the first element matching each selector, or null when absent. */
type Ys = { ask: number | null; check: number | null; blocker: number | null; primary: number | null };
type Entry = { n: string; slug: string; desc: string; overflow: { light: number; dark: number }; ys: Ys };
const entries: Entry[] = [];
const notes: string[] = [];
let counter = 0;

async function settle(page: Page) {
  await page.waitForFunction(() => [...document.images].every((i) => i.complete));
  await page.evaluate(() => document.fonts.ready);
  await page.waitForTimeout(250);
}

/** Where the things a decision screen is judged on start: the question, the check result, a blocker, the main action. */
async function measure(page: Page): Promise<Ys> {
  return page.evaluate(() => {
    const y = (sel: string) => {
      const el = [...document.querySelectorAll(sel)].find((e) => (e as HTMLElement).getBoundingClientRect().height > 0);
      return el ? Math.round(el.getBoundingClientRect().top + scrollY) : null;
    };
    return {
      ask: y(".ask"), check: y(".check-line"), blocker: y(".callout-blocker, .callout.blocker"),
      primary: y(".decide .actions .primary, .decide button.primary, .receipt .next-link"),
    };
  });
}

/** Screenshots the current page in light and dark (full page and first viewport) and records overflow and key y positions. */
async function shot(page: Page, slug: string, desc: string) {
  await settle(page);
  const n = String(++counter).padStart(2, "0");
  const overflow = { light: 0, dark: 0 };
  await page.evaluate(() => scrollTo(0, 0));
  const ys = await measure(page);
  for (const scheme of ["light", "dark"] as const) {
    await page.emulateMedia({ colorScheme: scheme });
    await page.waitForTimeout(150);
    overflow[scheme] = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
    await page.screenshot({ path: path.join(OUT, `${n}-${slug}-${scheme}.png`), fullPage: true });
    await page.screenshot({ path: path.join(OUT, `${n}-${slug}-${scheme}-fold.png`), fullPage: false });
  }
  await page.emulateMedia({ colorScheme: "light" });
  entries.push({ n, slug, desc, overflow, ys });
}

const LONG_TITLE = "Import customer records from the legacy billing exports, including archived accounts, partial refunds and multi-currency invoices";
const AGENT_TEXT = [
  "I reviewed the existing import code in src/import/ and the three related tickets. The current loader reads whole files into memory, which is fine for the sample data but will not survive the 2 GB exports the billing team described.",
  "Approach: stream each export through a row parser, validate against the schema in schema/customer.json, and write batches of 500 rows inside one transaction per file. Failed rows go to a rejects table with the reason, so nothing is silently dropped.",
  "Risks: currency rounding differs between the two legacy systems (see the comment on line 212 of convert.ts), and archived accounts reuse ids. I propose a migration that adds a source column to keep ids unique.\n\nTests: one per file format, one for the rejects table, and one end-to-end run on the 10 MB fixture.",
].join("\n\n");

const diffText = "diff --git a/src/greet.ts b/src/greet.ts\n+export const greet = (name: string) => `Hello, ${name}!`;\n";

async function openTicket(page: Page, seed: Seed, id: string) {
  await page.goto(projectUrl(seed, id));
  await page.reload(); // a hash-only goto keeps the old page state; seeding changed the data
  await expect(page.locator("h1")).toBeVisible();
}

/** A task mid-plan: step 1 auto-accepted, step 2 on attempt 2 after a change request, step 3 queued. */
async function stageStepReview(seed: Seed, title: string, column = "Step Review") {
  const id = await seed.card(title, column, { priority: "P1", estimate: 3 });
  await seed.contract(id, "approved");
  await seed.section(id, "design", AGENT_TEXT);
  const [s1, s2] = await seed.steps(id, [
    { title: "Add the streaming row parser for legacy exports", status: "accepted" },
    { title: "Show the import progress and the rejects count on the home screen", criteria: ["shall show the progress at the top of home", "shall keep the layout usable on phones", "shall list rejected rows with their reason"], needsOwner: true, status: "presented", proof: "Screenshot of home" },
    { title: "Document the import format", status: "queued", check: null },
  ]);
  const a1 = await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added the parser and 14 tests." });
  await seed.evidence(a1, "diff", "Code changes in this step", diffText, "text/x-diff");
  const first = await seed.attempt(s2, {
    status: "rejected", verdict: "Progress shows in the footer.", rejectNote: "Put the progress at the top of the page, not the footer. Also say how many rows were rejected.",
    check: "fail", checkExitCode: 1, checkOutput: "1 test failed: progress position",
  });
  await seed.evidence(first, "image", "Progress in the footer", samplePng(160, 90, [160, 60, 60]), "image/png");
  const a2 = await seed.attempt(s2, {
    status: "presented",
    verdict: "Progress now shows at the top of home, with the rejected count beside it. " + AGENT_TEXT.split("\n\n")[0],
    ownerNote: "Put the progress at the top of the page, not the footer. Also say how many rows were rejected.",
    callouts: [
      { level: "BLOCKER", text: "The rejected-rows wording needs your OK: 'Skipped' or 'Rejected'? I used 'Rejected' but the design says 'Skipped'." },
      { level: "CAUTION", text: "The progress bar flickers once on slow connections." },
      { level: "NOTE", text: "Font size unchanged." },
    ],
    check: "pass", checkExitCode: 0, checkOutput: "Passed! 31 tests",
  });
  await seed.evidence(a2, "image", "Home with the progress at the top", samplePng(320, 180), "image/png", 0);
  await seed.evidence(a2, "diff", "Code changes in this step", diffText, "text/x-diff");
  await seed.evidence(a2, "log", "Server check: dotnet test -> PASS", "Passed! 31 tests", "text/plain");
  await seed.event(id, "step_loop", "Step 2 presented (attempt 2).", { step: "2" });
  return id;
}

test.describe("Phone tour", () => {
  test.skip(({ isMobile }) => !isMobile, "phone project only");
  test.use({ actionTimeout: 15_000 });

  test("every screen at phone size, light and dark @phone-only", async ({ owner, seed }, info) => {
    test.setTimeout(300_000);
    OUT = path.join(OUT_ROOT, info.project.name);
    entries.length = 0;
    notes.length = 0;
    counter = 0;
    fs.rmSync(OUT, { recursive: true, force: true });
    fs.mkdirSync(OUT, { recursive: true });

    // ---------------------------------------------------------------- Home
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".need-count")).toHaveText("Nothing needs you");
    await shot(owner, "home-empty", "Home of a project with no cards: 'Nothing needs you', empty lanes.");

    // Many cards in every lane.
    const ago = (h: number) => new Date(Date.now() - h * 3600_000);
    const err = await seed.card("Nightly sync job fails with a connection reset after the database upgrade", "Error", { priority: "P0" });
    await seed.event(err, "run", "The agent crashed: out of memory while loading the 2 GB export.", { state: "Ready for Design", outcome: "error", runId: "r1" });
    await seed.waiting(err, ago(30));
    const q = await seed.card(LONG_TITLE, "Design Questions", { priority: "P1", estimate: 5 });
    await seed.question(q, [{ header: "Database", question: "Which database should the import use?", options: [{ label: "Postgres" }, { label: "SQLite file" }] }], { returnColumn: "Ready for Design" });
    await seed.waiting(q, ago(5));
    const sr = await stageStepReview(seed, "Greeting feature with a progress meter and a rejected rows report");
    await seed.waiting(sr, ago(2));
    const tested1 = await seed.card("Approve the exporter rewrite", "Tested", { priority: "P2" });
    await seed.waiting(tested1, ago(26));
    const tested2 = await seed.card("Approve the importer", "Tested");
    await seed.waiting(tested2, ago(0.3));
    const designed = await seed.card("Add a CLI for the greeter", "Designed", { priority: "P3", type: "story" });
    await seed.section(designed, "design", "Approach: add a CLI in src/cli.js.");
    await seed.waiting(designed, ago(70));
    const w1 = await seed.card("Design the billing export reader", "Ready for Design", { priority: "P1" });
    await seed.claim(w1);
    const w2 = await seed.card("Implement the reject table migration with an unusually long descriptive title", "Steps", { priority: "P2" });
    await seed.claim(w2, { by: "Marlowe on HOST" });
    for (const t of ["Review the audit log format", "Estimate the reporting epic", "Design the retry policy for webhooks"]) await seed.card(t, "Ready for Design");
    for (let i = 1; i <= 8; i++) await seed.card(i === 1 ? LONG_TITLE : `Backlog idea ${i}: something someday`, "Backlog", i === 1 ? { priority: "P1" } : {});
    for (const t of ["Ship the greeter", "Fix the date picker", "Rename the config keys", "Remove the old exporter"]) await seed.card(t, "Done");
    await owner.goto(projectUrl(seed));
    await owner.reload();
    await expect(owner.locator(".decision").first()).toBeVisible();
    await shot(owner, "home-lanes-collapsed", "Home with cards in every lane: Waiting on you (error, question, step review, approvals), In progress (working + queued), Backlog collapsed (8), Done collapsed (4).");

    await owner.locator(".lane-backlog summary").click();
    await shot(owner, "home-backlog-expanded", "Home with the Backlog list expanded (8 cards, one with a very long title and priority).");
    await owner.locator(".lane-done summary").click();
    await shot(owner, "home-done-expanded", "Home with Backlog and Done both expanded.");

    // New card page (+ Card in the top bar opens it on its own screen)
    await owner.locator(".add-card").click();
    await expect(owner.getByRole("heading", { level: 1, name: "New card" })).toBeFocused();
    await expect(owner.getByRole("group", { name: "Card type" })).toBeVisible();
    await shot(owner, "new-card-page", "The New card page (+ Card in the top bar): card type radios, title, description, Add to backlog and Cancel.");
    await owner.getByLabel("Title").fill(LONG_TITLE);
    await shot(owner, "new-card-page-filled", "New card page with a long title typed in.");
    await owner.getByRole("button", { name: "Cancel" }).click();

    // ---------------------------------------------------------------- Tickets
    await seed.reset();

    // Design approval (Designed)
    const des = await seed.card(LONG_TITLE, "Designed", { priority: "P1", estimate: 5, body: "As the billing team we need to load the legacy exports into the new database.\n\nAcceptance: every row is imported or listed with a reason." });
    await seed.section(des, "review_related_tickets", "Related: #12 (export format), #31 (currency rounding). No conflicts.");
    await seed.section(des, "design", AGENT_TEXT);
    await seed.event(des, "step", AGENT_TEXT, { step: "create_design", state: "Ready for Design", outcome: "COMPLETE", runId: "r1" });
    await seed.event(des, "gate", "Gate passed.", { step: "gate_check", state: "Ready for Design", outcome: "COMPLETE", runId: "r1" });
    await seed.waiting(des, ago(4));
    await openTicket(owner, seed, des);
    await shot(owner, "ticket-design-approval", "Ticket in Designed (Focus on a phone): the question, a three-line result, Read design, and the pinned bar.");

    // The Full card has the sections, history and details; Focus has none of them.
    await owner.goto(projectUrl(seed, des) + "/full");
    await expect(owner.locator("h1")).toBeVisible();
    await shot(owner, "ticket-design-full-card", "The same card as the Full card: card sections above the decision, then the decision, history and details.");

    // Sections: all expanded, then editor open
    await owner.locator("details.section").evaluateAll((els) => els.forEach((e) => ((e as HTMLDetailsElement).open = true)));
    await shot(owner, "ticket-sections-expanded", "Same ticket with every Card section expanded (design, related tickets).");
    await owner.getByRole("button", { name: "Edit Design" }).click();
    await expect(owner.getByRole("textbox", { name: "Edit Design" })).toBeVisible();
    await shot(owner, "ticket-section-editor", "Section editor open on the Design section (textarea, Save, Cancel).");

    // Unsaved edit blocks the decision on the Full card
    await owner.getByRole("textbox", { name: "Edit Design" }).fill(AGENT_TEXT.split("\n\n")[0] + "\n\nMy rewrite: keep the first version to CSV only.");
    await expect(owner.locator("#dirty-edit-reason")).toBeVisible();
    await shot(owner, "ticket-unsaved-edit-blocks", "Full card with an unsaved edit to Design: the decision buttons are disabled with the reason, and Go to your edit.");

    // Section conflict: the section changed while the owner was editing
    await seed.changeSection(des, "design", AGENT_TEXT + "\n\nAdded by someone else: also read the rejects table first.");
    await owner.getByRole("button", { name: "Save", exact: true }).click();
    await expect(owner.getByRole("group", { name: "Latest saved" })).toBeVisible();
    await shot(owner, "ticket-section-conflict", "Section conflict: the latest saved text (changed passages marked Added / Removed) above the owner's draft, Save my draft / Discard my draft.");
    await owner.getByRole("button", { name: "Discard my draft" }).click();

    // History expanded
    await seed.comment(des, "Please keep the first version small. Skip Excel for now.");
    await seed.event(des, "cache_hit", "**Step: estimate_ticket** - cache hit\n\nSkipped: inputs unchanged since run `r0`. Prior result reused.", { step: "estimate_ticket", state: "Ready for Design", outcome: "COMPLETE", runId: "r2" });
    await owner.goto(projectUrl(seed, des) + "/full");
    await owner.reload();
    await expect(owner.locator("h1")).toBeVisible();
    await owner.locator("details.history-wrap").evaluate((e) => ((e as HTMLDetailsElement).open = true));
    await owner.locator(".history details").evaluateAll((els) => els.forEach((e) => ((e as HTMLDetailsElement).open = true)));
    await shot(owner, "ticket-history-expanded", "'What happened' history expanded with a long agent entry opened, a person's comment, a gate check and a reused-result entry.");

    // Details (manual moves)
    await owner.locator("details.details > summary").click().catch(() => notes.push("Ticket 'Details: description and manual moves' could not be opened."));
    await shot(owner, "ticket-details-open", "Ticket with 'Details: description and manual moves' opened (description, move buttons).");

    // Story with children
    await seed.reset();
    const story = await seed.card("Customer import epic with a long story title that needs wrapping on a phone", "Waiting for Tasks", { type: "story", priority: "P2", estimate: 13 });
    for (const [t, c] of [["Parse legacy exports", "Done"], ["Rejects table", "Steps"], ["Progress screen", "Ready for Design"], ["Docs for the import", "Backlog"]] as const) await seed.card(t, c, { parent: story, estimate: 3 });
    await openTicket(owner, seed, story);
    await shot(owner, "ticket-story-with-children", "A story waiting for its child tasks: children list with their columns.");

    // Plan review
    await seed.reset();
    const plan = await seed.card("Greeting feature with a progress meter and a rejected rows report", "Contract Review", { priority: "P2", estimate: 3 });
    await seed.contract(plan, "proposed");
    await seed.section(plan, "design", AGENT_TEXT);
    await seed.steps(plan, [
      { title: "Add the streaming row parser for legacy exports", criteria: ["shall read a 2 GB file in constant memory", "shall report the row number of a bad row"], check: "dotnet test --filter Parser" },
      { title: "Write batches inside one transaction per file", criteria: ["shall roll back a failed file"], check: "dotnet test --filter Batch" },
      { title: "Show the import progress and rejects on home", criteria: ["shall show progress at the top", "shall work on phones"], needsOwner: true, proof: "Screenshot of home on a phone" },
      { title: "Add the rejects table migration", criteria: ["shall keep archived ids unique"], check: "dotnet test --filter Migration" },
      { title: "Document the import format", criteria: ["shall list every column"], check: null },
    ]);
    await openTicket(owner, seed, plan);
    await shot(owner, "ticket-plan-review", "Ticket in Contract Review: plan with five steps (one marked for owner review, one with no check), approve / send back.");

    // Step review
    await seed.reset();
    const stepId = await stageStepReview(seed, "Greeting feature with a progress meter and a rejected rows report");
    await openTicket(owner, seed, stepId);
    await expect(owner.getByRole("region", { name: "Decision" })).toBeVisible();
    await shot(owner, "ticket-step-review", "Ticket in Step Review: step 2 attempt 2 after a change request; server check passed, BLOCKER callout, criteria linked to evidence image, step timeline.");
    await owner.getByRole("region", { name: "Decision" }).locator("details").evaluateAll((els) => els.forEach((e) => ((e as HTMLDetailsElement).open = true)));
    await shot(owner, "ticket-step-review-details-open", "Same step review with the decision box's collapsible parts (check output, diff, log) opened.");

    // Evidence viewer (from the strip on the first screen)
    await openTicket(owner, seed, stepId);
    await owner.getByRole("button", { name: /Agent image: Home with the progress at the top/ }).click();
    await expect(owner.getByRole("dialog")).toBeVisible();
    await shot(owner, "evidence-viewer-image", "Full-screen evidence viewer on an agent image: provenance (Step 2 of 3 · Attempt 2), caption, criterion, Actual size, Open original, Close.");
    await owner.keyboard.press("Escape");
    await expect(owner.getByRole("dialog")).toHaveCount(0);
    await owner.getByRole("button", { name: /Server diff:/ }).click();
    await expect(owner.getByRole("dialog")).toBeVisible();
    await shot(owner, "evidence-viewer-diff", "Evidence viewer on the server's diff: plain text with Wrap lines on.");
    await owner.keyboard.press("Escape");
    await expect(owner.getByRole("dialog")).toHaveCount(0);

    // Receipt with Review next
    const other = await seed.card("Approve the exporter rewrite", "Tested", { priority: "P1" });
    await openTicket(owner, seed, stepId);
    const accept = owner.getByRole("button", { name: /^Accept step 2/ });
    await accept.waitFor({ timeout: 5000 }).catch(() => {});
    if (await accept.count()) {
      await accept.click();
      await expect(owner.getByRole("link", { name: /^Review next:/ })).toBeVisible();
      await shot(owner, "receipt-review-next", "Receipt after accepting step 2: the decision recorded, 'Review next' link to the next card that needs the owner.");
    } else notes.push("Receipt: no 'Accept step 2' button found, receipt shot skipped.");

    // Empty-queue receipt
    await seed.reset();
    const lone = await seed.card("Greeter CLI", "Designed");
    await seed.event(lone, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await openTicket(owner, seed, lone);
    const approve = owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Approve, plan the steps" });
    await approve.click();
    await expect(owner.locator(".receipt")).toBeVisible();
    await shot(owner, "receipt-empty-queue", "Receipt after the last decision: 'Nothing else needs you right now', Back to inbox.");
    void other;

    // Questions
    await seed.reset();
    const qc = await seed.card(LONG_TITLE, "Design Questions", { priority: "P1" });
    await seed.question(qc, [
      { header: "Database", question: "Which database should the import use for the staged rows?",
        context: "The design says 'store imports' but not where. Postgres already runs for the board; SQLite would keep the tool standalone and easy to run on a laptop.",
        options: [
          { label: "Postgres", description: "Use the existing board database.", pros: ["Already running", "Backed up with the board"], cons: ["Tool needs the DB to run"], ramifications: "Adds a migration; tests need Docker.", recommended: true },
          { label: "SQLite file", description: "A file next to the tool.", pros: ["Standalone"], cons: ["Second storage engine to maintain", "No concurrent writers"], ramifications: "No migration; a new dependency." },
        ],
        evidence: [{ kind: "image", caption: "Where imports are stored today", content: samplePng(), contentType: "image/png" }] },
      { header: "Formats", question: "Which file formats must the first version read?", multiSelect: true,
        options: [{ label: "CSV", description: "The format of 90% of the exports." }, { label: "JSON" }, { label: "Excel", description: "Needs a new library.", cons: ["Large dependency"] }] },
      { header: "Naming", question: "What should the rejects table be called? Anything the team already uses for this?", options: [] },
    ], { returnColumn: "Ready for Design" });
    await openTicket(owner, seed, qc);
    await expect(owner.locator(".ask")).toBeVisible();
    await shot(owner, "ticket-agent-questions", "Ticket in Design Questions: 3 questions (single-select with pros/cons/recommended and evidence image, multi-select, free text).");
    await owner.getByRole("radio", { name: /SQLite file/ }).check();
    await owner.getByRole("button", { name: /^Send answers?$/ }).click();
    await expect(owner.locator("fieldset.question").nth(1)).toBeFocused();
    await shot(owner, "ticket-agent-questions-error", "Question progress: '1 of 3 answered' and the jump row, after pressing Send with unanswered questions: the alert 'Answer Formats, Naming first.' and focus on the first unanswered question (Formats).");

    // Tested
    await seed.reset();
    const tested = await seed.card("Approve the exporter rewrite and the new column mapping", "Tested", { priority: "P2", estimate: 3 });
    await seed.event(tested, "step", "Code review: the exporter now streams rows and the mapping table is covered by tests. " + AGENT_TEXT.split("\n\n")[0], { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE", runId: "r5" });
    await seed.event(tested, "gate", "Gate passed.", { step: "gate_check", state: "Ready for Code Review", outcome: "COMPLETE", runId: "r5" });
    await openTicket(owner, seed, tested);
    await shot(owner, "ticket-tested-approve-merge", "Ticket in Tested: 'Approve and merge?' decision with the code review verdict.");

    // Error
    const failed = await seed.card("Nightly sync job fails with a connection reset after the database upgrade", "Error", { priority: "P0" });
    await seed.event(failed, "run", "The agent crashed: out of memory while loading the 2 GB export.\nretrying…\nretrying…\nretrying…\nretrying…\n" + ["Loader.Read (src/import/loader.ts:88)", "Pipeline.Run (src/import/pipeline.ts:41)", "Worker.Handle (src/worker.ts:230)", "Queue.Next (src/queue.ts:19)", "main (src/index.ts:7)"].map((l) => `    at ${l}`).join("\n"), { state: "Ready for Design", outcome: "error", runId: "r1" });
    await openTicket(owner, seed, failed);
    await shot(owner, "ticket-error", "Ticket in Error: the cause first (repeated lines folded, stack trace behind Show stack trace), Choose retry stage preselected from the failed run, Park in backlog and Retry from the stage in the bar.");

    // Done with receipt
    const done = await seed.card("Shipped greeting feature", "Done");
    const [ds] = await seed.steps(done, [{ title: "Add greeting", status: "accepted" }]);
    const tip = await seed.commitSha(await seed.attempt(ds, { status: "accepted", verdict: "Added greet()." }));
    await seed.receipt(done, { sha: "a1b2c3d4e5f6a7b8c9d0a1b2c3d4e5f6a7b8c9d0", expected: tip });
    await openTicket(owner, seed, done);
    await shot(owner, "ticket-done-merge-receipt", "Ticket in Done with the merge receipt line (merge commit and accepted step tip).");

    await owner.locator("details.history-wrap > summary").click();
    await shot(owner, "ticket-done-history-expanded", "Done ticket with the collapsed 'What happened (n entries)' history opened.");

    // Done, plain: no merge ever ran for it, so the line is just "Done."
    const done2 = await seed.card("Old card finished before receipts", "Done");
    await openTicket(owner, seed, done2);
    await shot(owner, "ticket-done-plain", "Ticket in Done with no merge recorded: 'Done.'.");

    // Done whose merge ran (an Approved run event) but wrote no receipt: 'merge receipt unavailable'.
    const done3 = await seed.card("Merged, but the receipt was never written", "Done");
    await seed.event(done3, "run", "## Merge Result\n\nMerge finished.", { state: "Approved", outcome: "result", runId: "r-merge" });
    await openTicket(owner, seed, done3);
    await expect(owner.locator(".outcome")).toContainText("merge receipt unavailable");
    await shot(owner, "ticket-done-no-receipt", "Ticket in Done where a merge ran but no receipt was recorded: 'merge receipt unavailable (no receipt recorded)'.");

    // Dependency note
    const blocker = await seed.card("Import DB schema", "Tested");
    const blocked = await seed.card("Import tool", "Designed");
    await seed.section(blocked, "design", "Approach: add a CLI in src/cli.js.");
    await seed.depend(blocked, blocker);
    await openTicket(owner, seed, blocked);
    await expect(owner.locator(".dependency-note")).toBeVisible();
    await shot(owner, "ticket-dependency-note", "Ticket with an unsatisfied prerequisite: 'Depends on' note above the decision.");

    // Agent working (locked)
    const busy = await seed.card("Design the billing export reader", "Ready for Design", { priority: "P1" });
    await seed.claim(busy);
    await openTicket(owner, seed, busy);
    await expect(owner.locator(".working-note")).toBeVisible();
    await shot(owner, "ticket-agent-working", "Ticket while an agent works on it: working note (who, since), manual moves locked.");

    // Retry state: running attempt on an unheld card
    const stopped = await seed.card("Add the streaming row parser", "Steps");
    await seed.contract(stopped, "approved");
    const [rs] = await seed.steps(stopped, [{ title: "Add the streaming row parser", status: "running" }]);
    await seed.attempt(rs, { status: "running", check: "none" });
    await openTicket(owner, seed, stopped);
    await shot(owner, "ticket-steps-stopped-will-retry", "Ticket in Steps whose attempt was running but no worker holds it: 'Stopped; will retry'.");

    // Backlog ticket
    const bl = await seed.card("Someday: dark mode for the exporter", "Backlog", { body: "Would be nice. No rush." });
    await openTicket(owner, seed, bl);
    await shot(owner, "ticket-backlog", "Ticket in Backlog: no agent decision, send to design.");

    // Card that does not exist
    await owner.goto(projectUrl(seed, "999999999"));
    await owner.reload();
    await owner.waitForTimeout(800);
    await expect(owner.getByRole("link", { name: "Back to inbox" })).toBeFocused();
    await shot(owner, "ticket-not-found", "Route to a card id that does not exist: 'Card #N isn't on this board.' with Back to inbox focused (no Try again).");

    // ---------------------------------------------------------------- Index
    const lines = [
      "# Phone tour",
      "",
      `Project ${info.project.name}: viewport ${await owner.evaluate(() => `${innerWidth}x${innerHeight}`)}, full-page screenshots plus first-viewport (-fold) screenshots, light and dark. Generated by web/e2e/phone-tour.spec.ts.`,
      "Overflow = document.documentElement.scrollWidth - innerWidth in px (0 = no sideways scroll; positive = overflow).",
      "y = distance in px from the top of the page to the top of the first .ask / .check-line / BLOCKER callout / primary action (- = not on the screen). A decision fits the first screen when each present y is under the viewport height.",
      "",
      "| # | Screen | Files | What it shows | Overflow light / dark | y ask | y check | y blocker | y primary |",
      "|---|---|---|---|---|---|---|---|---|",
      ...entries.map((e) => `| ${e.n} | ${e.slug} | ${e.n}-${e.slug}-light.png, ${e.n}-${e.slug}-dark.png (+ -fold) | ${e.desc} | ${e.overflow.light} / ${e.overflow.dark} | ${e.ys.ask ?? "-"} | ${e.ys.check ?? "-"} | ${e.ys.blocker ?? "-"} | ${e.ys.primary ?? "-"} |`),
      "",
      "## Overflow results",
      "",
    ];
    const bad = entries.filter((e) => e.overflow.light > 0 || e.overflow.dark > 0);
    lines.push(bad.length ? bad.map((e) => `- FAIL ${e.n}-${e.slug}: light ${e.overflow.light}px, dark ${e.overflow.dark}px`).join("\n") : "All screens fit the viewport width.");
    lines.push("", "## Not captured / notes", "");
    lines.push(
      "- Not reachable without app changes: none found for the listed states beyond the notes below.",
      "- Agent-working Home tile is shown on the Home shots (In progress lane).",
      ...notes.map((n) => `- ${n}`),
    );
    fs.writeFileSync(path.join(OUT, "INDEX.md"), lines.join("\n") + "\n");

    expect(bad.map((e) => `${e.n}-${e.slug} light ${e.overflow.light} dark ${e.overflow.dark}`), "screens that scroll sideways").toEqual([]);
  });
});
