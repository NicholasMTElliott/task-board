import type { Route } from "@playwright/test";
import { test, expect, projectUrl, fullUrl, axe, type QuestionSeed, type Seed } from "./fixtures";
import { killLive, waitLive } from "./ux";

// Fixes from the UX1 review: a stale page can't skip open questions, a card that left and came back refuses the old
// decision, a failed refresh after a decision never brings the old form back, drafts survive a changed batch,
// "Review next" follows the newest queue, and the copy nits.

const questionsUrl = /\/api\/projects\/[^/]+\/cards\/\d+\/questions$/;
const answersUrl = /\/api\/projects\/[^/]+\/cards\/\d+\/questions\/answers$/;
const detailUrl = /\/api\/projects\/[^/]+\/cards\/\d+$/;
const fail = (route: Route) => route.fulfill({ status: 500, contentType: "application/json", body: JSON.stringify({ error: "The board is unreachable." }) });

const database: QuestionSeed = {
  header: "Database",
  question: "Which database should the import use?",
  options: [{ label: "Postgres" }, { label: "SQLite file" }],
};

async function stageQueue(seed: Seed) {
  const id = await seed.card("Greeting feature", "Step Review", { priority: "P2" });
  await seed.contract(id, "approved");
  const [s1, s2] = await seed.steps(id, [
    { title: "Add greet function", status: "accepted" },
    { title: "Show greeting on home", needsOwner: true, status: "presented" },
  ]);
  await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added greet()." });
  await seed.attempt(s2, { status: "presented", verdict: "Greeting shows at the top." });
  const first = await seed.card("Approve the importer", "Tested", { priority: "P1" });
  const second = await seed.card("Approve the exporter", "Tested", { priority: "P3" });
  return { id, first, second };
}

test.describe("Stale decisions", () => {
  test("a step retry sent from a page that never saw the questions is refused and the questions appear", async ({ owner, seed }) => {
    const id = await seed.card("Greeting", "Step Review");
    const [s] = await seed.steps(id, [{ title: "Show greeting", status: "failed" }]);
    const attempt = await seed.attempt(s, { status: "failed", verdict: "The agent has questions.", check: "none" });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByLabel("Your answer for the agent").fill("Use the first name.");

    // The worker records its questions after the page read "none".
    await seed.question(id, [{ header: "Wording", question: "Should the greeting use the first name?", options: [{ label: "First name" }] }],
      { returnColumn: "Steps", attemptId: attempt, askedIn: "Step 1: Show greeting" });
    await decide.getByRole("button", { name: "Retry with this answer" }).click();

    await expect(owner.locator(".refusal")).toContainText("This card has open questions. Answer them in the questions form.");
    await expect(owner.getByRole("group", { name: /first name/ })).toBeVisible(); // every resource was re-read
    await expect(owner.getByRole("button", { name: "Retry with this answer" })).toHaveCount(0);
    expect((await seed.attemptStatus(attempt)).status).toBe("failed"); // nothing was decided
    expect(await seed.column(id)).toBe("Step Review");
    expect(await seed.comments(id)).toEqual([]);
  });

  test("a card that left the column and came back refuses the old approval; the new proof then works", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await killLive(owner); // the stream would refresh the revision before the stale approval is sent
    await owner.goto(fullUrl(seed, id)); // the full card has the note box open
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByLabel("Note for the agent (optional)").fill("Looks right.");

    await seed.moveCard(id, "Ready for Design"); // sent back, redesigned, returned with new proof
    await seed.moveCard(id, "Designed");
    await decide.getByRole("button", { name: "Approve, plan the steps" }).click();
    // Same column, so the same form stays; the refusal shows inside it.
    await expect(decide.getByRole("alert")).toContainText("This card moved since you opened it.");
    expect(await seed.column(id)).toBe("Designed");
    expect(await seed.comments(id)).toEqual([]);

    // The page re-read the card, so the next click carries the new revision.
    // (Retried: the click can land before the re-read finishes and be refused once more.)
    await expect(async () => {
      await owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Approve, plan the steps" }).click({ timeout: 2000 });
      await expect(owner.getByRole("status")).toContainText("Design approved.", { timeout: 2000 });
    }).toPass();
    await expect.poll(() => seed.column(id)).toBe("Ready for Contract");
  });
});

test.describe("Decision states after a send", () => {
  test("a failed refresh after a decision keeps the receipt and never brings the old form back", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await owner.goto(fullUrl(seed, id)); // the full card has the note box open
    await owner.getByLabel("Note for the agent (optional)").fill("Keep it small.");

    await owner.route(detailUrl, (route) => (route.request().method() === "GET" ? fail(route) : route.continue()));
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.getByRole("status")).toContainText("Design approved.");
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("alert")).toContainText("Couldn't refresh this card after your decision.");
    await expect(owner.getByRole("button", { name: "Approve, plan the steps" })).toHaveCount(0);
    await expect(owner.getByLabel("Note for the agent (optional)")).toHaveCount(0);
    expect(await axe(owner)).toEqual([]);

    // The API comes back: the page recovers by itself (no Try again), because a failed settle read is no longer "in flight".
    await owner.unroute(detailUrl);
    await expect(owner.getByRole("region", { name: "Decision" })).toHaveCount(0, { timeout: 8_000 }); // the card moved on
    await expect(owner.getByRole("status")).toContainText("Design approved.");
  });

  test("with the stream live, a failed settle read still recovers on its own once the API is back", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await owner.goto(fullUrl(seed, id));
    await waitLive(owner);
    await owner.route(detailUrl, (route) => (route.request().method() === "GET" ? fail(route) : route.continue()));
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.getByRole("region", { name: "Decision" }).getByRole("alert")).toContainText("Couldn't refresh this card after your decision.");
    await owner.unroute(detailUrl);
    await expect(owner.getByRole("region", { name: "Decision" })).toHaveCount(0, { timeout: 8_000 });
    await expect(owner.getByRole("status")).toContainText("Design approved.");
  });

  test("a backlog card waits for its questions to load like every other decision", async ({ owner, seed }) => {
    const id = await seed.card("Someday", "Backlog");
    await owner.route(questionsUrl, fail);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("alert")).toContainText("Couldn't load this decision");
    await expect(owner.getByRole("button", { name: "Send to design" })).toHaveCount(0);

    await owner.unroute(questionsUrl);
    await decide.getByRole("button", { name: "Try again" }).click();
    await expect(owner.getByRole("button", { name: "Send to design" })).toBeVisible();
  });

  for (const scheme of ["light", "dark"] as const) {
    test(`unconfirmed "no questions": the form and note stay, sending waits for a good read (${scheme})`, async ({ owner, seed }) => {
      const id = await seed.card("Greeter CLI", "Designed");
      await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
      await owner.emulateMedia({ colorScheme: scheme });
      await killLive(owner); await owner.clock.install();
      await owner.goto(fullUrl(seed, id)); // the full card has the note box open
      const note = owner.getByLabel("Note for the agent (optional)");
      await note.fill("Keep it small.");

      await owner.route(questionsUrl, fail);
      await owner.clock.runFor(10_500);
      const banner = owner.locator(".unconfirmed");
      await expect(banner).toContainText("Couldn't check for open questions.");
      await expect(note).toHaveValue("Keep it small.");
      await expect(owner.getByRole("button", { name: "Approve, plan the steps" })).toBeDisabled();
      await expect(owner.getByRole("button", { name: "Redo design" })).toBeDisabled();
      expect(await axe(owner)).toEqual([]);

      await owner.unroute(questionsUrl);
      await banner.getByRole("button", { name: "Try again" }).click();
      await expect(banner).toHaveCount(0);
      await expect(note).toHaveValue("Keep it small.");
      await expect(owner.getByRole("button", { name: "Approve, plan the steps" })).toBeEnabled();
    });
  }

  test("unconfirmed in plan review keeps the plan and blocks Approve @phone", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Add greet function" }]);
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("button", { name: "Approve plan" })).toBeEnabled();
    await owner.route(questionsUrl, fail);
    await owner.clock.runFor(10_500);
    await expect(owner.locator(".unconfirmed")).toBeVisible();
    await expect(owner.getByRole("button", { name: "Approve plan" })).toBeDisabled();
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  });
});

test.describe("Question drafts", () => {
  test("sending one batch keeps the notes of an earlier withdrawn batch until dismissed", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    const [a] = await seed.question(id, [database], { returnColumn: "Design Questions" });
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /SQLite file/ }).check();
    await decide.getByLabel("Add a note (optional)").fill("Standalone matters to me.");

    await seed.withdrawQuestions(id);
    const [b] = await seed.question(id, [{ header: "Format", question: "Which export format?", options: [{ label: "CSV" }, { label: "JSON" }] }],
      { returnColumn: "Design Questions" });
    await owner.clock.runFor(10_500);
    await expect(decide.getByRole("region", { name: "Questions changed" })).toContainText("Standalone matters to me.");
    await decide.getByRole("radio", { name: "CSV" }).check();
    await decide.getByRole("button", { name: "Send answer" }).click();
    await expect(owner.getByRole("status")).toContainText("Answers sent.");

    const keys = await owner.evaluate(() => Object.keys(sessionStorage).filter((k) => k.startsWith("aiboard:q:")));
    expect(keys.some((k) => k.endsWith(`:${a}`))).toBe(true); // batch A's notes stay
    expect(keys.some((k) => k.endsWith(`:${b}`))).toBe(false); // the batch that was sent is gone
  });

  test("the fields are frozen while the answers are sent", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [database], { returnColumn: "Design Questions" });
    await owner.route(answersUrl, async (route) => {
      await new Promise((r) => setTimeout(r, 1500));
      await route.continue();
    });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /Postgres/ }).check();
    await decide.getByLabel("Add a note (optional)").fill("Separate schema please.");
    await decide.getByRole("button", { name: "Send answer" }).click();

    await expect(decide.getByLabel("Add a note (optional)")).toBeDisabled();
    await expect(decide.getByRole("radio", { name: /SQLite file/ })).toBeDisabled();
    await expect(owner.getByRole("status")).toContainText("Answers sent.");
  });
});

test.describe("Review next", () => {
  test("a slow older list poll can't bring back an old target", async ({ owner, seed }) => {
    const { id, first, second } = await stageQueue(seed);
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Accept step 2" }).click();
    const next = owner.getByRole("link", { name: /^Review next:/ });
    await expect(next).toHaveText(`Review next: #${first} Approve the importer`);
    await owner.waitForTimeout(300); // the list read that follows the decision is done

    let armed = false;
    let calls = 0;
    let release!: () => void;
    const gate = new Promise<void>((r) => (release = r));
    await owner.route(`**/api/projects/${seed.project}/cards`, async (route) => {
      if (!armed) return route.continue();
      if (++calls === 1) {
        const old = await route.fetch(); // the queue as it is now: still has `first`
        await gate;
        await route.fulfill({ response: old });
      } else {
        await route.continue();
      }
    });
    armed = true;
    await owner.clock.runFor(10_500); // poll A starts and is held
    await expect.poll(() => calls).toBe(1);
    await seed.moveCard(first, "Done");
    await owner.clock.runFor(10_000); // poll B sees the newer queue
    await expect(next).toHaveText(`Review next: #${second} Approve the exporter`);

    release(); // A answers late, with the old queue
    await owner.waitForTimeout(500);
    await expect(next).toHaveText(`Review next: #${second} Approve the exporter`);
  });

  test("a second decision with the same receipt text focuses Review next again", async ({ owner, seed }) => {
    const id = await seed.card("Approve the importer", "Tested");
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Approve and merge" }).click();
    await expect(owner.getByRole("status")).toContainText("Approved. Merge queued");
    const back = owner.getByRole("link", { name: "Back to inbox" });
    await expect(back).toBeFocused();

    await owner.locator("h1").focus();
    await expect(owner.locator("h1")).toBeFocused();
    await seed.moveCard(id, "Tested"); // returned for another look
    await owner.clock.runFor(10_500);
    // A7: the card needs the owner again while its receipt shows, so there is no live bar under the receipt, at any width.
    // (UX1 had the next decision appear beside the receipt; the owner now presses Continue first.)
    await expect(owner.getByText("This card needs you again: Approve and merge?")).toBeVisible();
    await expect(owner.getByRole("button", { name: "Approve and merge" })).toHaveCount(0);
    await owner.getByRole("button", { name: "Continue" }).click();
    await owner.getByRole("button", { name: "Approve and merge" }).click();
    await expect(owner.getByRole("status")).toContainText("Approved. Merge queued"); // the same text
    await expect(back).toBeFocused();
  });
});

test.describe("Copy", () => {
  test("one accepted step reads '1 step accepted' on the board and in the plan heading", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Ready for Code Review");
    await seed.contract(id, "approved");
    const [s] = await seed.steps(id, [{ title: "Add greet function", status: "accepted" }]);
    await seed.attempt(s, { status: "accepted", autoAccepted: true, verdict: "Added greet()." });
    await owner.goto(`/#/p/${seed.project}`);
    await expect(owner.locator(".row", { hasText: "Greeting feature" }).locator(".step-meter-text")).toHaveText("1 step accepted");
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("heading", { name: "Plan: 1 step accepted" })).toBeVisible();
    await owner.screenshot({ path: "test-results/screens/ux1-one-step-accepted.png", fullPage: true });
  });

  test("a done card with one history row says '1 entry'", async ({ owner, seed }) => {
    const id = await seed.card("Shipped", "Done");
    await seed.event(id, "run", "Merged.", { state: "Approved", outcome: "complete" });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".history-wrap summary")).toHaveText("What happened (1 entry)");
  });

  test("a queued task reads 'Task · waiting under a minute' with ordinary spacing", async ({ owner, seed }) => {
    await seed.card("Fresh card", "Ready for Design");
    await owner.goto(`/#/p/${seed.project}`);
    const meta = owner.locator(".row", { hasText: "Fresh card" }).locator(".row-meta > span").last();
    await expect(meta).toHaveText("Task · waiting under a minute");
    const [kind, waiting] = await Promise.all([meta.locator(".row-kind").boundingBox(), meta.locator(".waiting").boundingBox()]);
    expect(waiting!.x - (kind!.x + kind!.width)).toBeLessThan(8); // no flex gap between them
    await owner.screenshot({ path: "test-results/screens/ux1-queued-row.png", fullPage: true });
  });
});
