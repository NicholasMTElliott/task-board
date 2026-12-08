import { test, expect, projectUrl, axe, samplePng, type Seed } from "./fixtures";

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

  await seed.attempt(s2, { status: "rejected", verdict: "Greeting in footer.", rejectNote: "Put it at the top, not the footer" });
  const a2 = await seed.attempt(s2, {
    status: "presented",
    verdict: "Greeting now shows at the top of home.",
    ownerNote: "Put it at the top, not the footer",
    callouts: [{ level: "NOTE", text: "Font size unchanged." }, { level: "BLOCKER", text: "Needs your OK on the wording." }],
    check: "pass",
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

    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText("Approve this plan?");
    await expect(decide.locator(".plan-sum")).toContainText("3 steps, one commit each. 1 step waits for you");
    await expect(decide.locator(".plan > li")).toHaveCount(3);
    await expect(decide.locator(".plan > li").nth(1)).toContainText("You check this");
    await expect(decide.locator(".plan > li").nth(2)).toContainText("No automatic check");

    await decide.getByRole("button", { name: "Send back with changes" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Say what to change first.");

    await decide.getByRole("button", { name: "Approve plan" }).click();
    await expect(owner.getByRole("status")).toContainText("Plan approved.");
    await expect.poll(() => seed.column(id)).toBe("Steps");
    // Once approved, the decision box gives way to the step timeline.
    await expect(owner.getByRole("heading", { name: "Plan: Step 1 of 3" })).toBeVisible();
  });

  test("sending the plan back with a note returns it to the agent", async ({ owner, seed }) => {
    const id = await seed.card("Greeting feature", "Contract Review");
    await seed.contract(id, "proposed");
    await seed.steps(id, [{ title: "Do everything at once" }]);
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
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
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });

    await expect(decide.locator(".verdict")).toHaveText("Greeting now shows at the top of home.");
    await expect(decide.locator(".ask")).toHaveText("Accept step 2: Show greeting on home?");
    await expect(decide.locator(".check")).toHaveText("Check passed");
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
    expect(last.author_kind).toBe("human");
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

  test("a stopped step asks for an answer instead of offering accept", async ({ owner, seed }) => {
    const id = await seed.card("Unclear step", "Step Review");
    const [s] = await seed.steps(id, [{ title: "Wire the thing", status: "failed" }]);
    await seed.attempt(s, { status: "failed", verdict: "The agent has questions:\n- Which thing?", check: "none" });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText("Step 1 stopped. What should the agent do?");
    await expect(decide.getByRole("button", { name: /Accept/ })).toHaveCount(0);
    await decide.getByRole("button", { name: "Retry with this answer" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Tell the agent what to do differently.");
  });

  test("timeline shows position, auto-accepts, earlier attempts, and remembers the approval mode", async ({ owner, seed }) => {
    const { id } = await stageStepReview(seed);
    await owner.goto(projectUrl(seed, id));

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
    await seed.comment(id, "<!-- aiboard-log kind:step_loop step:rework -->\nCode review round 1 found 1 problem(s). Added fix steps:\n- F-1: Handle an empty name");

    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("heading", { name: "Plan: Step 2 of 2" })).toBeVisible();
    const fix = owner.locator(".steps > li").nth(1);
    await expect(fix.locator(".step-label")).toHaveText("F-1");
    await expect(fix.locator(".step-origin")).toHaveText("Fix from code review, round 1");
    await expect(owner.locator(".history .h-title").first()).toHaveText("Code review fixes");
  });

  test("when review keeps finding problems, the owner can send it back with guidance or accept as is", async ({ owner, seed }) => {
    const id = await seed.card("Endless review", "Review Questions");
    await seed.comment(id, "<!-- aiboard-log kind:step step:code_review -->\nFound 2 problems.\nCode review still found 2 problem(s) after 3 rounds of fixes.");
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
