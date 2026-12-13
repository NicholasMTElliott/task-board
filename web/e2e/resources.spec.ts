import type { Page } from "@playwright/test";
import { test, expect, projectUrl, QUOTA_ACCOUNT, hostKey } from "./fixtures";
import { axeBoth, tapTargets, waitLive, zoomText } from "./ux";

// P4-4: a card whose first agent call needs a Claude slot that is full, and the Workers screen's "Shared slots". The server decides
// who waits (the API tests cover the rule: first call only, every host, scoping, precedence); these specs cover what the owner sees.
// The e2e API names its Claude login "e2e-quota" (Quota__ClaudeAccount), so that is the resource the shipped workflow's agent stages need.

const CLAUDE = QUOTA_ACCOUNT;
// A real Docker worker: it can run the shipped workflow's agent stages and takes resource leases, so a full slot holds a card from it.
const LEASING = { os: "windows", ramGb: 16, cpu: 8, flags: ["docker", "harness:claude", "resource-leases"] };

async function noSideScroll(page: Page) {
  const w = await page.evaluate(() => ({ scroll: document.documentElement.scrollWidth, inner: innerWidth }));
  expect(w.scroll, `page is ${w.scroll}px wide on a ${w.inner}px screen`).toBeLessThanOrEqual(w.inner);
}

test.describe("A card waiting for a free Claude slot", () => {
  test("says so on Home, the Agents pane and its own page, and names who holds the slots @phone", async ({ owner, seed }) => {
    await seed.worker("Laptop", { capabilities: LEASING });
    await seed.resource(CLAUDE, 2);
    const holder = await seed.card("Holder of the first slot", "Steps");
    await seed.lease(CLAUDE, holder);
    await seed.lease(CLAUDE, "999999", { project: "another-project" }); // counted, never named
    const id = await seed.card("Design the greeter", "Ready for Design");
    const open = await seed.card("Greeter design", "Designed");
    await seed.section(open, "design", "Print a greeting.");

    await owner.goto(projectUrl(seed));
    const tag = owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag");
    await expect(tag).toHaveText("Waiting for a free Claude slot (2 of 2 in use)");
    await expect(tag).toHaveClass(/tag-queued/); // nothing for the owner to decide: not in the owner's lane

    if (test.info().project.name === "desktop") {
      await owner.goto(projectUrl(seed, open));
      await expect(owner.getByTestId("inbox-pane").getByText("design · waiting for a Claude slot")).toBeVisible();
    }

    await owner.goto(projectUrl(seed, id));
    const note = owner.getByTestId("wait-note-resource");
    await expect(note).toContainText("Waiting for a free Claude slot (2 of 2 in use).");
    await expect(note).toContainText("starts by itself as soon as one is free");
    await expect(owner.locator(".ticket-head .tag")).toHaveText("Waiting for a free Claude slot (2 of 2 in use)");
    await expect(note.getByRole("button")).toHaveCount(0);
    const holders = owner.getByTestId("wait-note-holders");
    await expect(holders.getByRole("link")).toHaveCount(1);
    await expect(holders.getByRole("link")).toHaveText(`#${holder} Holder of the first slot`);
    await expect(holders).toContainText("1 more (other cards or other projects)");
    await expect(note.getByRole("link", { name: "Shared slots on the Workers page" })).toHaveAttribute("href", `#/p/${seed.project}/workers`);

    await noSideScroll(owner);
    if (test.info().project.name !== "desktop") expect(await tapTargets(note)).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await zoomText(owner);
    await noSideScroll(owner);
    await owner.screenshot({ path: `test-results/screens/p4-4/wait-card-${test.info().project.name}.png`, fullPage: true });
  });

  test("the holder link works by keyboard and opens that card", async ({ owner, seed }) => {
    await seed.worker("Laptop", { capabilities: LEASING });
    await seed.resource(CLAUDE, 1);
    const holder = await seed.card("Holder card", "Steps");
    await seed.lease(CLAUDE, holder);
    const id = await seed.card("Design the greeter", "Ready for Design");

    await owner.goto(projectUrl(seed, id));
    const link = owner.getByTestId("wait-note-holders").getByRole("link");
    await link.focus();
    await expect(link).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("heading", { level: 1, name: /Holder card/ })).toBeVisible();
  });

  test("clears without a reload when a slot frees, and comes back when it is taken again @phone", async ({ owner, seed }) => {
    await seed.worker("Laptop", { capabilities: LEASING });
    await seed.resource(CLAUDE, 1);
    const holder = await seed.card("Holder card", "Steps");
    const lease = await seed.lease(CLAUDE, holder);
    await seed.card("Design the greeter", "Ready for Design");
    await owner.goto(projectUrl(seed));
    await waitLive(owner);
    const tag = owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag");
    await expect(tag).toHaveText("Waiting for a free Claude slot (1 of 1 in use)");

    await seed.releaseLease(lease);
    await expect(tag).toHaveText("Queued for an agent", { timeout: 6_000 });

    await seed.lease(CLAUDE, holder);
    await expect(tag).toHaveText("Waiting for a free Claude slot (1 of 1 in use)", { timeout: 6_000 });
  });

  test("a free slot, a card the step loop is running, and no worker at all never make a card wait @phone", async ({ owner, seed }) => {
    await seed.resource(CLAUDE, 1);
    const holder = await seed.card("Holder card", "Steps");
    await seed.lease(CLAUDE, holder);
    await seed.card("Design the greeter", "Ready for Design");
    await owner.goto(projectUrl(seed));
    const tag = owner.locator("a.row", { hasText: "Design the greeter" }).locator(".tag");
    await expect(tag).toHaveText("Queued for an agent"); // no running worker: nothing can say it waits

    await seed.worker("Laptop", { capabilities: LEASING });
    await owner.reload();
    await expect(tag).toHaveText("Waiting for a free Claude slot (1 of 1 in use)");
    await seed.resource(CLAUDE, 2); // a larger cap: one slot is free
    await owner.reload();
    await expect(tag).toHaveText("Queued for an agent");
  });
});

test.describe("Workers screen: shared slots", () => {
  test("lists each slot with who holds it, and a GPU in use outside the board @phone", async ({ owner, seed }) => {
    const worker = await seed.worker("Build PC", { host: "BUILD-PC" });
    const longName = "w".repeat(200);
    const other = await seed.worker(longName, { host: "BUILD-PC" });
    await seed.resource(CLAUDE, 2);
    await seed.resource("gpu", 1, "host");
    const card = await seed.card("Design the greeter", "Ready for Design");
    await seed.lease(CLAUDE, card, { worker: other }); // the long worker name is shown (same project)
    await seed.lease(CLAUDE, "999999", { project: "another-project", worker }); // another project's holder: counted, never named
    await seed.lease("gpu", card, { worker, host: "BUILD-PC" });
    await seed.outside("gpu", "BUILD-PC", "hold-file", "rendering the trailer");

    await owner.goto(`/#/p/${seed.project}/workers`);
    const rows = owner.getByTestId("resource");
    const claude = owner.locator(`[data-resource="g|${CLAUDE}"]`);
    await expect(claude.getByRole("heading", { name: "Claude" })).toBeVisible();
    await expect(claude.getByTestId("resource-count")).toHaveText("2 of 2 in use");
    await expect(claude.getByRole("link")).toHaveText(`#${card} Design the greeter`);
    await expect(claude).toContainText("a card of another project");
    await expect(claude).not.toContainText("999999"); // another project's card is never named
    await expect(claude).not.toContainText("Build PC"); // nor the worker that holds it
    await expect(claude).toContainText("w".repeat(100)); // the long worker name is cut, not overflowing
    await expect(claude).not.toContainText("w".repeat(101));

    const gpu = owner.locator(`[data-resource="${hostKey("gpu", "BUILD-PC")}"]`);
    await expect(gpu.getByRole("heading", { name: /GPU/ })).toContainText("BUILD-PC");
    await expect(gpu.getByTestId("resource-count")).toHaveText("1 of 1 in use");
    await expect(gpu.getByTestId("resource-outside")).toContainText("Held outside the board: hold file. rendering the trailer");
    await expect(rows).toHaveCount(2);

    await noSideScroll(owner);
    if (test.info().project.name !== "desktop") expect(await tapTargets(owner.getByTestId("resources"))).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await zoomText(owner);
    await noSideScroll(owner);
    await owner.screenshot({ path: `test-results/screens/p4-4/workers-slots-${test.info().project.name}.png`, fullPage: true });
  });

  test("a slot taken or freed, and an outside-use mark, show live @phone", async ({ owner, seed }) => {
    await seed.worker("Build PC", { host: "BUILD-PC" });
    await seed.resource(CLAUDE, 2);
    await seed.resource("gpu", 1, "host");
    const card = await seed.card("Holder card", "Steps");
    await owner.goto(`/#/p/${seed.project}/workers`);
    await waitLive(owner);
    const claude = owner.locator(`[data-resource="g|${CLAUDE}"]`);
    await expect(claude.getByTestId("resource-count")).toHaveText("0 of 2 in use");

    const lease = await seed.lease(CLAUDE, card);
    await expect(claude.getByTestId("resource-count")).toHaveText("1 of 2 in use", { timeout: 6_000 });
    await seed.releaseLease(lease);
    await expect(claude.getByTestId("resource-count")).toHaveText("0 of 2 in use", { timeout: 6_000 });

    const gpu = owner.locator(`[data-resource="${hostKey("gpu", "BUILD-PC")}"]`);
    await expect(gpu).toHaveCount(1);
    await expect(gpu.getByTestId("resource-outside")).toHaveCount(0);
    await seed.outside("gpu", "BUILD-PC", "gpu-utilization");
    await expect(gpu.getByTestId("resource-outside")).toContainText("Held outside the board: busy", { timeout: 6_000 });
    await seed.clearOutside("gpu", "BUILD-PC");
    await expect(gpu.getByTestId("resource-outside")).toHaveCount(0, { timeout: 6_000 });
  });

  test("the holder's card link is reachable by keyboard", async ({ owner, seed }) => {
    await seed.worker("Build PC");
    await seed.resource(CLAUDE, 1);
    const card = await seed.card("Holder card", "Steps");
    await seed.lease(CLAUDE, card);
    await owner.goto(`/#/p/${seed.project}/workers`);
    const link = owner.getByTestId("resource-holders").getByRole("link");
    await link.focus();
    await expect(link).toBeFocused();
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("heading", { level: 1, name: /Holder card/ })).toBeVisible();
  });
});
