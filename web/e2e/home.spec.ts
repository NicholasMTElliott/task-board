import { test, expect, projectUrl, axe } from "./fixtures";

test.describe("Home: bottom line first", () => {
  test("ranks what needs the owner: failures, questions, step reviews, then approvals by priority", async ({ owner, seed }) => {
    const approveLow = await seed.card("Approve low priority", "Tested", { priority: "P2" });
    const approveHigh = await seed.card("Approve high priority", "Tested", { priority: "P0" });
    const step = await seed.card("Check a step", "Step Review");
    const question = await seed.card("Agent has a question", "Design Questions");
    const failed = await seed.card("Run blew up", "Error");
    await seed.card("Being built", "Running Step");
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
    await expect(owner.locator(".lane-agents")).toContainText("Being built");
    await expect(owner.locator(".lane-backlog")).toContainText("Someday");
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
