import { test, expect, projectUrl, fullUrl, type Seed } from "./fixtures";
import { axeBoth, settled, tapTargets } from "./ux";

// P3-4: the Web sources panel of a research card. The owner sees what the run could start from (the brief's URLs), every call
// it made (allowed or denied, in words) and, for a fetched page, its text in the evidence viewer. URLs and queries are text an
// agent chose: plain text, never links.

const PAGE = "Audit logs are append-only.\nWrite them in the same transaction as the change.";
const HOSTILE = "https://evil.example.net/?q=<img src=x onerror=alert(1)>";

async function stageResearch(seed: Seed): Promise<string> {
  const id = await seed.card("Audit logging research", "Research Review", { body: "How is audit logging usually done? See http://docs.example.com/audit" });
  await seed.section(id, "research", "### Findings\n- Audit logs are append-only. http://docs.example.com/audit\n\n### Sources\n- http://docs.example.com/audit: background\n\n### Open questions\nNone", { by: "Cairns on HOST", untrusted: true });
  await seed.event(id, "step", "Researched audit logging.", { step: "research", state: "Ready for Research", outcome: "COMPLETE", runId: "run-new", untrusted: true });
  // an earlier run, with no seeds recorded (an older worker)
  await seed.toolCall(id, "run-old", { tool: "web_fetch", arg: "https://invented.example.com/x", verdict: "denied", reason: "no provenance", ago: 30 });
  await seed.toolEvent(id, "run-old", null);
  // the latest run
  await seed.toolCall(id, "run-new", { tool: "web_fetch", arg: "http://docs.example.com/audit", text: PAGE, status: 200, ago: 5, seq: 0 });
  await seed.toolCall(id, "run-new", { tool: "web_fetch", arg: HOSTILE, verdict: "denied", reason: "no provenance", ago: 5, seq: 1 });
  await seed.toolCall(id, "run-new", { tool: "web_search", arg: "audit logging append only", ago: 5, seq: 2 });
  await seed.toolCall(id, "run-new", { tool: "web_fetch", arg: "http://docs.example.com/redirect", verdict: "allowed", reason: "reader: blocked address", status: 0, ago: 5, seq: 3 });
  await seed.toolEvent(id, "run-new", ["http://docs.example.com/audit"]);
  return id;
}

test.describe("Web sources of a research card", () => {
  test("the full card lists the seeds and every call in words, as plain text, and opens a page's text from the keyboard", async ({ owner, seed }) => {
    const id = await stageResearch(seed);
    await owner.goto(fullUrl(seed, id));
    const panel = owner.getByRole("region", { name: "Web sources (5 calls, 2 denied)" });
    await expect(panel).toBeVisible();
    await expect(panel).toContainText("From outside · not checked");

    // the research itself is open: the column is where the workflow's untrusted step sends its COMPLETE (derived, not named in the page)
    await expect(owner.locator("details.section", { hasText: "Audit logs are append-only" })).toHaveAttribute("open", "");

    // the latest run: seeds from the brief, then the calls
    const latest = panel.getByRole("region", { name: /Latest run/ });
    await expect(latest).toContainText("From your brief");
    await expect(latest.locator(".web-seeds li")).toHaveText(["http://docs.example.com/audit"]);
    await expect(latest.locator(".web-calls > li")).toHaveCount(4);
    await expect(latest.locator(".web-calls > li").nth(0)).toContainText("Fetched, status 200");
    await expect(latest.locator(".web-calls > li").nth(1)).toContainText("Denied: not from a search result, a fetched page or your brief.");
    await expect(latest.locator(".web-calls > li").nth(2)).toContainText("Search");
    await expect(latest.locator(".web-calls > li").nth(3)).toContainText("Not completed: the web reader refused it (blocked address).");
    // an older run with no recorded seeds says so
    const older = panel.getByRole("region", { name: /Earlier run 1/ });
    await expect(older).toContainText("Seeds not recorded.");
    await expect(older).toContainText("Denied: not from a search result");

    // text only: no link, no copy control, and the hostile URL is shown, not interpreted
    await expect(panel.locator("a")).toHaveCount(0);
    await expect(panel.getByRole("button", { name: /copy/i })).toHaveCount(0);
    await expect(latest).toContainText(HOSTILE);
    await expect(owner.locator("img[src='x']")).toHaveCount(0);
    await expect(panel.locator(".web-denied")).toHaveCount(2); // the border is a second cue; the word "Denied:" is the first

    // keyboard: Read page text -> dialog (Close focused) -> Escape -> focus back on the button
    const read = panel.getByRole("button", { name: "Read page text of http://docs.example.com/audit" });
    await expect(panel.getByRole("button", { name: /Read page text/ })).toHaveCount(1); // only the page that was stored and fetched
    await read.focus();
    await owner.keyboard.press("Enter");
    const dialog = owner.getByRole("dialog");
    await expect(dialog).toBeVisible();
    await expect(dialog.getByRole("button", { name: "Close" })).toBeFocused();
    await expect(dialog.getByRole("heading", { name: /Page text: http:\/\/docs\.example\.com\/audit/ })).toBeVisible();
    await expect(dialog).toContainText("From outside · not checked");
    await expect(dialog.locator("pre")).toHaveText(PAGE);
    await expect(dialog.getByRole("link", { name: "Open original" })).toHaveCount(0);
    const url = owner.url();
    await owner.keyboard.press("Escape");
    await expect(dialog).toHaveCount(0);
    await expect(read).toBeFocused();
    expect(owner.url()).toBe(url);

    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/p3-4/web-sources-full.png", fullPage: true });
  });

  test("the page text is shown as text: markup in it is not interpreted", async ({ owner, seed }) => {
    const id = await seed.card("Hostile page", "Research Review");
    await seed.toolCall(id, "run-x", { tool: "web_fetch", arg: "http://docs.example.com/p", text: "<script>window.__pwned = 1</script>\n<img src=x onerror=\"window.__pwned = 1\">", ago: 1 });
    await seed.toolEvent(id, "run-x", ["http://docs.example.com/p"]);
    await owner.goto(fullUrl(seed, id));
    await owner.getByRole("button", { name: /Read page text/ }).click();
    const dialog = owner.getByRole("dialog");
    await expect(dialog.locator("pre")).toContainText("<script>window.__pwned = 1</script>");
    await expect(dialog.locator("img")).toHaveCount(0);
    expect(await owner.evaluate(() => (window as unknown as { __pwned?: number }).__pwned)).toBeUndefined();
  });

  test("a run with seeds and no calls is listed with 'No calls were made.'", async ({ owner, seed }) => {
    const id = await seed.card("Idle research", "Research Review", { body: "See http://docs.example.com/audit" });
    await seed.toolEvent(id, "run-idle", ["http://docs.example.com/audit"]);
    await owner.goto(fullUrl(seed, id));
    const panel = owner.getByRole("region", { name: "Web sources (0 calls)" });
    await expect(panel.locator(".web-seeds li")).toHaveText(["http://docs.example.com/audit"]);
    await expect(panel).toContainText("No calls were made.");
  });

  test("a card with no web calls has no Web sources panel", async ({ owner, seed }) => {
    const id = await seed.card("Plain card", "Research Review");
    await owner.goto(fullUrl(seed, id));
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Plain card");
    await expect(owner.getByTestId("web-sources")).toHaveCount(0);
  });

  test("the split keeps the decision first; Web sources is a closed disclosure that opens from the keyboard", async ({ owner, seed }) => {
    const id = await stageResearch(seed);
    await owner.goto(projectUrl(seed, id));
    await expect(owner.locator(".split")).toHaveCount(1);
    const decision = owner.getByRole("region", { name: "Decision" });
    await expect(decision).toBeVisible();
    await expect(owner.getByText("Check the research and its sources.").first()).toBeVisible();
    await expect(decision.getByRole("button", { name: "Continue to design" })).toBeVisible();
    await expect(decision.getByRole("button", { name: "Redo research" })).toBeVisible();

    // "Read research" folds the section's text under the decision, marked as from outside
    const readResearch = decision.locator("details", { hasText: "Read research" });
    await expect(readResearch).toBeVisible();
    await readResearch.locator("summary").click();
    await expect(readResearch.locator("pre")).toContainText("From outside · not checked");
    await expect(readResearch.locator("pre")).toContainText("Audit logs are append-only.");

    const disclosure = owner.getByTestId("web-sources");
    await expect(disclosure).not.toHaveAttribute("open", "");
    // a folded section reads as one: the browser's disclosure marker is kept
    await expect(disclosure.locator("summary")).toHaveCSS("display", "list-item");
    await disclosure.locator("summary").focus();
    await owner.keyboard.press("Enter");
    await expect(disclosure).toHaveAttribute("open", "");
    await expect(disclosure).toContainText("Denied: not from a search result");

    const read = disclosure.getByRole("button", { name: /Read page text of http:\/\/docs\.example\.com\/audit/ });
    await read.focus();
    await owner.keyboard.press("Enter");
    await expect(owner.getByRole("dialog").locator("pre")).toHaveText(PAGE);
    await owner.keyboard.press("Escape");
    await expect(read).toBeFocused();

    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/p3-4/web-sources-split.png", fullPage: true });
  });

  test("phone Focus: the decision first, Web sources folded, page text in the viewer, targets big enough @phone @phone-only", async ({ owner, seed }) => {
    const id = await stageResearch(seed);
    await owner.goto(projectUrl(seed, id));
    await settled(owner);
    await expect(owner.getByRole("heading", { level: 1 })).toContainText("Audit logging research");
    await expect(owner.getByText("Check the research and its sources.").first()).toBeVisible();
    await owner.getByText("Read research").click();
    await expect(owner.locator("details", { hasText: "Read research" }).locator("pre")).toContainText("Audit logs are append-only.");
    const disclosure = owner.getByTestId("web-sources");
    await expect(disclosure).not.toHaveAttribute("open", "");
    await expect(disclosure.locator("summary")).toHaveCSS("display", "list-item");
    await disclosure.locator("summary").click();
    await expect(disclosure).toContainText("From your brief");

    await disclosure.getByRole("button", { name: /Read page text of http:\/\/docs\.example\.com\/audit/ }).click();
    const dialog = owner.getByRole("dialog");
    await expect(dialog.locator("pre")).toHaveText(PAGE);
    await expect(dialog.getByRole("button", { name: "Close" })).toBeFocused();
    await owner.getByRole("button", { name: "Close" }).click();
    await expect(dialog).toHaveCount(0);

    expect(await tapTargets(disclosure)).toEqual([]);
    expect(await axeBoth(owner)).toEqual([]);
    await owner.screenshot({ path: "test-results/screens/p3-4/web-sources-phone.png", fullPage: true });
  });

  test("Backlog offers Start research; Research Review offers Continue to design and Redo research", async ({ owner, seed }) => {
    const backlog = await seed.card("New idea", "Backlog", { body: "Look into audit logs." });
    await owner.goto(projectUrl(seed, backlog));
    const decision = owner.getByRole("region", { name: "Decision" });
    await expect(decision.getByRole("button", { name: "Send to design" })).toBeVisible();
    await expect(decision.getByRole("button", { name: "Start research" })).toBeVisible();
    await decision.getByRole("button", { name: "Start research" }).click();
    await expect.poll(() => seed.column(backlog)).toBe("Ready for Research");

    const review = await stageResearch(seed);
    await owner.goto(projectUrl(seed, review));
    await owner.getByRole("region", { name: "Decision" }).getByRole("button", { name: "Continue to design" }).click();
    await expect.poll(() => seed.column(review)).toBe("Ready for Design");
  });
});
