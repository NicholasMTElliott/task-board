import { test, expect, projectUrl, fullUrl, axe } from "./fixtures";

test.describe("Ticket: decide in one place", () => {
  test("answering questions needs an answer, then shows a receipt and moves the card", async ({ owner, seed }) => {
    const id = await seed.card("Clarify scope", "Design Questions");
    await seed.event(id, "step", "senior_engineer in Ready for Design (Cairns on HOST):\n## Agent Complete\nWhich database should this use?\nPostgres is already running.", { step: "create_design", state: "Ready for Design", outcome: "NEEDS_INFO" });

    await owner.goto(fullUrl(seed, id)); // the verdict line and the history are the full card's
    const decide = owner.getByRole("region", { name: "Decision" });
    // Verdict first: the agent's own words, routing boilerplate stripped.
    await expect(decide.locator(".verdict")).toHaveText("Which database should this use?");

    await decide.getByRole("button", { name: "Send answer" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Write your answer first.");
    expect(await seed.column(id)).toBe("Design Questions");

    await decide.getByLabel("Your answer").fill("Use Postgres.");
    await decide.getByRole("button", { name: "Send answer" }).click();
    await expect(owner.getByRole("status")).toContainText("Answer sent. Queued for design.");
    await expect.poll(() => seed.column(id)).toBe("Ready for Design");
    await expect(owner.locator(".history")).toContainText("Use Postgres.");
  });

  test("a draft note stays with its card when following the parent link", async ({ owner, seed }) => {
    const parent = await seed.card("Parent story", "Design Questions", { type: "story" });
    const child = await seed.card("Child task", "Design Questions", { parent });
    await owner.goto(projectUrl(seed, child));
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByLabel("Your answer").fill("Only for the child.");

    await owner.getByRole("link", { name: `#${parent} Parent story` }).click();
    await expect(owner.locator("h1")).toContainText("Parent story");
    await expect(owner.getByRole("region", { name: "Decision" }).getByLabel("Your answer")).toHaveValue("");
    await owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Send answer" }).click();
    await expect(owner.getByRole("alert")).toHaveText("Write your answer first."); // nothing posted to the parent
    expect(await seed.comments(parent)).toEqual([]);
  });

  test("agent text is shown as text, never run as HTML", async ({ owner, seed }) => {
    const id = await seed.card("Injection", "Tested");
    await seed.event(id, "step", 'All good <img src=x onerror="window.pwned=1"> <!-- hidden -->', { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE" });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".verdict")).toContainText('<img src=x onerror="window.pwned=1">');
    await expect(owner.locator(".verdict")).toContainText("<!-- hidden -->");
    expect(await owner.evaluate(() => (window as unknown as { pwned?: number }).pwned)).toBeUndefined();
    await expect(owner.locator(".ticket img")).toHaveCount(0);
  });

  const MERGED = "a1b2c3d4e5f6a7b8c9d0a1b2c3d4e5f6a7b8c9d0";

  test("a step card shows the merge recorded for its accepted tip, with both commits", async ({ owner, seed }) => {
    const id = await seed.card("Shipped", "Done");
    const [s] = await seed.steps(id, [{ title: "Add greeting", status: "accepted" }]);
    const tip = await seed.commitSha(await seed.attempt(s, { status: "accepted", verdict: "Added greet()." }));
    await seed.receipt(id, { sha: MERGED, expected: tip });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".outcome")).toHaveText(
      `Done. Merge recorded on mainline: commit ${MERGED.slice(0, 12)} (accepted step tip ${tip.slice(0, 12)}).`);
    await expect(owner.locator("details.history-wrap")).not.toHaveAttribute("open", "");
    await expect(owner.getByRole("region", { name: "Decision" })).toHaveCount(0);
    await owner.screenshot({ path: "test-results/screens/ux1-done-receipt.png", fullPage: true });
  });

  test("a receipt for older work is not shown as the merge of the accepted work", async ({ owner, seed }) => {
    const id = await seed.card("Reworked", "Done");
    const [s] = await seed.steps(id, [{ title: "Add greeting", status: "accepted" }]);
    await seed.attempt(s, { status: "accepted", verdict: "Added greet()." });
    await seed.receipt(id, { sha: MERGED, expected: "f".repeat(40) });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".outcome")).toHaveText("Done · merge receipt unavailable (the receipt is for older work).");
    expect(await axe(owner)).toEqual([]);
  });

  test("a classic card without steps shows the merge commit; a person's comment cannot set it", async ({ owner, seed }) => {
    const id = await seed.card("Classic", "Done");
    await seed.comment(id, "Looks like this was merged into mainline already.");
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".outcome")).toHaveText("Done.");
    await seed.event(id, "run", "## Merge Result\n\nMerge finished.", { state: "Approved", outcome: "result", runId: "r-merge" });
    await owner.reload();
    await expect(owner.locator(".outcome")).toHaveText("Done · merge receipt unavailable (no receipt recorded).");
    await owner.screenshot({ path: "test-results/screens/ux1-done-no-receipt.png", fullPage: true });
    await seed.receipt(id, { sha: MERGED });
    await owner.reload();
    await expect(owner.locator(".outcome")).toHaveText(`Done. Merge recorded on mainline: commit ${MERGED.slice(0, 12)}.`);
    expect(await axe(owner)).toEqual([]);
  });

  test("agent text that says it merged changes nothing", async ({ owner, seed }) => {
    const id = await seed.card("Chatty", "Done");
    await seed.event(id, "step", "Merge complete: merged into mainline.", { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE" });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".outcome")).toHaveText("Done.");
  });

  for (const scheme of ["light", "dark"] as const) {
    test(`the Done receipt passes WCAG AA checks in ${scheme} mode`, async ({ owner, seed }) => {
      const id = await seed.card("Shipped", "Done");
      await seed.receipt(id, { sha: MERGED });
      await owner.emulateMedia({ colorScheme: scheme });
      await owner.goto(projectUrl(seed, id));
      await expect(owner.locator(".outcome")).toContainText("Merge recorded on mainline");
      expect(await axe(owner)).toEqual([]);
    });
  }

  test("ticket passes WCAG AA checks", async ({ owner, seed }) => {
    const id = await seed.card("Approve me", "Tested");
    await seed.event(id, "step", "All checks pass.", { step: "code_review", state: "Ready for Code Review", outcome: "COMPLETE" });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".verdict")).toBeVisible();
    expect(await axe(owner)).toEqual([]);
  });
});

test.describe("Ticket: actions follow the workflow", () => {
  test("approving a design in the step workflow goes to planning, not straight to building", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await seed.event(id, "step", "Design: add a CLI in src/cli.js.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText("Approve the design?");
    await expect(decide.getByRole("button", { name: "Approve, start building" })).toHaveCount(0);
    await decide.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.getByRole("status")).toContainText("Design approved. An agent now splits the work into small steps");
    await expect.poll(() => seed.column(id)).toBe("Ready for Contract");
  });

  test("a story at Designed can still be approved when the workflow has no tasking column", async ({ owner, seed }) => {
    const id = await seed.card("Greeter feature", "Designed", { type: "story" });
    await seed.event(id, "step", "Design: a greeter feature.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await owner.goto(projectUrl(seed, id));
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.locator(".ask")).toHaveText("Approve the design?");
    await expect(decide.getByRole("button", { name: "Approve, split into tasks" })).toHaveCount(0);
    await expect(decide.getByRole("button", { name: "Redo design" })).toBeVisible();
    expect(await axe(owner)).toEqual([]);
    await decide.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect.poll(() => seed.column(id)).toBe("Ready for Contract");
  });
});
