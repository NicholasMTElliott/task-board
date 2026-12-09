import type { Page } from "@playwright/test";
import { test, expect, projectUrl, samplePng, type Seed } from "./fixtures";
import { axeBoth, inFirstViewport, tapTargets } from "./ux";

// UX2 slice 6: a batch of questions shows how far along it is, lets the owner jump to a question, and an incomplete
// Send says which are missing and moves focus to the first of them. Every question stays on the page (D15).

async function batch(seed: Seed) {
  const id = await seed.card("Import customer records from the legacy billing exports", "Design Questions", { priority: "P1" });
  await seed.question(id, [
    { header: "Database", question: "Which database should the import use for the staged rows?",
      context: "The design says 'store imports' but not where.",
      options: [
        { label: "Postgres", description: "Use the existing board database.", pros: ["Already running"], cons: ["Tool needs the DB"], ramifications: "Adds a migration.", recommended: true },
        { label: "SQLite file", description: "A file next to the tool." },
      ],
      evidence: [{ kind: "image", caption: "Where imports are stored today", content: samplePng(), contentType: "image/png" }] },
    { header: "Formats", question: "Which file formats must the first version read?", multiSelect: true,
      options: [{ label: "CSV", description: "90% of the exports." }, { label: "JSON" }, { label: "Excel", description: "Needs a new library." }] },
    { header: "Naming", question: "What should the rejects table be called?", options: [] },
  ], { returnColumn: "Ready for Design" });
  return id;
}

async function open(page: Page, seed: Seed, id: string) {
  await page.goto(projectUrl(seed, id));
  await page.reload();
  await expect(page.getByRole("region", { name: "Decision" })).toBeVisible();
}

const fieldset = (page: Page, header: string) => page.locator("fieldset.question", { has: page.locator(".q-header", { hasText: header }) });

test.describe("Questions progress", () => {
  test("progress, jump buttons and the bar count answers, and not as a live region", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    const decide = owner.getByRole("region", { name: "Decision" });
    await expect(decide.getByText("3 questions · 0 answered")).toBeVisible();
    await expect(decide.locator(".q-progress")).not.toHaveAttribute("aria-live", /.+/);
    await expect(decide.locator("[role=status], [aria-live]")).toHaveCount(0);
    await expect(decide.locator(".decision-bar")).toContainText("0 of 3 answered");

    await decide.getByRole("radio", { name: /Postgres/ }).check();
    await expect(decide.getByText("3 questions · 1 answered")).toBeVisible();
    await expect(decide.locator(".decision-bar")).toContainText("1 of 3 answered");
    await expect(decide.getByRole("button", { name: "Database Answered" })).toBeVisible();
    await expect(decide.getByRole("button", { name: "Formats", exact: true })).toBeVisible();

    await decide.getByRole("button", { name: "Naming", exact: true }).click();
    await expect(fieldset(owner, "Naming")).toBeFocused();
    await decide.getByRole("button", { name: "Database Answered" }).click();
    await expect(fieldset(owner, "Database")).toBeFocused();
  });

  test("an incomplete Send names what is missing and focuses the first unanswered question", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /Postgres/ }).check();
    await decide.getByRole("button", { name: "Send answers" }).click();
    await expect(decide.getByRole("alert")).toHaveText("Answer Formats, Naming first.");
    await expect(fieldset(owner, "Formats")).toBeFocused();
    await owner.screenshot({ path: "test-results/screens/ux2-questions-first-missing.png" });
    expect(await seed.column(id)).toBe("Design Questions"); // nothing was sent
    await expect(decide.getByText("3 questions · 1 answered")).toBeVisible();
  });

  test("Go to unanswered moves to the first question without an answer, then the next", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("button", { name: "Go to unanswered" }).click();
    await expect(fieldset(owner, "Database")).toBeFocused();
    await decide.getByRole("radio", { name: /SQLite file/ }).check();
    await decide.getByRole("button", { name: "Go to unanswered" }).click();
    await expect(fieldset(owner, "Formats")).toBeFocused();
    await decide.getByRole("checkbox", { name: /CSV/ }).check();
    await fieldset(owner, "Naming").getByRole("textbox").fill("rejected_rows");
    await expect(decide.getByRole("button", { name: "Go to unanswered" })).toHaveCount(0); // all answered
    await expect(decide.locator(".decision-bar")).toContainText("3 of 3 answered");
  });

  test("drafts survive a reload and every question stays on the page", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /Postgres/ }).check();
    await fieldset(owner, "Naming").getByRole("textbox").fill("rejected_rows");
    await owner.reload();
    await expect(decide.getByText("3 questions · 2 answered")).toBeVisible();
    await expect(decide.locator("fieldset.question")).toHaveCount(3);
    await expect(decide.getByRole("radio", { name: /Postgres/ })).toBeChecked();
    await expect(fieldset(owner, "Naming").getByRole("textbox")).toHaveValue("rejected_rows");
  });

  test("answering everything sends once and shows the receipt", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("radio", { name: /Postgres/ }).check();
    await decide.getByRole("checkbox", { name: /CSV/ }).check();
    await fieldset(owner, "Naming").getByRole("textbox").fill("rejected_rows");
    await decide.getByRole("button", { name: "Send answers" }).click();
    await expect(owner.getByRole("status")).toContainText("Answers sent.");
    await expect.poll(() => seed.column(id)).toBe("Ready for Design");
  });

  test("a single question has no progress row", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [{ header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }] }], { returnColumn: "Ready for Design" });
    await open(owner, seed, id);
    await expect(owner.locator(".q-progress, .q-jump")).toHaveCount(0);
    await expect(owner.getByRole("button", { name: "Send answer" })).toBeVisible();
  });

  test("passes WCAG AA in light and dark", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    await owner.getByRole("radio", { name: /Postgres/ }).check();
    await owner.getByRole("button", { name: "Send answers" }).click();
    await expect(owner.getByRole("alert")).toBeVisible();
    expect(await axeBoth(owner)).toEqual([]);
  });
});

test.describe("Questions progress on a phone @phone-only", () => {
  test("the ask, the progress, the jump row and the pinned bar fit the first screen", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    await expect(owner.locator(".ticket-focus")).toBeVisible();
    await inFirstViewport(owner.getByRole("heading", { name: /The agent needs 3 answers/ }), "the ask");
    await inFirstViewport(owner.locator(".q-progress"), "the progress");
    await inFirstViewport(owner.getByRole("button", { name: "Naming", exact: true }), "the jump row");
    await inFirstViewport(owner.getByRole("button", { name: "Send answers" }), "Send answers");
    await inFirstViewport(owner.getByRole("button", { name: "Go to unanswered" }), "Go to unanswered");
    await expect(owner.locator(".decision-bar")).toHaveClass(/sticky/);
    expect(await tapTargets(owner), "controls under 44 px").toEqual([]);
  });

  test("an incomplete Send scrolls the first missing question into view, clear of the bar", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    await owner.getByRole("radio", { name: /Postgres/ }).check();
    await owner.getByRole("button", { name: "Send answers" }).click();
    await expect(fieldset(owner, "Formats")).toBeFocused();
    const r = await fieldset(owner, "Formats").evaluate((el) => {
      const b = el.getBoundingClientRect();
      const bar = document.querySelector(".decision-bar")!.getBoundingClientRect();
      return { top: b.top, barTop: bar.top };
    });
    expect(r.top).toBeGreaterThanOrEqual(0);
    expect(r.top).toBeLessThan(r.barTop);
  });

  test("while typing the bar steps aside; after the field loses focus it is back", async ({ owner, seed }) => {
    const id = await batch(seed);
    await open(owner, seed, id);
    const bar = owner.locator(".decision-bar");
    await expect(bar).toBeVisible();
    await fieldset(owner, "Naming").getByRole("textbox").focus();
    await expect(bar).toHaveClass(/away/);
    await expect(bar).toBeHidden();
    await owner.getByRole("heading", { name: /The agent needs 3 answers/ }).click();
    await owner.getByRole("button", { name: "Formats", exact: true }).focus();
    await expect(bar).toBeVisible();
  });
});
