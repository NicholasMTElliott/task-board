import type { Page, Route } from "@playwright/test";
import { test, expect, projectUrl, fullUrl, axe, samplePng, type QuestionSeed, type Seed } from "./fixtures";
import { killLive } from "./ux";

// The decision form must match the decision the card is waiting on. These tests break the
// network under the page (fail, delay, replay old answers) and check the owner never sees a
// wrong form and never loses typed text.

const database: QuestionSeed = {
  header: "Database",
  question: "Which database should the import use?",
  options: [{ label: "Postgres", recommended: true }, { label: "SQLite file" }],
  evidence: [{ kind: "image", caption: "Where imports are stored today", content: samplePng(), contentType: "image/png" }],
};

const questionsUrl = /\/api\/projects\/[^/]+\/cards\/\d+\/questions$/;
const stepsUrl = /\/api\/projects\/[^/]+\/cards\/\d+\/steps$/;
const fail = (route: Route) => route.fulfill({ status: 500, contentType: "application/json", body: JSON.stringify({ error: "The board is unreachable." }) });

/** The legacy generic form's note box. Never present while questions are unresolved. */
const genericNote = (page: Page) => page.getByLabel(/^Your answer/); // the label's name includes the typed text

async function stageQuestions(seed: Seed) {
  const id = await seed.card("Import tool", "Design Questions");
  const [qid] = await seed.question(id, [database], { returnColumn: "Ready for Design" });
  return { id, qid };
}

test.describe("Decision loading", () => {
  test("a failed refresh keeps the questions and typed answers; the generic form never appears", async ({ owner, seed }) => {
    const { id } = await stageQuestions(seed);
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByLabel("Or type your own answer").fill("Keep it in memory for now.");

    await owner.route(questionsUrl, fail);
    await owner.clock.runFor(10_500); // the 10 s poll fires
    const banner = owner.locator(".refresh-failed");
    await expect(banner).toContainText("Couldn't refresh. Your answers are kept.");
    await expect(decide.getByLabel("Or type your own answer")).toHaveValue("Keep it in memory for now.");
    await expect(genericNote(owner)).toHaveCount(0);
    await owner.screenshot({ path: "test-results/screens/ux1-question-refresh-failed.png", fullPage: true });

    await owner.unroute(questionsUrl);
    await banner.getByRole("button", { name: "Try again" }).click();
    await expect(banner).toHaveCount(0);
    await expect(decide.getByLabel("Or type your own answer")).toHaveValue("Keep it in memory for now.");
    await decide.getByRole("button", { name: "Send answer" }).click();
    await expect(owner.getByRole("status")).toContainText("Answers sent.");
  });

  test("while questions load the owner sees a loading note, never the generic form", async ({ owner, seed }) => {
    const { id } = await stageQuestions(seed);
    await owner.route(questionsUrl, async (route) => {
      await new Promise((r) => setTimeout(r, 2000));
      await route.continue();
    });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByText("Loading this decision…")).toBeVisible();
    await expect(genericNote(owner)).toHaveCount(0);
    expect(await axe(owner)).toEqual([]);
    await owner.emulateMedia({ colorScheme: "dark" });
    expect(await axe(owner)).toEqual([]);
    await expect(owner.getByRole("group", { name: /Which database/ })).toBeVisible();
    await expect(genericNote(owner)).toHaveCount(0);
  });

  test("a first-load failure offers Try again and no generic form", async ({ owner, seed }) => {
    const { id } = await stageQuestions(seed);
    await owner.route(questionsUrl, fail);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("alert")).toContainText("Couldn't load this decision: The board is unreachable.");
    await expect(genericNote(owner)).toHaveCount(0);
    expect(await axe(owner)).toEqual([]);
    await owner.emulateMedia({ colorScheme: "dark" });
    expect(await axe(owner)).toEqual([]);

    await owner.unroute(questionsUrl);
    await decide.getByRole("button", { name: "Try again" }).click();
    await expect(owner.getByRole("group", { name: /Which database/ })).toBeVisible();
  });

  test("a step review whose questions can't be loaded shows retry, not the step form", async ({ owner, seed }) => {
    const id = await seed.card("Greeting", "Step Review");
    const [s] = await seed.steps(id, [{ title: "Show greeting", status: "failed" }]);
    const attempt = await seed.attempt(s, { status: "failed", verdict: "The agent has questions.", check: "none" });
    await seed.question(id, [{ header: "Wording", question: "Should the greeting use the first name?", options: [{ label: "First name" }] }],
      { returnColumn: "Steps", attemptId: attempt, askedIn: "Step 1: Show greeting" });
    await owner.route(questionsUrl, fail);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("alert")).toContainText("Couldn't load this decision");
    await expect(owner.getByRole("button", { name: "Retry with this answer" })).toHaveCount(0);
    await expect(owner.getByRole("button", { name: /Accept step/ })).toHaveCount(0);

    await owner.unroute(questionsUrl);
    await decide.getByRole("button", { name: "Try again" }).click();
    await expect(owner.getByRole("group", { name: /first name/ })).toBeVisible();
  });

  test("a failed steps load in plan review shows retry; the generic form never shows there", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Add greet function" }]);
    await owner.route(stepsUrl, fail);
    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("alert")).toContainText("Couldn't load this decision");
    await expect(owner.getByRole("textbox")).toHaveCount(1); // only the comment box (the full card has one)
    await owner.unroute(stepsUrl);
    await decide.getByRole("button", { name: "Try again" }).click();
    await expect(decide.locator(".ask")).toHaveText("Approve this plan?");
  });

  test("a failed refresh keeps the plan note", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Add greet function" }]);
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("button", { name: "Request changes" }).click();
    await decide.getByLabel("What to change").fill("Split this up");
    await owner.route(stepsUrl, fail);
    await owner.clock.runFor(10_500);
    await expect(owner.locator(".refresh-failed")).toContainText("Couldn't refresh. Your note is kept.");
    await expect(decide.getByLabel("What to change")).toHaveValue("Split this up");
  });

  test("when the agent replaces its questions the new ones show, with the earlier notes kept as text", async ({ owner, seed }) => {
    const { id } = await stageQuestions(seed);
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /SQLite file/ }).check();
    await decide.getByLabel("Add a note (optional)").fill("Standalone matters to me.");

    await seed.withdrawQuestions(id);
    await seed.question(id, [{ header: "Format", question: "Which export format?", options: [{ label: "CSV" }, { label: "JSON" }] }],
      { returnColumn: "Ready for Design" });
    await owner.clock.runFor(10_500);

    await expect(decide.getByRole("group", { name: /Which export format/ })).toBeVisible();
    await expect(decide.getByRole("group", { name: /Which database/ })).toHaveCount(0);
    const notice = decide.getByRole("region", { name: "Questions changed" });
    await expect(notice).toContainText("Database: Which database should the import use?");
    await expect(notice).toContainText("You chose: SQLite file");
    await expect(notice).toContainText("Standalone matters to me.");
    expect(await axe(owner)).toEqual([]);
    await notice.getByRole("button", { name: /Dismiss earlier notes/ }).click();
    await expect(notice).toHaveCount(0);
  });

  test("a draft survives going to the parent ticket and back", async ({ owner, seed }) => {
    const parent = await seed.card("Parent story", "Backlog", { type: "story" });
    const child = await seed.card("Child task", "Design Questions", { parent });
    const [qid] = await seed.question(child, [database], { returnColumn: "Ready for Design" });
    expect(qid).toBeGreaterThan(0);
    await owner.goto(fullUrl(seed, child)); // the parent link is in the full card's breadcrumb
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /Postgres/ }).check();
    await decide.getByLabel("Add a note (optional)").fill("Separate schema please.");

    await owner.getByRole("link", { name: `#${parent} Parent story` }).click();
    await expect(owner.locator("h1")).toContainText("Parent story");
    await owner.goBack();
    await expect(owner.locator("h1")).toContainText("Child task");
    await expect(decide.getByRole("radio", { name: /Postgres/ })).toBeChecked();
    await expect(decide.getByLabel("Add a note (optional)")).toHaveValue("Separate schema please.");
  });

  test("a generic note survives a reload and is cleared once sent", async ({ owner, seed }) => {
    const id = await seed.card("Clarify scope", "Design Questions");
    await owner.goto(projectUrl(seed, id));
    await genericNote(owner).fill("Use Postgres.");
    await owner.reload();
    await expect(genericNote(owner)).toHaveValue("Use Postgres.");
    await owner.getByRole("button", { name: "Send answer" }).click();
    await expect(owner.getByRole("status")).toContainText("Answer sent.");
    expect(await owner.evaluate(() => Object.keys(sessionStorage).filter((k) => k.startsWith("aiboard:")))).toEqual([]);
  });

  test("a plan replaced before approval is refused with a message and the new plan shows", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Add greet function" }]);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".plan > li")).toHaveCount(1);

    await seed.replaceSteps(id, [{ title: "Add greet function, tested" }, { title: "Show it on home" }]); // re-proposed behind the page
    await decide.getByRole("button", { name: "Approve plan" }).click();
    await expect(owner.locator(".refusal")).toContainText("The plan changed since you opened it. The new plan is shown now.");
    await expect(decide.locator(".plan > li")).toHaveCount(2);
    expect(await seed.column(id)).toBe("Contract Review");

    await decide.getByRole("button", { name: "Approve plan" }).click(); // the new plan, now on screen, is approved
    await expect(owner.getByRole("status")).toContainText("Plan approved.");
    await expect.poll(() => seed.column(id)).toBe("Steps");
  });

  test("a decision on a card that moved since it was opened is refused and writes nothing", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await killLive(owner); // the stream would replace the stale form before the 409 path is reached
    await owner.goto(fullUrl(seed, id)); // the full card has the note box open
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByLabel("Note for the agent (optional)").fill("Looks right.");

    await seed.moveCard(id, "Ready for Design"); // another tab sent it back
    await decide.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.locator(".refusal")).toContainText("This card moved since you opened it. Its current decision is shown now.");
    expect(await seed.column(id)).toBe("Ready for Design");
    expect(await seed.comments(id)).toEqual([]); // the note was not posted without its move
    await expect(owner.getByRole("region", { name: "Decision" })).toHaveCount(0);
  });

  test("approving with a note posts the note and moves the card together", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await owner.goto(fullUrl(seed, id)); // the full card has the note box open
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByLabel("Note for the agent (optional)").fill("Keep it small.");
    await decide.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.getByRole("status")).toContainText("Answer sent. Design approved.");
    await expect.poll(() => seed.column(id)).toBe("Ready for Contract");
    expect((await seed.comments(id)).map((c) => c.body)).toEqual(["Keep it small."]);
  });

  test("phone: the retry state fits the screen @phone", async ({ owner, seed }) => {
    const { id } = await stageQuestions(seed);
    await owner.route(questionsUrl, fail);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("button", { name: "Try again" })).toBeInViewport();
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  });

  test("a late poll after Send doesn't bring the answered form back", async ({ owner, seed }) => {
    // The card stays in a column the owner answers in, so a form could legitimately reappear.
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [database], { returnColumn: "Design Questions" });
    await killLive(owner); await owner.clock.install();

    let release!: () => void;
    const gate = new Promise<void>((r) => (release = r));
    let hold = false;
    let heldOnce = false;
    await owner.route(questionsUrl, async (route) => {
      if (hold && !heldOnce) {
        heldOnce = true;
        const stale = await route.fetch(); // the answer as it was before Send
        await gate;
        await route.fulfill({ response: stale });
      } else {
        await route.continue();
      }
    });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /Postgres/ }).check();

    hold = true;
    await owner.clock.runFor(10_500); // a poll starts and its questions response is held
    await expect.poll(() => heldOnce).toBe(true);
    await decide.getByRole("button", { name: "Send answer" }).click();
    await expect(owner.getByRole("status")).toContainText("Answers sent.");

    release();
    await owner.waitForTimeout(500);
    await expect(owner.getByRole("group", { name: /Which database/ })).toHaveCount(0);
  });
});
