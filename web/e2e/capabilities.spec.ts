import type { Page } from "@playwright/test";
import { test, expect, projectUrl, type Seed } from "./fixtures";
import { axeBoth, tapTargets, waitLive, zoomText } from "./ux";

// P4-2: a card that no running worker can run, and the Workers screen's "Can run" line. The server decides who waits (the API
// tests cover the rule: scoping, the smallest missing set, unknown capabilities, stopping workers, quota first or second); these
// specs cover what the owner sees. The shipped workflow needs Docker and the Claude harness for its agent stages, so a worker
// that reports neither is the way to make a card wait here; the plain-word forms of every requirement are pinned by a unit spec.

// A worker that has a machine and a tag but neither Docker nor the Claude harness.
const NO_DOCKER = { os: "windows", ramGb: 16, cpu: 8, flags: ["godot"] };
const CAN_RUN = { os: "windows", ramGb: 32, cpu: 16, gpu: { name: "RTX 4090", vramGb: 24 }, flags: ["docker", "harness:claude", "harness:codex", "gpu"] };
const MISSING = "Docker and the Claude harness";

const waiting = (seed: Seed) => seed.card("Design the greeter", "Ready for Design");

async function noSideScroll(page: Page) {
  const w = await page.evaluate(() => ({ scroll: document.documentElement.scrollWidth, inner: innerWidth }));
  expect(w.scroll, `page is ${w.scroll}px wide on a ${w.inner}px screen`).toBeLessThanOrEqual(w.inner);
}

test.describe("A card no running worker can run", () => {
  test("says which worker it needs on Home, the Agents pane and its own page @phone", async ({ owner, seed }) => {
    const id = await waiting(seed);
    const open = await seed.card("Greeter design", "Designed");
    await seed.section(open, "design", "Print a greeting.");
    await seed.worker("Laptop", { capabilities: NO_DOCKER });

    await owner.goto(projectUrl(seed));
    const tile = owner.locator("a.row", { hasText: "Design the greeter" });
    await expect(tile.locator(".tag")).toHaveText(`Waiting for a worker with ${MISSING}`);
    await expect(tile.locator(".tag")).toHaveClass(/tag-queued/); // nothing for the owner to decide: not in the owner's lane

    // The split's Agents pane (desktop only; the pane is hidden on a phone).
    if (test.info().project.name === "desktop") {
      await owner.goto(projectUrl(seed, open));
      await expect(owner.getByTestId("inbox-pane").getByText(`design · waiting for a worker with ${MISSING}`)).toBeVisible();
    }

    await owner.goto(projectUrl(seed, id));
    const note = owner.getByTestId("wait-note");
    await expect(note).toContainText(`Waiting for a worker with ${MISSING}.`);
    await expect(note).toContainText("Running workers: 1. None of them has:");
    await expect(note).toContainText("Start a worker that does, or change requires in the workflow.");
    await expect(owner.locator(".ticket-head .tag")).toHaveText(`Waiting for a worker with ${MISSING}`);
    await expect(note.getByRole("button")).toHaveCount(0); // no form: there is nothing to decide
    // The note's one link goes to the Workers page.
    await expect(note.getByRole("link", { name: "What each worker can run" })).toHaveAttribute("href", `#/p/${seed.project}/workers`);

    await noSideScroll(owner);
    if (test.info().project.name !== "desktop") expect(await tapTargets(note)).toEqual([]); // 44 px is the phone rule
    expect(await axeBoth(owner)).toEqual([]); // light and dark
    await zoomText(owner);
    await noSideScroll(owner);
    await owner.screenshot({ path: `test-results/screens/p4-2/wait-card-${test.info().project.name}.png`, fullPage: true });
  });

  test("the link in the note is reachable by keyboard and leads to the Workers page", async ({ owner, seed }) => {
    const id = await waiting(seed);
    await seed.worker("Laptop", { capabilities: NO_DOCKER });
    await owner.goto(projectUrl(seed, id));
    const link = owner.getByTestId("wait-note").getByRole("link", { name: "What each worker can run" });
    await link.focus();
    await expect(link).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("heading", { level: 1, name: "Workers" })).toBeVisible();
    await expect(owner.getByTestId("worker-can")).toBeVisible();
  });

  test("clears without a reload when a worker that can run it appears, and comes back when it goes @phone", async ({ owner, seed }) => {
    await waiting(seed);
    await seed.worker("Laptop", { capabilities: NO_DOCKER });
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    const tag = owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag");
    await expect(tag).toHaveText(`Waiting for a worker with ${MISSING}`);

    const strong = await seed.worker("Build PC", { capabilities: CAN_RUN });
    await expect(tag).toHaveText("Queued for an agent", { timeout: 6_000 });

    await seed.updateWorker(strong, { state: "stopping" }); // finishing its card: takes nothing new
    await seed.setCapabilities(strong, CAN_RUN);            // (a change the page is told about; the state alone is silent)
    await expect(tag).toHaveText(`Waiting for a worker with ${MISSING}`, { timeout: 6_000 });

    await seed.updateWorker(strong, { state: "running" });
    await seed.setCapabilities(strong, { ...CAN_RUN, flags: ["docker", "harness:claude"] });
    await expect(tag).toHaveText("Queued for an agent", { timeout: 6_000 });
  });

  test("a worker that has not reported its capabilities, or no worker at all, never makes a card wait @phone", async ({ owner, seed }) => {
    await waiting(seed);
    await owner.goto(projectUrl(seed));
    const tag = owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag");
    await expect(tag).toHaveText("Queued for an agent"); // no worker: the "no worker running" note is the TopBar's, not a card's

    await seed.worker("Old build"); // an older build wrote nothing
    await seed.worker("Laptop", { capabilities: NO_DOCKER });
    await owner.reload();
    await expect(owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag")).toHaveText("Queued for an agent");
  });

  test("a card in the step loop needs Docker for its checks", async ({ owner, seed }) => {
    const id = await seed.card("Build the greeter", "Steps");
    await seed.worker("Laptop", { capabilities: { ...NO_DOCKER, flags: ["harness:claude"] } });
    await owner.goto(projectUrl(seed, id));
    await expect(owner.getByTestId("wait-note")).toContainText("Waiting for a worker with Docker.");
  });
});

test.describe("Workers screen: what each worker can run", () => {
  test("shows the machine, the harnesses and tags, and says so for an older build @phone", async ({ owner, seed }) => {
    await seed.worker("Build PC", { capabilities: CAN_RUN });
    await seed.worker("Old build");
    await seed.worker("Short one", { capabilities: { os: "linux", ramGb: 8, cpu: 4, flags: ["docker"] } });
    await owner.goto(`/#/p/${seed.project}/workers`);

    const row = (name: string) => owner.getByTestId("worker").filter({ has: owner.getByRole("heading", { name, exact: true }) });
    await expect(row("Build PC").getByTestId("worker-can-machine")).toHaveText("windows · 32 GB memory · 16 CPU cores · GPU RTX 4090 (24 GB)");
    await expect(row("Build PC").getByTestId("worker-can")).toContainText(/Can run · changed [234] min ago/);
    await expect(row("Short one").getByTestId("worker-can")).toContainText("linux · 8 GB memory · 4 CPU cores · no GPU · docker");
    await expect(row("Old build").getByTestId("worker-can")).toHaveText("Can run: capabilities unknown (this worker has not reported them).");

    // A long set is folded behind a disclosure so a phone row stays short; opening it shows the flags.
    const fold = row("Build PC").getByTestId("worker-can-fold");
    await expect(fold).toHaveCount(1);
    await expect(row("Build PC").getByTestId("worker-can-flags")).toBeHidden();
    await fold.locator("summary").click();
    await expect(row("Build PC").getByTestId("worker-can-flags")).toHaveText("docker, harness:claude, harness:codex, gpu");

    await noSideScroll(owner);
    if (test.info().project.name !== "desktop") expect(await tapTargets(owner.getByTestId("worker-list"))).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await zoomText(owner);
    await noSideScroll(owner);
    await owner.screenshot({ path: `test-results/screens/p4-2/workers-can-${test.info().project.name}.png`, fullPage: true });
  });

  test("a long owner tag stays inside the row, as plain text, and the disclosure works by keyboard @phone", async ({ owner, seed }) => {
    const longTag = "t".repeat(40);
    await seed.worker("Tagged", { capabilities: { os: "linux", ramGb: 16, cpu: 8, flags: ["docker", longTag, "<img src=x onerror=alert(1)>"] } });
    await owner.goto(`/#/p/${seed.project}/workers`);
    const can = owner.getByTestId("worker-can");
    await expect(can).toBeVisible();
    const summary = can.locator("summary");
    await summary.focus();
    await owner.keyboard.press("Enter");
    await expect(can.getByTestId("worker-can-flags")).toContainText(longTag);
    await expect(can.getByTestId("worker-can-flags")).toContainText("<img src=x onerror=alert(1)>"); // text, never markup
    await expect(can.locator("img")).toHaveCount(0);
    await noSideScroll(owner);
    expect(await axeBoth(owner)).toEqual([]);
  });

  test("a capability change shows up live @phone", async ({ owner, seed }) => {
    const w = await seed.worker("Build PC", { capabilities: { os: "linux", ramGb: 16, cpu: 8, flags: ["docker"] } });
    await owner.goto(`/#/p/${seed.project}/workers`);
    await waitLive(owner);
    await expect(owner.getByTestId("worker-can")).toContainText("docker");
    await seed.setCapabilities(w, { os: "linux", ramGb: 16, cpu: 8, flags: ["docker", "godot"] });
    await expect(owner.getByTestId("worker-can")).toContainText("docker, godot", { timeout: 6_000 });
  });
});
