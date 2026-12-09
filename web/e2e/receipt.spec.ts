import { test, expect, projectUrl, axe, type Seed } from "./fixtures";
import { killLive } from "./ux";

// After a decision on the ticket page the receipt stays, "Review next" is focused, and nothing
// moves the owner on by itself.

/** A card at step review (step 2 of 3 waiting), plus two more cards that need the owner. */
async function stageQueue(seed: Seed) {
  const id = await seed.card("Greeting feature", "Step Review", { priority: "P2" });
  await seed.contract(id, "approved");
  const [s1, s2] = await seed.steps(id, [
    { title: "Add greet function", status: "accepted" },
    { title: "Show greeting on home", needsOwner: true, status: "presented" },
    { title: "Document greeting", status: "queued", check: null },
  ]);
  await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added greet()." });
  await seed.attempt(s2, { status: "presented", verdict: "Greeting shows at the top." });
  const first = await seed.card("Approve the importer", "Tested", { priority: "P1" });
  const second = await seed.card("Approve the exporter", "Tested", { priority: "P3" });
  return { id, first, second };
}

test.describe("Receipt and Review next", () => {
  test("accepting a step keeps the receipt, focuses Review next and does not navigate", async ({ owner, seed }) => {
    const { id, first } = await stageQueue(seed);
    await owner.goto(projectUrl(seed, id));
    const url = owner.url();
    await owner.getByRole("button", { name: "Accept step 2" }).click();

    await expect(owner.getByRole("status")).toContainText("Step 2 accepted.");
    const next = owner.getByRole("link", { name: /^Review next:/ });
    await expect(next).toHaveText(`Review next: #${first} Approve the importer`);
    await expect(next).toBeFocused();
    expect(owner.url()).toBe(url);
    await expect(owner.getByRole("region", { name: "Decision" })).toHaveCount(0);
    await expect(owner.getByRole("link", { name: "Back to inbox" })).toBeVisible();
    await owner.screenshot({ path: "test-results/screens/ux1-receipt-review-next.png", fullPage: true });

    expect(await axe(owner)).toEqual([]);
    await owner.emulateMedia({ colorScheme: "dark" });
    expect(await axe(owner)).toEqual([]);
  });

  test("Enter on Review next opens that ticket with its heading focused", async ({ owner, seed }) => {
    const { id, first } = await stageQueue(seed);
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Accept step 2" }).click();
    await expect(owner.getByRole("link", { name: /^Review next:/ })).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner.locator("h1")).toContainText("Approve the importer");
    await expect(owner.locator("h1")).toBeFocused();
    expect(owner.url()).toContain(`/c/${first}`);
  });

  test("answering questions behaves the same way", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [{ header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }] }],
      { returnColumn: "Ready for Design" });
    const other = await seed.card("Approve the exporter", "Tested");
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("radio", { name: "Postgres" }).check();
    await owner.getByRole("button", { name: "Send answer" }).click();
    await expect(owner.getByRole("status")).toContainText("Answers sent.");
    const next = owner.getByRole("link", { name: /^Review next:/ });
    await expect(next).toHaveText(`Review next: #${other} Approve the exporter`);
    await expect(next).toBeFocused();
  });

  test("an empty queue says so and focuses Back to inbox", async ({ owner, seed }) => {
    const id = await seed.card("Greeter CLI", "Designed");
    await seed.event(id, "step", "Design: add a CLI.", { step: "create_design", state: "Ready for Design", outcome: "COMPLETE" });
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Approve, plan the steps" }).click();
    await expect(owner.getByRole("status")).toContainText("Design approved.");
    const back = owner.getByRole("link", { name: "Back to inbox" });
    await expect(back).toBeFocused();
    await expect(owner.locator(".receipt")).toContainText("Nothing else needs you right now.");
    await owner.screenshot({ path: "test-results/screens/ux1-receipt-empty.png", fullPage: true });
    expect(await axe(owner)).toEqual([]);
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("heading", { name: "Waiting on you" })).toBeVisible();
  });

  test("a poll keeps focus on the same link and updates its target in place", async ({ owner, seed }) => {
    const { id, first } = await stageQueue(seed);
    await killLive(owner); await owner.clock.install();
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Accept step 2" }).click();
    const next = owner.getByRole("link", { name: /^Review next:/ });
    await expect(next).toBeFocused();
    await expect(next).toContainText(`#${first}`);

    const failed = await seed.card("Broken import", "Error"); // outranks everything: a failed run comes first
    await owner.clock.runFor(10_500);
    await expect(next).toContainText(`#${failed} Broken import`);
    await expect(next).toBeFocused();

    await seed.moveCard(failed, "Done");
    await seed.moveCard(first, "Done");
    await seed.moveCard(String(Number(first) + 1), "Done");
    await owner.clock.runFor(10_500);
    const back = owner.getByRole("link", { name: "Back to inbox" });
    await expect(back).toBeFocused(); // the same node: its text switched in place
    await expect(owner.locator(".receipt")).toContainText("Nothing else needs you right now.");
  });

  test("phone: Review next is on screen after a decision @phone", async ({ owner, seed }) => {
    const { id } = await stageQueue(seed);
    await owner.goto(projectUrl(seed, id));
    await owner.getByRole("button", { name: "Accept step 2" }).click();
    const next = owner.getByRole("link", { name: /^Review next:/ });
    await expect(next).toBeInViewport();
    await expect(next).toBeFocused();
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
    await owner.screenshot({ path: "test-results/screens/ux1-receipt-phone.png", fullPage: true });
  });
});
