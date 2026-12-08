import { test, expect, projectUrl, axe } from "./fixtures";

test.describe("Home: bottom line first", () => {
  test("ranks what needs the owner: failures, questions, step reviews, then approvals by priority", async ({ owner, seed }) => {
    const approveLow = await seed.card("Approve low priority", "Tested", { priority: "P2" });
    const approveHigh = await seed.card("Approve high priority", "Tested", { priority: "P0" });
    const step = await seed.card("Check a step", "Step Review");
    const question = await seed.card("Agent has a question", "Design Questions");
    const failed = await seed.card("Run blew up", "Error");
    const building = await seed.card("Being built", "Steps");
    await seed.claim(building);
    await seed.card("Someday", "Backlog");

    await owner.goto(projectUrl(seed));
    const items = owner.locator(".decision-list .decision");
    await expect(items).toHaveCount(5);
    await expect(items.locator(".ref")).toHaveText([`#${failed}`, `#${question}`, `#${step}`, `#${approveHigh}`, `#${approveLow}`]);

    // The single most important item is visually distinct and says what to do.
    const first = owner.locator(".decision.next");
    await expect(first).toHaveCount(1);
    await expect(first).toContainText("Run failed");
    await expect(first).toContainText("The run failed.");
    await expect(items.nth(2)).toContainText("A step is ready for you to check.");

    await expect(owner.locator(".need-count")).toHaveText("5 need you");
    await expect(owner.locator(".lane-agents .row", { hasText: "Being built" }).locator(".tag")).toHaveText("Agent working · steps");
    await expect(owner.locator(".lane-backlog")).toContainText("Someday");
  });

  test("a card's kind comes from its type column", async ({ owner, seed }) => {
    await seed.card("A story", "Backlog", { type: "story" });
    await seed.card("An epic", "Backlog", { type: "epic" });
    await seed.card("A task", "Backlog");
    await seed.card("No type", "Backlog", { type: null });
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".row", { hasText: "A story" }).locator(".row-kind")).toHaveText("Story");
    await expect(owner.locator(".row", { hasText: "An epic" }).locator(".row-kind")).toHaveText("Epic");
    await expect(owner.locator(".row", { hasText: "A task" }).locator(".row-kind")).toHaveText("Task");
    await expect(owner.locator(".row", { hasText: "No type" }).locator(".row-kind")).toHaveText("Task");
  });

  test("an empty queue says so instead of looking broken", async ({ owner, seed }) => {
    await seed.card("Someday", "Backlog");
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".need-count")).toHaveText("Nothing needs you");
    await expect(owner.locator(".lane-you .empty")).toBeVisible();
  });

  test("first item opens with the keyboard", async ({ owner, seed }) => {
    const id = await seed.card("Approve me", "Tested");
    await owner.goto(projectUrl(seed));
    await owner.locator(".decision.next").focus();
    await expect(owner.locator(".decision.next")).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner).toHaveURL(new RegExp(`/c/${id}$`));
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Approve me");
  });

  test("home passes WCAG AA checks", async ({ owner, seed }) => {
    await seed.card("Approve me", "Tested", { priority: "P1" });
    await seed.card("Run blew up", "Error");
    await seed.card("Someday", "Backlog");
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".decision.next")).toBeVisible();
    expect(await axe(owner)).toEqual([]);
  });
});

test.describe("Home: step progress", () => {
  test("cards with a plan show where they are, in words and as a bar", async ({ owner, seed }) => {
    const running = await seed.card("Greeting feature", "Steps");
    await seed.claim(running);
    await seed.steps(running, [
      { title: "Add greet function", status: "accepted" },
      { title: "Show greeting on home", status: "running" },
      { title: "Document greeting" },
    ]);
    const review = await seed.card("Checkout", "Step Review");
    await seed.steps(review, [{ title: "Add cart", status: "presented", needsOwner: true }]);
    const finished = await seed.card("Login", "Ready for Code Review");
    await seed.steps(finished, [{ title: "Add form", status: "accepted" }, { title: "Add API", status: "accepted" }]);
    await seed.card("No plan yet", "Backlog");

    await owner.goto(projectUrl(seed));
    const runningRow = owner.locator(".lane-agents .row", { hasText: "Greeting feature" });
    await expect(runningRow.locator(".step-meter-text")).toHaveText("Step 2 of 3: Show greeting on home");
    await expect(runningRow.locator(".seg")).toHaveCount(3);
    await expect(runningRow.locator(".seg.done")).toHaveCount(1);
    await expect(runningRow.locator(".seg.now.running")).toHaveCount(1);

    await expect(owner.locator(".decision", { hasText: "Checkout" }).locator(".step-meter-text")).toHaveText("Step 1 of 1: Add cart");
    await expect(owner.locator(".row", { hasText: "Login" }).locator(".step-meter-text")).toHaveText("All 2 steps accepted");
    await expect(owner.locator(".row", { hasText: "No plan yet" }).locator(".step-meter")).toHaveCount(0);
    expect(await axe(owner)).toEqual([]);
  });
});
