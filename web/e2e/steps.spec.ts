import { test, expect, projectUrl, fullUrl, axe, samplePng, type Seed } from "./fixtures";

// The plan and step reviews below assert the full card (the timeline, the evidence list, the change size): a decision card
// opens as the split on a wide screen, so those tests open `/full`. The split's own checks are in split.spec.ts.

const diff = "diff --git a/src/greet.ts b/src/greet.ts\n+export const greet = () => 'hi';\n";

/** A task mid-plan: step 1 auto-accepted, step 2 presented after one rejected attempt, step 3 queued. */
async function stageStepReview(seed: Seed) {
  const id = await seed.card("Greeting feature", "Step Review");
  await seed.contract(id, "approved");
  const [s1, s2] = await seed.steps(id, [
    { title: "Add greet function", status: "accepted" },
    { title: "Show greeting on home", criteria: ["shall show the greeting on home", "shall keep the layout on phones"], needsOwner: true, status: "presented", proof: "Screenshot" },
    { title: "Document greeting", status: "queued", check: null },
  ]);
  const a1 = await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added greet()." });
  await seed.evidence(a1, "diff", "Code changes in this step", diff, "text/x-diff");

  const a1b = await seed.attempt(s2, {
    status: "rejected", verdict: "Greeting in footer.", rejectNote: "Put it at the top, not the footer",
    check: "fail", checkExitCode: 1, checkOutput: "1 test failed: greeting position",
  });
  await seed.evidence(a1b, "image", "Greeting in the footer", samplePng(120, 70, [160, 60, 60]), "image/png");
  const a2 = await seed.attempt(s2, {
    status: "presented",
    verdict: "Greeting now shows at the top of home.",
    ownerNote: "Put it at the top, not the footer",
    callouts: [{ level: "NOTE", text: "Font size unchanged." }, { level: "BLOCKER", text: "Needs your OK on the wording." }],
    check: "pass",
    checkExitCode: 0,
    checkOutput: "Passed! 12 tests",
  });
  await seed.evidence(a2, "image", "Home with the greeting at the top", samplePng(), "image/png", 0);
  await seed.evidence(a2, "diff", "Code changes in this step", diff, "text/x-diff");
  await seed.evidence(a2, "log", "Server check: dotnet test → PASS", "Passed! 12 tests", "text/plain");
  return { id, a2 };
}

test.describe("Plan review (contract)", () => {
  test("shows the plan in plain words; sending back needs a note; approving starts the steps", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [
      { title: "Add greet function", check: "dotnet test --filter Greet" },
      { title: "Show greeting on home", needsOwner: true, proof: "Screenshot of home" },
      { title: "Document greeting", check: null },
    ]);

    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText("Approve this plan?");
    // Step 2 is marked and step 3 has no check: two steps stop for the owner, not one.
    await expect(decide.locator(".plan-sum")).toContainText(
      "3 steps, one commit each. You review 2 of 3 steps: 1 marked by the plan, 1 with no automatic check.");
    await expect(decide.locator(".plan > li")).toHaveCount(3);
    await expect(decide.locator(".plan > li").nth(0)).not.toContainText("Stops for you");
    await expect(decide.locator(".plan > li").nth(1)).toContainText("Stops for you: marked");
    await expect(decide.locator(".plan > li").nth(2)).toContainText("Stops for you: no automatic check");
    await expect(decide.locator(".plan > li").nth(2)).toContainText("No automatic check");

    await decide.getByRole("button", { name: "Request changes" }).click();
    await decide.getByRole("button", { name: "Send back with changes" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Say what to change first.");

    await decide.getByRole("button", { name: "Approve plan" }).click();
    await expect(owner.getByRole("status")).toContainText("Plan approved.");
    await expect.poll(() => seed.column(id)).toBe("Steps");
    // Once approved, the decision box gives way to the step timeline.
    await expect(owner.getByRole("heading", { name: "Plan: Step 1 of 3" })).toBeVisible();
  });

  async function stagePlan(seed: Seed, steps: Parameters<Seed["steps"]>[1]) {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, steps);
    return id;
  }

  test("states the real stop count: marked steps, no-check steps, none, and every step", async ({ owner, seed }) => {
    // A step that is both marked and has no check counts once, as marked. A blank check is no check.
    const both = await stagePlan(seed, [{ title: "A", needsOwner: true, check: null }, { title: "B" }]);
    await owner.goto(projectUrl(seed, both));
    const sum = owner.getByRole("region", { name: "Decision" }).locator(".stop-count");
    await expect(sum).toHaveText(/^You review 1 of 2 steps: 1 marked by the plan\. The rest are accepted when the server check passes\./);

    const blank = await stagePlan(seed, [{ title: "A", check: "   " }, { title: "B" }]);
    await owner.goto(projectUrl(seed, blank));
    await expect(sum).toContainText("You review 1 of 2 steps: 1 with no automatic check.");

    const none = await stagePlan(seed, [{ title: "A" }, { title: "B" }]);
    await owner.goto(projectUrl(seed, none));
    await expect(sum).toHaveText("No planned stops: each step is accepted when the server check passes. A failed check or a BLOCKER still stops for you.");
    await expect(owner.locator(".plan-sum")).toContainText("Code review may add fix steps.");
    await expect(owner.locator(".plan .tag-you")).toHaveCount(0);
  });

  test("switching to every step updates the copy at once and saves the mode", async ({ owner, seed }) => {
    const id = await stagePlan(seed, [{ title: "A" }, { title: "B", needsOwner: true }, { title: "C" }]);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("group", { name: "When do you check steps?" })).toBeVisible();
    await expect(decide.getByLabel("Only planned stops")).toBeChecked();
    await expect(decide.locator(".stop-count")).toContainText("You review 1 of 3 steps: 1 marked by the plan.");

    await decide.getByLabel("Every step").check();
    await expect(decide.locator(".stop-count")).toHaveText("You review all 3 steps, one at a time.");
    await expect(decide.locator(".plan .tag-you")).toHaveText(Array(3).fill("Stops for you: every step"));
    await expect.poll(() => seed.approvalMode(id)).toBe("every_step");
    await owner.reload();
    await expect(owner.getByLabel("Every step")).toBeChecked();
    await expect(owner.locator(".stop-count")).toHaveText("You review all 3 steps, one at a time.");
  });

  test("a refused mode change goes back and says so", async ({ owner, seed }) => {
    const id = await stagePlan(seed, [{ title: "A" }, { title: "B", needsOwner: true }]);
    await owner.route("**/approval-mode", (route) =>
      route.fulfill({ status: 500, contentType: "application/json", body: JSON.stringify({ error: "The board is busy." }) }));
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    // click, not check(): the refusal can revert the radio before check() verifies it changed.
    await decide.getByLabel("Every step").click();
    await expect(decide.getByRole("alert")).toContainText("Could not change when you check steps: The board is busy.");
    await expect(decide.getByLabel("Only planned stops")).toBeChecked();
    await expect(decide.locator(".stop-count")).toContainText("You review 1 of 2 steps");
    expect(await seed.approvalMode(id)).toBe("checkpoints");
  });

  test("the mode is operated with the arrow keys", async ({ owner, seed }) => {
    const id = await stagePlan(seed, [{ title: "A" }, { title: "B", needsOwner: true }]);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByLabel("Only planned stops").focus();
    await owner.keyboard.press("ArrowDown");
    await expect(decide.getByLabel("Every step")).toBeChecked();
    await expect(decide.locator(".stop-count")).toHaveText("You review all 2 steps, one at a time.");
    await owner.keyboard.press("ArrowUp");
    await expect(decide.getByLabel("Only planned stops")).toBeChecked();
  });

  test("the plan decision passes WCAG AA checks in light and dark and is photographed", async ({ owner, seed }) => {
    const id = await stagePlan(seed, [{ title: "Add greet function", check: "dotnet test --filter Greet" },
      { title: "Show greeting on home", needsOwner: true, proof: "Screenshot of home" }, { title: "Document greeting", check: null }]);
    for (const scheme of ["light", "dark"] as const) {
      await owner.emulateMedia({ colorScheme: scheme });
      await owner.goto(projectUrl(seed, id));
      await expect(owner.locator(".stop-count")).toBeVisible();
      expect(await axe(owner)).toEqual([]);
      if (scheme === "light") await owner.screenshot({ path: "test-results/screens/ux1-plan-mode.png", fullPage: true });
    }
  });

  test("sending the plan back with a note returns it to the agent", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Do everything at once" }]);
    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("button", { name: "Request changes" }).click();
    await decide.getByLabel("What to change").fill("Split this into smaller steps");
    await decide.getByRole("button", { name: "Send back with changes" }).click();
    await expect(owner.getByRole("status")).toContainText("rewrite the plan");
    await expect.poll(() => seed.column(id)).toBe("Ready for Contract");
    await expect(owner.locator(".history")).toContainText("Split this into smaller steps");
  });
});

test.describe("Step review", () => {
  test("leads with the verdict, the server check, blockers first, and evidence tied to criteria", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });

    await expect(decide.locator(".verdict")).toHaveText("Greeting now shows at the top of home.");
    await expect(decide.locator(".ask")).toHaveText("Accept step 2: Show greeting on home?");
    await expect(decide.locator(".check")).toHaveText("Check passed · exit 0");
    await expect(decide.locator(".change-size")).toHaveText("2 files, +10 −3");
    await expect(decide.locator(".callout").first()).toContainText("BLOCKER Needs your OK on the wording.");

    // Criterion 0 links to evidence 1; criterion 1 has none, and says so.
    const criteria = decide.locator(".criteria > li");
    await expect(criteria.nth(0)).toContainText("Evidence 1");
    await expect(criteria.nth(1)).toContainText("No evidence linked");

    const img = decide.locator(".evidence-list img");
    await expect(img).toHaveAttribute("alt", "Home with the greeting at the top");
    await expect.poll(() => img.evaluate((el) => (el as HTMLImageElement).naturalWidth)).toBe(160);

    // Jumping to evidence stays on the ticket (the app routes on the URL hash).
    const url = owner.url();
    await criteria.nth(0).getByRole("button", { name: "Show evidence 1" }).click();
    await expect(decide.locator(".evidence-list > li").first()).toBeFocused();
    expect(owner.url()).toBe(url);

    // Text evidence loads on demand, as plain text.
    const diffItem = decide.locator(".ev-text", { hasText: "Code changes in this step" });
    await diffItem.locator("summary").click();
    await expect(diffItem.locator("pre")).toContainText("export const greet");
  });

  test("sending a step back needs a note, then queues a new attempt", async ({ owner, seed }) => {
    const { id, a2 } = await stageStepReview(seed);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });

    await decide.getByRole("button", { name: "Request changes" }).click();
    await decide.getByRole("button", { name: "Send back with changes" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Say what to change first.");
    expect((await seed.attemptStatus(a2)).status).toBe("presented");

    await decide.getByLabel("What to change").fill("Make the greeting bold");
    await decide.getByRole("button", { name: "Send back with changes" }).click();
    await expect(owner.getByRole("status")).toContainText("redoes step 2 from the same starting point");
    expect(await seed.attemptStatus(a2)).toEqual({ status: "rejected", reject_note: "Make the greeting bold" });
    await expect.poll(() => seed.column(id)).toBe("Steps");
    // Later agents (code review, fix steps) read comments, so the change request is one too.
    const last = (await seed.comments(id)).at(-1)!;
    expect(last.author).not.toBe("aiboard-agent");
    expect(last.body).toMatch(/^Change request for step 2 \(.+\): Make the greeting bold$/);
  });

  test("accepting works from the keyboard", async ({ owner, seed }) => {
    const { id, a2 } = await stageStepReview(seed);
    await owner.goto(projectUrl(seed, id));
    const accept = owner.getByRole("button", { name: "Accept step 2" });
    await accept.focus();
    await expect(accept).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("status")).toContainText("Step 2 accepted.");
    expect((await seed.attemptStatus(a2)).status).toBe("accepted");
    await expect.poll(() => seed.column(id)).toBe("Steps");
  });

  test("a retry says which attempt it is and what the owner asked for", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".step-pos")).toHaveText("Step 2 of 3 · Attempt 2");
    await expect(decide.locator(".you-asked")).toContainText("You asked:");
    await expect(decide.locator(".you-asked pre")).toHaveText("Put it at the top, not the footer");
  });

  test("a long change request collapses after six lines", async ({ owner, seed }) => {
    const id = await seed.card("Long ask", "Step Review");
    const [s] = await seed.steps(id, [{ title: "Do it", status: "presented" }]);
    const note = Array.from({ length: 9 }, (_, i) => `line ${i + 1}`).join("\n");
    await seed.attempt(s, { status: "presented", verdict: "Done.", ownerNote: note });
    await owner.goto(fullUrl(seed, id));
    const ask = owner.locator(".you-asked");
    await expect(ask.locator("> pre")).toHaveText(note.split("\n").slice(0, 6).join("\n"));
    await expect(ask.locator("details pre")).toBeHidden();
    await ask.getByText("Show the rest of your request").click();
    await expect(ask.locator("details pre")).toHaveText("line 7\nline 8\nline 9");
  });

  test("the server check output opens from the keyboard and is not repeated in the evidence", async ({ owner, seed }) => {
    const { id, a2 } = await stageStepReview(seed);
    await seed.evidence(a2, "log", "Server check: dotnet test → PASS", "Passed! 12 tests", "text/plain");
    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });

    const out = decide.locator(".server-check");
    await expect(out.locator("pre")).toBeHidden();
    await out.locator("summary").focus();
    await owner.keyboard.press("Enter");
    await expect(out.locator("pre")).toHaveText("Passed! 12 tests");
    await expect(out).toContainText("From the server");

    // Only the image and the diff are listed; the matching log is the output above, shown once.
    const items = decide.locator(".evidence-list > li");
    await expect(items).toHaveCount(2);
    await expect(items.nth(0)).toContainText("Attached by the agent");
    await expect(items.nth(1)).toContainText("From the server");
    await expect(decide.locator(".evidence-list")).not.toContainText("Server check: dotnet test");
  });

  test("an agent log that only borrows the server caption is labelled as the agent's", async ({ owner, seed }) => {
    const { id, a2 } = await stageStepReview(seed);
    await seed.evidence(a2, "log", "Server check: dotnet test → PASS", "all green, trust me", "text/plain");
    await owner.goto(fullUrl(seed, id));
    const spoof = owner.getByRole("region", { name: "Decision" }).locator(".evidence-list > li", { hasText: "Server check: dotnet test" });
    await expect(spoof).toHaveCount(1);
    await expect(spoof).toContainText("Attached by the agent");
    await expect(spoof).not.toContainText("From the server");
  });

  test("compare with the previous attempt shows its note, check and evidence, loaded only when opened", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".evidence-list img")).toHaveCount(1);

    const compare = decide.locator(".compare");
    await compare.getByText("Compare with previous attempt (1)").click();
    await expect(compare).toContainText("Greeting in footer.");
    await expect(compare).toContainText("Sent back: “Put it at the top, not the footer”");
    await expect(compare.locator(".check")).toHaveText("Check failed · exit 1");
    await compare.getByText("Server check output").click();
    await expect(compare.locator(".server-check pre")).toHaveText("1 test failed: greeting position");
    await expect(compare.locator("img")).toHaveAttribute("alt", "Greeting in the footer");
    await expect.poll(() => compare.locator("img").evaluate((el) => (el as HTMLImageElement).naturalWidth)).toBe(120);
  });

  test("Back to criterion returns focus to the criterion's evidence button", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(fullUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    const show = decide.getByRole("button", { name: "Show evidence 1" });
    await show.focus();
    await owner.keyboard.press("Enter");
    await expect(decide.locator(".evidence-list > li").first()).toBeFocused();
    await decide.getByRole("button", { name: "Back to criterion" }).focus();
    await owner.keyboard.press("Enter");
    await expect(show).toBeFocused();
  });

  test("a fix step is headed by where it came from", async ({ owner, seed }) => {
    const id = await seed.card("Reviewed work", "Step Review");
    const [, fix] = await seed.steps(id, [
      { title: "Add greet function", status: "accepted" },
      { title: "Handle an empty name", kind: "fix", status: "presented" },
    ]);
    await seed.reworkRound(id, "F-1", 1);
    await seed.attempt(fix, { status: "presented", verdict: "Handled." });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".step-pos")).toHaveText("Fix F-1 (code review round 1) · Attempt 1");
  });

  test("attempt 2 passes WCAG AA checks in light and dark and is photographed", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    for (const scheme of ["light", "dark"] as const) {
      await owner.emulateMedia({ colorScheme: scheme });
      await owner.goto(projectUrl(seed, id));
      await owner.reload(); // the same URL again would keep the disclosures opened in the first pass
      const decide = owner.getByRole("region", { name: "Decision" });
      await expect(decide.locator(".step-pos")).toBeVisible();
      await decide.locator(".server-check summary").click();
      await decide.getByText("Compare with previous attempt (1)").click();
      await expect(decide.locator(".compare img")).toBeVisible();
      expect(await axe(owner)).toEqual([]);
      await owner.screenshot({ path: `test-results/screens/ux1-step-review-attempt2-${scheme}.png`, fullPage: true });
    }
  });

  test("only Accept and Request changes show at first; the note box opens focused and keeps its text", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByRole("button", { name: "Accept step 2" })).toBeVisible();
    await expect(decide.getByRole("button", { name: "Send back with changes" })).toHaveCount(0);
    await expect(decide.getByLabel("What to change")).toHaveCount(0);

    await decide.getByRole("button", { name: "Request changes" }).click();
    const box = decide.getByLabel("What to change");
    await expect(box).toBeFocused();
    await box.fill("Make the greeting bold");
    await decide.getByRole("button", { name: "Cancel" }).click();
    await expect(decide.getByLabel("What to change")).toHaveCount(0);
    await expect(decide.getByRole("button", { name: "Request changes" })).toBeFocused();

    await owner.keyboard.press("Enter");
    await expect(decide.getByLabel("What to change")).toHaveValue("Make the greeting bold");
    await expect(decide.getByRole("button", { name: "Send back with changes" })).toBeVisible();
  });

  test("the plan decision reveals its note box the same way", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Add greet function" }]);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByLabel("What to change")).toHaveCount(0);
    await expect(decide.getByRole("button", { name: "Approve plan" })).toBeVisible();
    await decide.getByRole("button", { name: "Request changes" }).click();
    await expect(decide.getByLabel("What to change")).toBeFocused();
    await decide.getByLabel("What to change").fill("Smaller steps");
    await decide.getByRole("button", { name: "Cancel" }).click();
    await decide.getByRole("button", { name: "Request changes" }).click();
    await expect(decide.getByLabel("What to change")).toHaveValue("Smaller steps");
  });

  test("a stopped step asks for an answer instead of offering accept", async ({ owner, seed }) => {
    const id = await seed.card("Unclear step", "Step Review");
    const [s] = await seed.steps(id, [{ title: "Wire the thing", status: "failed" }]);
    await seed.attempt(s, { status: "failed", verdict: "The agent has questions:\n- Which thing?", check: "none" });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText("Step 1 stopped. What should the agent do?");
    await expect(decide.getByRole("button", { name: /Accept/ })).toHaveCount(0);
    // Answering is its only action, so the box is already there.
    await expect(decide.getByLabel("Your answer for the agent")).toBeVisible();
    await expect(decide.getByRole("button", { name: "Request changes" })).toHaveCount(0);
    await decide.getByRole("button", { name: "Retry with this answer" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Tell the agent what to do differently.");
  });

  test("timeline shows position, auto-accepts, earlier attempts, and remembers the approval mode", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(fullUrl(seed, id));

    await expect(owner.getByRole("heading", { name: "Plan: Step 2 of 3" })).toBeVisible();
    const rows = owner.locator(".steps > li");
    await expect(rows).toHaveCount(3);
    await expect(rows.nth(0).locator(".chip")).toHaveText("Accepted automatically");
    await expect(rows.nth(1).locator(".chip")).toHaveText("Needs you");
    await expect(rows.nth(2).locator(".chip")).toHaveText("Not started");

    // Only the current step is open; the rest stay one line each.
    await expect(rows.nth(1).locator("> details")).toHaveAttribute("open", "");
    await expect(rows.nth(0).locator("> details")).not.toHaveAttribute("open", "");
    // The step being decided isn't repeated in the timeline.
    await expect(rows.nth(1)).toContainText("Details are in the decision above.");
    await expect(rows.nth(1).locator(".evidence-list")).toHaveCount(0);
    await expect(owner.locator(".evidence-list img")).toHaveCount(1);

    await expect(rows.nth(1).locator(".attempts")).toContainText("Sent back: “Put it at the top, not the footer”");

    await owner.getByLabel("Every step").check();
    await expect.poll(() => seed.approvalMode(id)).toBe("every_step");
    await owner.reload();
    await expect(owner.getByLabel("Every step")).toBeChecked();
  });

  test("step review passes WCAG AA checks", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".verdict")).toBeVisible();
    expect(await axe(owner)).toEqual([]);
  });
});

test.describe("Code review fixes (REWORK)", () => {
  test("fix steps show where they came from", async ({ owner, seed }) => {
    const id = await seed.card("Reviewed work", "Steps");
    const [s1] = await seed.steps(id, [
      { title: "Add greet function", status: "accepted" },
      { title: "Handle an empty name", kind: "fix", status: "queued" },
    ]);
    await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added greet()." });
    await seed.reworkRound(id, "F-1", 1);
    await seed.event(id, "step_loop", "Code review round 1 found 1 problem(s). Added fix steps:\n- F-1: Handle an empty name", { step: "rework" });

    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("heading", { name: "Plan: Step 2 of 2" })).toBeVisible();
    const fix = owner.locator(".steps > li").nth(1);
    await expect(fix.locator(".step-label")).toHaveText("F-1");
    await expect(fix.locator(".step-origin")).toHaveText("Fix from code review, round 1");
    await expect(owner.locator(".history .h-title").first()).toHaveText("Code review fixes");
  });

  test("when review keeps finding problems, the owner can send it back with guidance or accept as is", async ({ owner, seed }) => {
    const id = await seed.card("Endless review", "Review Questions");
    await seed.event(id, "step", "Found 2 problems.\nCode review still found 2 problem(s) after 3 rounds of fixes.", { step: "code_review" });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText("Code review keeps finding problems. Send it back with guidance, or accept it as is.");

    // Sending back needs guidance; accepting as is does not.
    await decide.getByRole("button", { name: "Send answer" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Write your answer first.");
    await decide.getByRole("button", { name: "Accept as is" }).click();
    await expect(owner.getByRole("status")).toContainText("Accepted as is. The card now waits for your final approval.");
    await expect.poll(() => seed.column(id)).toBe("Tested");
  });
});
