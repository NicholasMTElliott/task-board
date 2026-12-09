import { expect, type Locator, type Page } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";

// Phone UX helpers (UX2 slice 0, tightened per amendment A18). Specs import these instead of repeating
// viewport arithmetic, so "fits the first screen" and "big enough to tap" mean one thing everywhere.

/** Fonts and images loaded: layout positions measured before this are not final. */
export async function settled(page: Page) {
  await page.evaluate(async () => {
    await document.fonts.ready;
    await Promise.all([...document.images].map((i) => (i.complete ? null : new Promise((r) => { i.onload = i.onerror = () => r(null); }))));
  });
}

/** Selector of the sticky decision bar (added by the DecisionBar slice). Elements inside it are checked against the viewport only. */
const BAR = ".decision-bar";

/**
 * The element is on the first screen with no scrolling: the page is at the top, the element is fully inside the
 * viewport, fully above the bar's top edge (unless it is inside the bar) and the topmost thing at its centre is
 * the element or one of its descendants (nothing overlaps it).
 */
export async function inFirstViewport(loc: Locator, what = "element") {
  const page = loc.page();
  await settled(page);
  await expect(loc.first(), `${what} is rendered`).toBeVisible();
  const r = await loc.first().evaluate((el, bar) => {
    const box = el.getBoundingClientRect();
    const barEl = document.querySelector(bar);
    const inBar = !!el.closest(bar);
    // Never lower than the viewport itself: a bar that sits below the fold doesn't make room for a box that spills past it.
    const barTop = Math.min(barEl && !inBar ? barEl.getBoundingClientRect().top : innerHeight, innerHeight);
    const hit = document.elementFromPoint(box.left + box.width / 2, box.top + box.height / 2);
    return {
      scrollY: Math.round(scrollY), top: box.top, bottom: box.bottom, left: box.left, right: box.right,
      innerHeight, innerWidth, barTop, hitOk: !!hit && (el === hit || el.contains(hit)),
    };
  }, BAR);
  expect(r.scrollY, `${what}: page is at the top`).toBe(0);
  expect(r.top, `${what}: top edge on screen`).toBeGreaterThanOrEqual(0);
  expect(r.left, `${what}: left edge on screen`).toBeGreaterThanOrEqual(0);
  expect(r.right, `${what}: right edge on screen`).toBeLessThanOrEqual(r.innerWidth + 0.5);
  expect(r.bottom, `${what}: bottom edge (${Math.round(r.bottom)}) above the bar/viewport (${Math.round(r.barTop)} of ${r.innerHeight})`).toBeLessThanOrEqual(r.barTop + 0.5);
  expect(r.hitOk, `${what}: nothing covers its centre`).toBe(true);
}

export type TapFailure = { target: string; width: number; height: number };

/**
 * Every control in `scope` that is smaller than `min` px in either direction.
 * Checked: button, a[href], summary, select, textarea, text inputs, [role=button], and radios/checkboxes (their
 * wrapping label is the target when there is one). Skipped: hidden elements, `.visually-hidden`, and links that sit inside a run of
 * text (an anchor with sibling text in the same block: dependency links, prose links), which are navigation, not buttons.
 */
export async function tapTargets(scope: Locator | Page, min = 44): Promise<TapFailure[]> {
  const root = "goto" in scope ? scope.locator("body") : scope;
  await settled(root.page());
  return root.evaluate((el, minPx) => {
    const out: { target: string; width: number; height: number }[] = [];
    const seen = new Set<Element>();
    const visible = (e: Element) => {
      const s = getComputedStyle(e);
      if (s.visibility === "hidden" || s.display === "none") return false;
      if (e.closest(".visually-hidden")) return false;
      const r = e.getBoundingClientRect();
      return r.width > 0 && r.height > 0;
    };
    const proseLink = (a: Element) => {
      const parent = a.parentElement;
      if (!parent) return false;
      return [...parent.childNodes].some((n) => n !== a && n.nodeType === Node.TEXT_NODE && (n.textContent ?? "").trim() !== "");
    };
    const name = (e: Element) => {
      const text = (e.getAttribute("aria-label") ?? e.textContent ?? "").trim().replace(/\s+/g, " ").slice(0, 40);
      return `${e.tagName.toLowerCase()}${e.id ? "#" + e.id : ""}${e.className && typeof e.className === "string" ? "." + e.className.trim().split(/\s+/).join(".") : ""} "${text}"`;
    };
    const check = (e: Element) => {
      if (seen.has(e) || !visible(e)) return;
      seen.add(e);
      const r = e.getBoundingClientRect();
      if (r.width < minPx - 0.5 || r.height < minPx - 0.5) out.push({ target: name(e), width: Math.round(r.width * 10) / 10, height: Math.round(r.height * 10) / 10 });
    };
    el.querySelectorAll("button, a[href], summary, select, textarea, [role=button], input[type=radio], input[type=checkbox], input[type=text], input:not([type])").forEach((e) => {
      if (e instanceof HTMLAnchorElement && proseLink(e)) return;
      if (e instanceof HTMLInputElement) {
        // A text field is measured itself (a big wrapping label doesn't make a small field easy to hit); a wrapped
        // radio/checkbox is tapped through its label.
        const textual = e.type === "text" || !e.getAttribute("type");
        check(textual ? e : e.closest("label") ?? e);
        return;
      }
      check(e);
    });
    return out;
  }, min);
}

/** 200% text, set through the CSSOM (the CSP forbids <style> tags). Pass 1 to reset. */
export async function zoomText(page: Page, factor = 2) {
  await page.evaluate((f) => { document.documentElement.style.fontSize = `${f * 100}%`; }, factor);
}

/** WCAG 2.1 AA scan in light and dark; readable violations, each prefixed with the scheme. */
export async function axeBoth(page: Page): Promise<string[]> {
  const out: string[] = [];
  for (const scheme of ["light", "dark"] as const) {
    await page.emulateMedia({ colorScheme: scheme });
    await page.waitForTimeout(100);
    const r = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
    out.push(...r.violations.map((v) => `[${scheme}] ${v.id}: ${v.help} → ${v.nodes.slice(0, 3).map((n) => n.target.join(" ")).join(" | ")}`));
  }
  await page.emulateMedia({ colorScheme: "light" });
  return out;
}

// ── UX3 live-update helpers (slice 0) ───────────────────────────────────────────────────────────

/** Switches the live stream off in this page (the kill switch): the 10 s poll is all that updates it. For specs that drive the poll with a fake clock. */
export async function killLive(page: Page) {
  await page.addInitScript(() => { try { localStorage.setItem("aiboard:live", "off"); } catch { /* storage blocked */ } });
}

/** Opts this page into the split layout seam (temporary, UX3 slice 5 removes the flag). Used by the split audit. */
export async function forceSplit(page: Page) {
  await page.addInitScript(() => { try { localStorage.setItem("aiboard:split", "on"); } catch { /* storage blocked */ } });
}

/** The live status the top bar reports: off | connecting | live | down. */
export async function liveState(page: Page): Promise<string | null> {
  return page.locator("header.topbar").getAttribute("data-live");
}

/** Waits until the page's live stream is confirmed (a `hello` arrived). Call before every write a live test waits to see. */
export async function waitLive(page: Page, timeout = 10_000) {
  await expect(page.locator("header.topbar")).toHaveAttribute("data-live", "live", { timeout });
}

/** How many requests matching `pattern` the page makes while `during` runs. */
export async function requestsTo(page: Page, pattern: RegExp, during: () => Promise<void>): Promise<number> {
  let n = 0;
  const on = (r: { url(): string }) => { if (pattern.test(r.url())) n++; };
  page.on("request", on);
  try { await during(); } finally { page.off("request", on); }
  return n;
}

/** Runs `write`, then reports how many ms pass until `locator` is visible (the write-to-screen time). Throws if it never shows within `timeout`. */
export async function msUntil(page: Page, locator: Locator, write: () => Promise<void>, timeout = 15_000): Promise<number> {
  const start = Date.now();
  await write();
  await expect(locator).toBeVisible({ timeout });
  return Date.now() - start;
}
