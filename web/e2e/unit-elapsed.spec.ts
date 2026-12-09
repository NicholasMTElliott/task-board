import { test, expect } from "@playwright/test";
import { elapsed, workingTag } from "../src/board";
import { noteServerDate, serverNow, serverSkewMs } from "../src/serverTime";
import type { CardSummary } from "../src/api";

// Pure function tests: no browser, no server. Desktop project only (phone projects grep @phone).

const MIN = 60_000;
const HOUR = 60 * MIN;

test.describe("elapsed", () => {
  test("reads like the waiting times: minutes, hours and minutes, days", () => {
    const t = Date.parse("2026-12-08T10:00:00Z");
    expect(elapsed(t, t)).toBe("under a minute");
    expect(elapsed(t, t + 59_000)).toBe("under a minute");
    expect(elapsed(t, t + 12 * MIN)).toBe("12 min");
    expect(elapsed(t, t + 59 * MIN)).toBe("59 min");
    expect(elapsed(t, t + HOUR)).toBe("1 h");
    expect(elapsed(t, t + 65 * MIN)).toBe("1 h 5 min");
    expect(elapsed(t, t + 2 * HOUR + 5 * MIN)).toBe("2 h 5 min");
    expect(elapsed(t, t + 23 * HOUR + 59 * MIN)).toBe("23 h 59 min");
    expect(elapsed(t, t + 24 * HOUR)).toBe("1 d");
    expect(elapsed(t, t + 3 * 24 * HOUR + 5 * HOUR)).toBe("3 d");
  });

  test("a claim time in the future (clock skew) reads as under a minute, never negative", () => {
    const t = Date.parse("2026-12-08T10:00:00Z");
    expect(elapsed(t + 5 * MIN, t)).toBe("under a minute");
  });
});

test.describe("workingTag", () => {
  const card = (since: string | null): CardSummary => ({
    id: "7", title: "Being designed", column: "Ready for Design",
    working: since ? { by: "Cairns on HOST", since, until: since } : null,
  } as unknown as CardSummary);

  test("names the stage and how long the worker has had the card", () => {
    const now = Date.parse("2026-12-08T10:12:00Z");
    expect(workingTag(card("2026-12-08T10:00:00Z"), now)).toBe("Agent working · design · 12 min");
    expect(workingTag(card("2026-12-08T08:55:00Z"), now)).toBe("Agent working · design · 1 h 17 min");
  });

  test("a card with no claim time shows the stage only", () => {
    expect(workingTag(card(null), Date.now())).toBe("Agent working · design");
    expect(workingTag(card("not a time"), Date.now())).toBe("Agent working · design");
  });
});

test.describe("serverTime", () => {
  test("the Date header sets the offset used for elapsed times", () => {
    const ahead = new Date(Date.now() + 5 * MIN).toUTCString();
    noteServerDate(ahead);
    expect(Math.abs(serverSkewMs() - 5 * MIN)).toBeLessThan(2_000);
    expect(Math.abs(serverNow() - (Date.now() + 5 * MIN))).toBeLessThan(2_000);
    noteServerDate(null);
    noteServerDate("garbage");
    expect(Math.abs(serverSkewMs() - 5 * MIN)).toBeLessThan(2_000); // unreadable headers change nothing
    noteServerDate(new Date().toUTCString());
    expect(Math.abs(serverSkewMs())).toBeLessThan(2_000);
  });
});
