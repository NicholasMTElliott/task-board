import { test, expect, projectUrl, apiBase, type Seed } from "./fixtures";
import { axeBoth, killLive, tapTargets } from "./ux";
import { foldError, foldRepeats } from "../src/board";

// UX2 slice 8 (recovery) and slice 9 (status, receipts, Done): a failed run is read cause-first and retried from a stage;
// a card that isn't on the board says so; finished cards show how they were checked as text.

const STACK = [
  "at Loader.Read (src/import/loader.ts:88)",
  "at Pipeline.Run (src/import/pipeline.ts:41)",
  "at Worker.Handle (src/worker.ts:230)",
  "at Queue.Next (src/queue.ts:19)",
  "at main (src/index.ts:7)",
].map((l) => "    " + l).join("\n");

async function failedCard(seed: Seed, state = "Ready for Design") {
  const id = await seed.card("Nightly sync job fails", "Error", { priority: "P0" });
  await seed.event(id, "run", ["The agent crashed: out of memory while loading the export.", "retrying…", "retrying…", "retrying…", STACK].join("\n"), { state, outcome: "error", runId: "r1" });
  return id;
}

test.describe("Fold failure text (unit)", () => {
  test("consecutive identical lines collapse into one line with a count", () => {
    expect(foldRepeats("a\nb\nb\nb\nc")).toBe("a\nb\n… (repeated 3 times)\nc");
    expect(foldRepeats("a\n\n\nb")).toBe("a\n\n\nb"); // blank lines are left alone
    expect(foldRepeats("one\ntwo")).toBe("one\ntwo");
  });

  test("the first two stack lines stay; the rest are returned separately", () => {
    const f = foldError(["Boom", "   at A (a.ts:1)", "   at B (b.ts:2)", "   at C (c.ts:3)", "   at D (d.ts:4)"].join("\n"));
    expect(f.text).toBe("Boom\n   at A (a.ts:1)\n   at B (b.ts:2)");
    expect(f.stack).toEqual(["   at C (c.ts:3)", "   at D (d.ts:4)"]);
    expect(foldError("Boom\n   at A (a.ts:1)")).toEqual({ text: "Boom\n   at A (a.ts:1)", stack: [] });
  });
});

test.describe("Error card: retry from a stage", () => {
  test("repeats and the stack trace fold; the failed stage is preselected; Retry moves the card and says so @phone", async ({ owner, seed }) => {
    const id = await failedCard(seed);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide).toContainText("The agent crashed: out of memory while loading the export.");
    await expect(decide).toContainText("… (repeated 3 times)");
    const trace = decide.getByText("Show stack trace (3 lines)");
    await expect(trace).toBeVisible();
    await expect(decide.locator(".stack-fold pre")).toBeHidden();
    await trace.click();
    await expect(decide.locator(".stack-fold pre")).toContainText("at Queue.Next");

    const stage = decide.getByLabel("Choose retry stage");
    await expect(stage).toHaveValue("Ready for Design");
    await expect(decide.getByRole("button", { name: "Park in backlog" })).toBeVisible();
    await expect(decide.getByRole("button", { name: "Retry from Ready for Design" })).toBeVisible();
    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/ux2-error-retry-stage.png", fullPage: true });

    await stage.selectOption("Steps");
    await decide.getByRole("button", { name: "Retry from Steps" }).click();
    await expect(owner.getByRole("status")).toHaveText(/Retrying from Steps\./);
    expect(await seed.column(id)).toBe("Steps");
    const decided = await seed.comments(id);
    expect(decided).toEqual([]); // no note typed, no comment
  });

  test("a failure from a state that isn't a retry column preselects nothing and Retry waits for a choice @phone", async ({ owner, seed }) => {
    const id = await failedCard(seed, "Some Retired State");
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByLabel("Choose retry stage")).toHaveValue("");
    const retry = decide.getByRole("button", { name: "Retry", exact: true });
    await expect(retry).toHaveAttribute("aria-disabled", "true");
    await retry.click({ force: true });
    expect(await seed.column(id)).toBe("Error");

    // The list is the columns where an agent, the step loop or the merge picks a card up, and nothing else.
    const options = await decide.getByLabel("Choose retry stage").locator("option").allTextContents();
    expect(options).toContain("Ready for Design");
    expect(options).toContain("Steps");
    expect(options).toContain("Approved"); // the merge column
    expect(options).not.toContain("Done");
    expect(options).not.toContain("Designed");
    expect(options).not.toContain("Backlog");

    await decide.getByLabel("Choose retry stage").selectOption("Approved");
    await decide.getByRole("button", { name: "Retry from Approved" }).click();
    await expect(owner.getByRole("status")).toContainText("Retrying from Approved.");
    expect(await seed.column(id)).toBe("Approved");
  });

  test("Park in backlog still parks it @phone", async ({ owner, seed }) => {
    const id = await failedCard(seed);
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Park in backlog" }).click();
    await expect(owner.getByRole("status")).toHaveText("Parked in backlog.");
    expect(await seed.column(id)).toBe("Backlog");
  });

  test("a card that moved meanwhile is refused (409) and the retry destination is not applied @phone", async ({ owner, seed }) => {
    const id = await failedCard(seed);
    await killLive(owner); // the stream would replace the stale form before the 409 path is reached
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("button", { name: "Retry from Ready for Design" })).toBeVisible();
    await seed.moveCard(id, "Backlog"); // another tab parked it
    await decide.getByRole("button", { name: "Retry from Ready for Design" }).click();
    await expect(decide.getByRole("alert")).toContainText("This card moved since you opened it.");
    expect(await seed.column(id)).toBe("Backlog");
  });

  test("phone: the stage field and both actions are 44 px and the bar holds the retry @phone @phone-only", async ({ owner, seed }) => {
    const id = await failedCard(seed);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("button", { name: "Retry from Ready for Design" })).toBeInViewport();
    await expect(owner.locator(".decision-bar").getByRole("button", { name: "Retry from Ready for Design" })).toBeVisible();
    expect(await tapTargets(owner)).toEqual([]);
  });
});

test.describe("A card that isn't there", () => {
  test("404 says so, offers Back to inbox (focused) and no Try again @phone", async ({ owner, seed }) => {
    await owner.goto(projectUrl(seed, "999999999"));
    await expect(owner.getByRole("heading", { name: "Card #999999999 isn't on this board." })).toBeVisible();
    const back = owner.getByRole("link", { name: "Back to inbox" });
    await expect(back).toBeFocused();
    await expect(owner.getByRole("button", { name: "Try again" })).toHaveCount(0);
    if (test.info().project.name !== "desktop") expect(await tapTargets(owner)).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/ux2-card-missing.png" });
    await back.click();
    // Home has no h1 (an empty board: only lane headings); the old level-1 check passed only while the missing-card heading was still on screen.
    await expect(owner.getByRole("heading", { name: "Waiting on you" })).toBeVisible();
    expect(owner.url()).not.toContain("/c/");
  });

  test("a network failure offers Try again as the main action and Back to inbox @phone", async ({ owner, seed }) => {
    const id = await seed.card("Fine card", "Backlog");
    const url = new RegExp(`${apiBase.replaceAll(".", "\\.")}/api/projects/${seed.project}/cards/${id}$`);
    await owner.route(url, (r) => r.abort());
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("alert")).toBeVisible();
    await expect(owner.getByRole("button", { name: "Try again" })).toHaveClass(/primary/);
    await expect(owner.getByRole("link", { name: "Back to inbox" })).toBeVisible();
    await expect(owner.getByText("isn't on this board")).toHaveCount(0);
    await owner.unroute(url);
    await owner.getByRole("button", { name: "Try again" }).click();
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Fine card");
  });

  test("a card deleted while it is open shows the missing screen, not stale data @phone", async ({ owner, seed }) => {
    const id = await seed.card("Soon gone", "Backlog");
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Soon gone");
    await owner.route(new RegExp(`/api/projects/${seed.project}/cards/${id}$`), (r) => r.fulfill({ status: 404, contentType: "application/json", body: JSON.stringify({ error: "No such card." }) }));
    await owner.evaluate(() => document.dispatchEvent(new Event("visibilitychange")));
    // The next poll (10 s) reads the 404; reload is the same read without the wait.
    await owner.reload();
    await expect(owner.getByRole("heading", { name: `Card #${id} isn't on this board.` })).toBeVisible();
  });
});

test.describe("Status, receipts and Done", () => {
  test("child rows show the child's lane and column from the card list @phone", async ({ owner, seed }) => {
    const story = await seed.card("Story", "Waiting for Tasks", { type: "story" });
    await seed.card("Parse exports", "Done", { parent: story });
    await seed.card("Rejects table", "Tested", { parent: story });
    await owner.goto(projectUrl(seed, story));
    const rows = owner.locator(".run-list .row");
    await expect(rows).toHaveCount(2);
    await expect(rows.filter({ hasText: "Parse exports" })).toContainText("Done");
    await expect(rows.filter({ hasText: "Rejects table" })).toContainText("Needs you");
    await expect(rows.filter({ hasText: "Rejects table" })).toContainText("in Tested");
  });

  test("Done shows how steps were checked as text, not as radios @phone", async ({ owner, seed }) => {
    const id = await seed.card("Shipped", "Done");
    await seed.steps(id, [{ title: "Add greeting", status: "accepted" }]);
    await owner.goto(projectUrl(seed, id) + "/full");
    await expect(owner.getByText("Steps were checked at planned stops only.")).toBeVisible();
    await expect(owner.getByRole("radio")).toHaveCount(0);
  });

  test("the Done receipt that wasn't recorded reads unavailable @phone", async ({ owner, seed }) => {
    const id = await seed.card("Merged, receipt never written", "Done");
    await seed.event(id, "run", "## Merge Result\n\nMerge finished.", { state: "Approved", outcome: "result", runId: "r-merge" });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".outcome")).toContainText("merge receipt unavailable");
  });

  test("phone: the full card folds the history and the comment box; comment text typed is kept @phone @phone-only", async ({ owner, seed }) => {
    const id = await seed.card("Greeter", "Tested");
    await seed.event(id, "step", "Code review done.", { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE" });
    await owner.goto(projectUrl(seed, id) + "/full");
    await expect(owner.locator("details.history-wrap")).not.toHaveAttribute("open", "");
    const fold = owner.locator("details.add-comment");
    await expect(fold).not.toHaveAttribute("open", "");
    await fold.locator("summary").click();
    await fold.locator("textarea").fill("Looks good so far.");
    await fold.locator("summary").click();
    await fold.locator("summary").click();
    await expect(fold.locator("textarea")).toHaveValue("Looks good so far.");
    await owner.getByRole("button", { name: "Post comment" }).click();
    await expect(fold.locator("textarea")).toHaveValue("");
    expect((await seed.comments(id)).map((c) => c.body)).toEqual(["Looks good so far."]);
    expect(await tapTargets(owner)).toEqual([]);
  });

  test("phone: a Backlog card shows its brief above Send to design @phone @phone-only", async ({ owner, seed }) => {
    const id = await seed.card("Someday dark mode", "Backlog", { body: "Would be nice for the exporter. No rush, but the night shift asks." });
    await owner.goto(projectUrl(seed, id));
    const brief = owner.getByText("Would be nice for the exporter.");
    await expect(brief).toBeVisible();
    const send = owner.getByRole("button", { name: "Send to design" });
    await expect(send).toBeVisible();
    const [b, s] = [await brief.boundingBox(), await send.boundingBox()];
    expect(b!.y).toBeLessThan(s!.y);
  });

  test("a stopped attempt reads in the agent colour with 'Will retry automatically' @phone", async ({ owner, seed }) => {
    const id = await seed.card("Add parser", "Steps");
    await seed.contract(id, "approved");
    const [s] = await seed.steps(id, [{ title: "Add parser", status: "running" }]);
    await seed.attempt(s, { status: "running", check: "none" });
    await owner.goto(projectUrl(seed, id) + "/full");
    const chip = owner.locator(".step .chip");
    await expect(chip).toHaveText("Stopped; will retry");
    await expect(owner.getByText("Will retry automatically.")).toBeVisible();
    const colours = await owner.evaluate(() => {
      const c = getComputedStyle(document.querySelector(".step .chip")!).color;
      const probe = document.createElement("span");
      probe.style.color = "var(--agent)";
      document.body.append(probe);
      const agent = getComputedStyle(probe).color;
      probe.remove();
      return { c, agent };
    });
    expect(colours.c).toBe(colours.agent);
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("the receipt's actions are separate 44 px targets on a phone @phone @phone-only", async ({ owner, seed }) => {
    const first = await seed.card("Greeter CLI", "Designed");
    await seed.event(first, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await seed.card("Second to review", "Tested", { priority: "P3" });
    await owner.goto(projectUrl(seed, first));
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    const receipt = owner.locator(".receipt");
    await expect(receipt).toBeVisible();
    expect(await tapTargets(receipt)).toEqual([]);
    const boxes = await receipt.locator("a").evaluateAll((els) => els.map((e) => e.getBoundingClientRect()).map((b) => ({ l: b.left, r: b.right, t: b.top, b: b.bottom })));
    for (let i = 0; i < boxes.length; i++) for (let j = i + 1; j < boxes.length; j++) {
      const a = boxes[i], c = boxes[j];
      const overlap = a.l < c.r && c.l < a.r && a.t < c.b && c.t < a.b;
      expect(overlap, "receipt actions don't overlap").toBe(false);
    }
  });
});
