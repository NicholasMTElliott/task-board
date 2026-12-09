import { test, expect, projectUrl, fullUrl, axe, type Seed } from "./fixtures";
import type { Page } from "@playwright/test";
import { settled } from "./ux";

/** The e2e API runs workflow.steps.json, which has no dependencyPolicy: the worker does not wait for prerequisites. */

async function stepReviewCard(seed: Seed, title: string): Promise<string> {
  const id = await seed.card(title, "Step Review");
  const [s] = await seed.steps(id, [{ title: "Add greeting", status: "presented" }]);
  await seed.attempt(s, { status: "presented", verdict: "Greeting shows." });
  return id;
}

/** The card detail with the policy switched on, as a workflow with a dependencyPolicy would return it. */
async function enforce(page: Page, project: string, card: string, holdsAt: string[]) {
  await page.route(`**/api/projects/${project}/cards/${card}`, async (route) => {
    const res = await route.fetch();
    const json = await res.json();
    json.dependencyGate = { enforced: true, holdsAt };
    await route.fulfill({ response: res, json });
  });
}

test.describe("Dependency note: one honest statement of what the card waits on", () => {
  test("a satisfied prerequisite is not shown", async ({ owner, seed }) => {
    const done = await seed.card("Import DB", "Done");
    const id = await seed.card("Import tool", "Designed");
    await seed.depend(id, done);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("region", { name: "Decision" })).toBeVisible();
    await expect(owner.locator(".dependency-note")).toHaveCount(0);
    await expect(owner.getByText("BLOCKER")).toHaveCount(0);
  });

  test("an unsatisfied prerequisite shows once, above a generic decision, saying what is available on it", async ({ owner, seed }) => {
    const blocker = await seed.card("Import DB", "Tested");
    const id = await seed.card("Import tool", "Designed");
    await seed.depend(id, blocker);
    await owner.goto(projectUrl(seed, id));
    const note = owner.locator(".dependency-note");
    await expect(note).toHaveCount(1);
    // "Depends on" is a heading line above the list; the caveat is its own paragraph below it.
    await expect(note.locator("p").first()).toHaveText("Depends on");
    await expect(note.locator("p").last()).toHaveText("Agents don't wait for these prerequisites on this board.");
    const [head, list, caveat] = await Promise.all([
      note.locator("p").first().boundingBox(), note.locator("ul").boundingBox(), note.locator("p").last().boundingBox()]);
    expect(head!.y).toBeLessThan(list!.y);
    expect(list!.y).toBeLessThan(caveat!.y);
    await expect(note.locator("li")).toHaveText(`#${blocker} Import DB is in Tested: needs you: Approve and merge?`);
    // Above the decision, not below it.
    const [n, d] = await Promise.all([note.boundingBox(), owner.getByRole("region", { name: "Decision" }).boundingBox()]);
    expect(n!.y).toBeLessThan(d!.y);
    await owner.screenshot({ path: "test-results/screens/ux1-dependency-note.png", fullPage: true });

    // The link opens the prerequisite.
    await note.getByRole("link", { name: `#${blocker} Import DB` }).click();
    await expect(owner.locator("h1")).toContainText("Import DB");
  });

  test("beside a question decision it still shows once", async ({ owner, seed }) => {
    const blocker = await seed.card("Import DB", "Backlog");
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [{ question: "Which database?" }], { returnColumn: "Ready for Design" });
    await seed.depend(id, blocker);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("region", { name: "Decision" })).toBeVisible();
    await expect(owner.locator(".dependency-note")).toHaveCount(1);
    await expect(owner.locator(".dependency-note li")).toContainText("is in Backlog: not started");
  });

  test("beside a step decision it shows once", async ({ owner, seed }) => {
    const blocker = await seed.card("Import DB", "Ready for Design");
    const id = await stepReviewCard(seed, "Import tool");
    await seed.depend(id, blocker);
    await owner.goto(fullUrl(seed, id)); // the "Step 1 of 1" heading is the full card's step decision
    await expect(owner.getByRole("heading", { name: /Step 1 of 1/ })).toBeVisible();
    await expect(owner.locator(".dependency-note")).toHaveCount(1);
    await expect(owner.locator(".dependency-note li")).toContainText("is in Ready for Design: waiting for an agent");
  });

  test("a prerequisite an agent is working on says so; with no decision the note sits under the header", async ({ owner, seed }) => {
    const blocker = await seed.card("Import DB", "Ready for Design");
    await seed.claim(blocker);
    const id = await seed.card("Import tool", "Ready for Design");
    await seed.depend(id, blocker);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByRole("region", { name: "Decision" })).toHaveCount(0);
    await expect(owner.locator(".dependency-note")).toHaveCount(1);
    await expect(owner.locator(".dependency-note li")).toContainText("is in Ready for Design: an agent is working on it");
  });

  test("when the workflow enforces the policy the note is a BLOCKER that names where agents stop", async ({ owner, seed }) => {
    const blocker = await seed.card("Import DB", "Tested");
    const id = await seed.card("Import tool", "Designed");
    await seed.depend(id, blocker);
    await enforce(owner, seed.project, id, ["Ready for Implementation"]);
    await owner.goto(projectUrl(seed, id));
    const note = owner.locator(".dependency-note");
    await expect(note).toHaveCount(1);
    await expect(note.locator("p").first()).toHaveText("BLOCKER Agents won't run Ready for Implementation until these are done.");
    await expect(note).not.toContainText("Agents don't wait");
  });

  for (const scheme of ["light", "dark"] as const) {
    for (const enforced of [false, true]) {
      test(`the note passes WCAG AA checks in ${scheme} mode (${enforced ? "enforced" : "not enforced"})`, async ({ owner, seed }) => {
        const blocker = await seed.card("Import DB", "Tested");
        const id = await seed.card("Import tool", "Designed");
        await seed.depend(id, blocker);
        if (enforced) await enforce(owner, seed.project, id, ["Ready for Implementation"]);
        await owner.emulateMedia({ colorScheme: scheme });
        await owner.goto(projectUrl(seed, id));
        await expect(owner.locator(".dependency-note")).toHaveCount(1);
        expect(await axe(owner)).toEqual([]);
      });
    }
  }

  test("keyboard: Tab reaches the prerequisite link and Enter opens it", async ({ owner, seed }) => {
    const blocker = await seed.card("Import DB", "Tested");
    const id = await seed.card("Import tool", "Designed");
    await seed.depend(id, blocker);
    await owner.goto(projectUrl(seed, id));
    await owner.locator(".dependency-note a").focus();
    await expect(owner.locator(".dependency-note a")).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner.locator("h1")).toContainText("Import DB");
  });

  test("phone: the note fits the screen @phone", async ({ owner, seed }) => {
    const blocker = await seed.card("A prerequisite with a rather long title that has to wrap on a narrow screen", "Tested");
    const id = await seed.card("Import tool", "Designed");
    await seed.depend(id, blocker);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".dependency-note")).toBeVisible();
    await settled(owner);
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
  });
});
