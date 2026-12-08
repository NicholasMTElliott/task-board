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

test.describe("Home: priority and backlog", () => {
  test("tiles and rows carry the card's priority as words; cards without one have no tag", async ({ owner, seed }) => {
    const high = await seed.card("Approve high priority", "Tested", { priority: "P0" });
    await seed.card("Approve no priority", "Tested");
    await seed.card("Queued work", "Ready for Design", { priority: "P2" });
    await seed.card("Someday", "Backlog", { priority: "P3" });
    await owner.goto(projectUrl(seed));
    const tile = owner.locator(".decision", { hasText: "Approve high priority" });
    await expect(tile.locator(".prio")).toHaveText("Priority P0");
    await expect(tile.locator(".decision-where")).toContainText("Task in Tested");
    await expect(owner.locator(".decision", { hasText: "Approve no priority" }).locator(".prio")).toHaveCount(0);
    await expect(owner.locator(".row", { hasText: "Queued work" }).locator(".prio")).toHaveText("Priority P2");
    await expect(owner.locator(".row", { hasText: "Someday" }).locator(".prio")).toHaveText("Priority P3");
    await expect(owner.locator(".decision.next .ref")).toHaveText(`#${high}`);
  });

  test("more than five backlog cards collapse; New card stays first and reachable", async ({ owner, seed }) => {
    for (let i = 1; i <= 8; i++) await seed.card(`Idea ${i}`, "Backlog", i === 1 ? { priority: "P1" } : {});
    await seed.card("Approve me", "Tested", { priority: "P1" });
    await owner.goto(projectUrl(seed));
    const lane = owner.locator(".lane-backlog");
    const summary = lane.locator("summary", { hasText: "Backlog cards (8)" });
    await expect(summary).toBeVisible();
    await expect(lane.locator(".run-list")).toBeHidden();
    // New card comes before the summary and still works while the list is closed.
    const newCard = lane.getByRole("button", { name: "New card" });
    const before = await newCard.boundingBox();
    const sum = await summary.boundingBox();
    expect(before!.y).toBeLessThan(sum!.y);
    await owner.screenshot({ path: "test-results/screens/ux1-home-priority-backlog.png", fullPage: true });

    await summary.focus();
    await owner.keyboard.press("Enter");
    await expect(lane.locator(".row")).toHaveCount(8);
    await expect(lane.locator(".row", { hasText: "Idea 1" }).locator(".prio")).toHaveText("Priority P1");
    expect(await axe(owner)).toEqual([]);
  });

  test("five or fewer backlog cards are listed without a summary", async ({ owner, seed }) => {
    for (let i = 1; i <= 5; i++) await seed.card(`Idea ${i}`, "Backlog");
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".lane-backlog .row")).toHaveCount(5);
    await expect(owner.locator(".lane-backlog .row").first()).toBeVisible();
    await expect(owner.locator(".lane-backlog summary")).toHaveCount(0);
  });

  test("a backlog of many cards passes WCAG AA in dark mode", async ({ owner, seed }) => {
    for (let i = 1; i <= 7; i++) await seed.card(`Idea ${i}`, "Backlog", { priority: "P2" });
    await seed.card("Approve me", "Tested", { priority: "P1" });
    await owner.emulateMedia({ colorScheme: "dark" });
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".decision.next .prio")).toBeVisible();
    expect(await axe(owner)).toEqual([]);
  });

  test("New card asks for a Card type, with Task selected", async ({ owner, seed }) => {
    await owner.goto(projectUrl(seed));
    await owner.getByRole("button", { name: "New card" }).click();
    const group = owner.getByRole("group", { name: "Card type" });
    await expect(group).toBeVisible();
    await expect(group.getByRole("radio", { name: /^Task/ })).toBeChecked();
    await expect(owner.getByRole("group", { name: "Size" })).toHaveCount(0);
    expect(await axe(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/ux1-new-card.png", fullPage: true });
  });
});

test.describe("Ticket head", () => {
  test("says the kind, priority and estimate when the card has them", async ({ owner, seed }) => {
    const rich = await seed.card("Rich card", "Tested", { priority: "P1", estimate: 3 });
    const plain = await seed.card("Plain card", "Tested");
    await owner.goto(projectUrl(seed, rich));
    await expect(owner.locator(".ticket-head .where")).toHaveText("Task · P1 · Estimate 3 · in Tested");
    await owner.goto(projectUrl(seed, plain));
    await expect(owner.locator(".ticket-head .where")).toHaveText("Task in Tested");
  });
});
