import { test, expect, projectUrl, fullUrl, axe, samplePng } from "./fixtures";
import { inFirstViewport, settled, tapTargets } from "./ux";

test.describe("Theme and layout", () => {
  test("dark mode follows the OS and keeps AA contrast", async ({ owner, seed }) => {
    const id = await seed.card("Check a step", "Step Review");
    const [s] = await seed.steps(id, [{ title: "Show greeting", needsOwner: true, status: "presented" }]);
    const a = await seed.attempt(s, { status: "presented", verdict: "Greeting shows.", callouts: [{ level: "BLOCKER", text: "Wording?" }] });
    await seed.evidence(a, "image", "Home", samplePng(), "image/png", 0);

    await owner.emulateMedia({ colorScheme: "dark" });
    await owner.goto(projectUrl(seed));
    await expect(owner.locator("html")).toHaveCSS("background-color", "rgb(17, 24, 39)");
    expect(await axe(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/home-dark.png", fullPage: true });

    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".verdict")).toBeVisible();
    expect(await axe(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/step-review-dark.png", fullPage: true });
  });

  test("light mode screenshots for review", async ({ owner, seed }) => {
    const id = await seed.card("Check a step", "Step Review");
    await seed.card("Approve me", "Tested", { priority: "P1" });
    const [s1, s2] = await seed.steps(id, [{ title: "Add greet", status: "accepted" }, { title: "Show greeting", needsOwner: true, status: "presented" }]);
    await seed.attempt(s1, { status: "accepted", autoAccepted: true, verdict: "Added greet()." });
    const a = await seed.attempt(s2, { status: "presented", verdict: "Greeting shows at the top.", callouts: [{ level: "CAUTION", text: "Font unchanged." }] });
    await seed.evidence(a, "image", "Home with greeting", samplePng(), "image/png", 0);

    await owner.emulateMedia({ colorScheme: "light" });
    await owner.goto(projectUrl(seed));
    await expect(owner.locator(".decision.next")).toBeVisible();
    await owner.screenshot({ path: "test-results/screens/home-light.png", fullPage: true });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".verdict")).toBeVisible();
    await owner.screenshot({ path: "test-results/screens/step-review-light.png", fullPage: true });
  });

  test("phone: no sideways scrolling and the main action is reachable @phone", async ({ owner, seed }) => {
    const id = await seed.card("A fairly long task title that has to wrap on a small screen", "Step Review", { priority: "P1", estimate: 3 });
    const [s] = await seed.steps(id, [
      { title: "Show greeting on the home page for returning visitors", needsOwner: true, status: "presented" },
      { title: "Document the greeting" },
    ]);
    const a = await seed.attempt(s, { status: "presented", verdict: "Greeting shows.", checkOutput: "x".repeat(400), checkExitCode: 0 });
    await seed.evidence(a, "image", "Home", samplePng(1200, 700), "image/png", 0);
    await seed.evidence(a, "log", "Check output", "y".repeat(3000), "text/plain");

    for (const url of [projectUrl(seed), projectUrl(seed, id)]) {
      await owner.goto(url);
      await settled(owner);
      const overflow = await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
      expect(overflow, `horizontal overflow on ${url}`).toBeLessThanOrEqual(0);
    }

    const decide = owner.getByRole("region", { name: "Decision" });
    const isPhone = (owner.viewportSize()?.width ?? 1280) <= 640; // this test also runs in the desktop project
    const accept = decide.getByRole("button", { name: "Accept step 1" });
    if (isPhone) {
      // Focus: the question, the check result and the main action are all on the first screen, no scrolling, and
      // everything a thumb has to hit is 44 px.
      await inFirstViewport(decide.locator(".ask"), "the question");
      await inFirstViewport(decide.locator(".check-line"), "the check result");
      await inFirstViewport(accept, "Accept step 1");
      expect(await tapTargets(owner), "controls under 44 px").toEqual([]);
      const sizes = await owner.evaluate(() => ({
        h1: parseFloat(getComputedStyle(document.querySelector(".focus-head h1")!).fontSize),
        ask: parseFloat(getComputedStyle(document.querySelector(".decide .ask")!).fontSize),
      }));
      expect(sizes.h1, "the question is the large text, not the title").toBeLessThan(sizes.ask);
      expect((await accept.boundingBox())!.height, "main action height").toBeGreaterThanOrEqual(48);
      await expect(decide.getByRole("button", { name: "Request changes" })).toBeVisible();
      // The timeline and the rest are on the Full card.
      await owner.goto(projectUrl(seed, id) + "/full");
      await expect(owner.locator(".steps")).toBeVisible();
    } else {
      // A desktop opens the split (checked for overflow above); this part is about the full card's layout.
      await owner.goto(fullUrl(seed, id));
      await settled(owner);
      expect(await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth), "horizontal overflow on the full card").toBeLessThanOrEqual(0);
      // The first screen holds the question and the check result.
      await expect(decide.locator(".ask")).toBeInViewport();
      await expect(decide.locator(".check-line")).toBeInViewport();
      await expect(owner.locator(".ticket-head .where")).toHaveText("Task · P1 · Estimate 3 · in Step Review");

      // The evidence comes before the buttons, and no note box sits between them until it is asked for.
      const img = await decide.locator(".evidence-list img").boundingBox();
      const box = await accept.boundingBox();
      expect(img!.y, "first evidence image is above Accept").toBeLessThan(box!.y);
      await expect(decide.locator("textarea")).toHaveCount(0);
      await accept.scrollIntoViewIfNeeded();
      await expect(accept).toBeInViewport();
      expect(box!.height, "touch target height").toBeGreaterThanOrEqual(40);
      await expect(decide.getByRole("button", { name: "Request changes" })).toBeVisible();
    }

    // A timeline row's status chip sits on its own row, clear of the step number.
    for (const row of await owner.locator(".steps > li > details > summary").all()) {
      const label = await row.locator(".step-label").boundingBox();
      const status = await row.locator(".step-status").boundingBox();
      if (isPhone) expect(status!.y, "status is below the label row").toBeGreaterThanOrEqual(label!.y + label!.height - 1);
      else expect(status!.x, "status does not overlap the label").toBeGreaterThanOrEqual(label!.x + label!.width);
    }
    await owner.screenshot({ path: "test-results/screens/ux1-step-review-phone.png", fullPage: true });
  });

  test("phone: at 200% text size Home and Step Review still do not scroll sideways @phone", async ({ owner, seed }) => {
    const id = await seed.card("A fairly long task title that has to wrap on a small screen", "Step Review", { priority: "P1" });
    const [s] = await seed.steps(id, [{ title: "Show greeting on the home page", needsOwner: true, status: "presented" }]);
    const a = await seed.attempt(s, { status: "presented", verdict: "Greeting shows.", checkOutput: "ok", checkExitCode: 0 });
    await seed.evidence(a, "image", "Home", samplePng(1200, 700), "image/png", 0);
    await seed.card("Approve me", "Tested", { priority: "P0" });
    for (const url of [projectUrl(seed), projectUrl(seed, id)]) {
      await owner.goto(url);
      await owner.evaluate(() => { document.documentElement.style.fontSize = "200%"; }); // CSSOM: the CSP forbids <style> tags
      await settled(owner);
      const overflow = await owner.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
      expect(overflow, `horizontal overflow at 200% on ${url}`).toBeLessThanOrEqual(0);
    }
  });
});
