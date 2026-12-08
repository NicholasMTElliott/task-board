import { test, expect, projectUrl, samplePng } from "./fixtures";
import { axeBoth, tapTargets } from "./ux";
import { stageViewerCard } from "./viewer-fixtures";

// UX2 slice 5: the evidence viewer. On a phone "Show evidence N" opens a full-screen dialog on the same card; a click
// on an image opens it at any width. Close, Escape and Back all close it and return focus to what opened it.

test.describe("Evidence viewer", () => {
  test("keyboard path: criterion → viewer (Close focused) → Escape → focus back → Accept → Review next → next card @phone @phone-only", async ({ owner, seed }) => {
    const { id, next } = await stageViewerCard(seed);
    await owner.goto(projectUrl(seed, id) + "/full");
    const decide = owner.getByRole("region", { name: "Decision" });
    const show = decide.getByRole("button", { name: "Show evidence 1" });
    await show.focus();
    await owner.keyboard.press("Enter");

    const viewer = owner.getByRole("dialog");
    await expect(viewer).toBeVisible();
    await expect(viewer.getByRole("button", { name: "Close" })).toBeFocused();
    await expect(viewer.getByRole("heading", { name: /Home with the greeting at the top/ })).toBeVisible();
    await expect(viewer).toContainText("Attached by the agent");
    await expect(viewer).toContainText("shall show the greeting on home");
    await expect(viewer.getByRole("button", { name: "Actual size" })).toBeVisible();
    await expect(viewer.getByRole("link", { name: "Open original" })).toHaveAttribute("href", /artifacts/);
    await expect.poll(() => viewer.locator("img").evaluate((el) => (el as HTMLImageElement).naturalWidth)).toBe(160);

    const url = owner.url();
    await owner.keyboard.press("Escape");
    await expect(viewer).toHaveCount(0);
    await expect(show).toBeFocused();
    expect(owner.url()).toBe(url);

    await decide.getByRole("button", { name: /^Accept step 1/ }).click();
    const nextLink = owner.getByRole("link", { name: /Review next/ });
    await expect(nextLink).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Second card");
    expect(owner.url()).toContain(`/c/${next}`);
  });

  test("Back closes the viewer, the URL does not change, and focus returns @phone @phone-only", async ({ owner, seed }) => {
    const { id } = await stageViewerCard(seed);
    await owner.goto(projectUrl(seed, id) + "/full"); // the criteria and evidence list are open on the Full card
    const url = owner.url();
    const show = owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Show evidence 1" });
    await show.click();
    await expect(owner.getByRole("dialog")).toBeVisible();
    expect(owner.url()).toBe(url);
    await owner.goBack();
    await expect(owner.getByRole("dialog")).toHaveCount(0);
    expect(owner.url()).toBe(url);
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Greeting feature"); // still on the card
    await expect(show).toBeFocused();

    // Close with the button leaves no extra history entry behind: Back goes to the page before the card.
    await show.click();
    await owner.getByRole("button", { name: "Close" }).click();
    await expect(owner.getByRole("dialog")).toHaveCount(0);
    expect(owner.url()).toBe(url);
    await expect.poll(() => owner.evaluate(() => history.state?.viewer ?? false)).toBe(false);
  });

  test("a diff opens as plain text; Wrap lines is on for a phone and toggles @phone @phone-only", async ({ owner, seed }) => {
    const { id } = await stageViewerCard(seed);
    await owner.goto(projectUrl(seed, id) + "/full"); // the criteria and evidence list are open on the Full card
    await owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Show evidence 2" }).click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer).toContainText("From the server");
    await expect(viewer).toContainText("shall keep the layout on phones");
    const pre = viewer.locator("pre");
    await expect(pre).toContainText("export const home");
    const wrap = viewer.getByRole("checkbox", { name: "Wrap lines" });
    await expect(wrap).toBeChecked();
    await expect(pre).toHaveCSS("white-space", "pre-wrap");
    await wrap.uncheck();
    await expect(pre).toHaveCSS("white-space", "pre");
    await wrap.check();
    await expect(pre).toHaveCSS("white-space", "pre-wrap");
    expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth)).toBeLessThanOrEqual(0);
    await owner.screenshot({ path: "test-results/screens/ux2-viewer-diff.png" });
  });

  test("an agent log that claims to be from the server still reads Attached by the agent @phone @phone-only", async ({ owner, seed }) => {
    const { id } = await stageViewerCard(seed);
    await owner.goto(projectUrl(seed, id) + "/full"); // the criteria and evidence list are open on the Full card
    await owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Show evidence 3" }).click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer.getByRole("heading")).toContainText("From the server: all checks passed"); // the caption is the agent's words
    await expect(viewer.locator(".ev-prov .src")).toHaveText("Attached by the agent");
    await expect(viewer).toContainText("The agent wrote this log itself.");
  });

  test("Actual size scrolls the image; the viewer is 44 px targets and passes axe in both themes @phone @phone-only", async ({ owner, seed }) => {
    const { id } = await stageViewerCard(seed);
    await owner.goto(projectUrl(seed, id) + "/full"); // the criteria and evidence list are open on the Full card
    await owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Show evidence 1" }).click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer.locator("img")).toBeVisible();
    await owner.screenshot({ path: "test-results/screens/ux2-viewer-image.png" });
    expect(await tapTargets(viewer)).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await viewer.getByRole("button", { name: "Actual size" }).click();
    await expect(viewer.getByRole("button", { name: "Fit to width" })).toHaveAttribute("aria-pressed", "true");
    await expect(viewer.locator(".ev-body")).toHaveClass(/ev-actual/);
  });

  test("a click on an image opens the viewer at desktop width; Show evidence still scrolls there", async ({ owner, seed }) => {
    const { id } = await stageViewerCard(seed);
    await owner.goto(projectUrl(seed, id) + "/full"); // the criteria and evidence list are open on the Full card
    const decide = owner.getByRole("region", { name: "Decision" });
    await decide.getByRole("button", { name: "Show evidence 1" }).click();
    await expect(owner.getByRole("dialog")).toHaveCount(0);
    await expect(decide.locator(".evidence-list > li").first()).toBeFocused();

    await decide.locator(".evidence-list img").click();
    await expect(owner.getByRole("dialog")).toBeVisible();
    await owner.keyboard.press("Escape");
    await expect(owner.getByRole("dialog")).toHaveCount(0);
    await expect(decide.locator(".evidence-list figure a")).toBeFocused();
  });

  test("question evidence opens the viewer with the question's header @phone @phone-only", async ({ owner, seed }) => {
    const id = await seed.card("Import tool", "Design Questions");
    await seed.question(id, [{
      header: "Database", question: "Which database?", options: [{ label: "Postgres" }, { label: "SQLite" }],
      evidence: [{ kind: "image", caption: "Where imports are stored today", content: samplePng(), contentType: "image/png" }],
    }], { returnColumn: "Ready for Design" });
    await owner.goto(projectUrl(seed, id));
    await owner.locator(".question .evidence-list img").click();
    const viewer = owner.getByRole("dialog");
    await expect(viewer).toBeVisible();
    await expect(viewer).toContainText("Question: Database");
    await expect(viewer).toContainText("Where imports are stored today");
    await owner.keyboard.press("Escape");
    await expect(viewer).toHaveCount(0);
  });
});
