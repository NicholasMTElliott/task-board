import { test, expect } from "@playwright/test";
import { droppedVerdict } from "../src/resource";

// Pure function tests: no browser, no server. Desktop project only (phone projects grep @phone).

const base = { alive: true, myEpoch: 3, epoch: 3, mine: 5, applied: 4, appliedOkEpoch: 3 as number | null };

test.describe("droppedVerdict", () => {
  test("the newest response in the current epoch is applied", () => {
    expect(droppedVerdict(base)).toBeNull();
    expect(droppedVerdict({ ...base, applied: 0, appliedOkEpoch: null })).toBeNull();
  });

  test("a response superseded by a newer successful read of the same epoch counts as success", () => {
    expect(droppedVerdict({ ...base, mine: 4, applied: 6, appliedOkEpoch: 3 })).toBe(true);
  });

  test("a response superseded by a newer failed read does not count as success", () => {
    expect(droppedVerdict({ ...base, mine: 4, applied: 6, appliedOkEpoch: null })).toBe(false);
  });

  test("a newer success from another epoch does not rescue it", () => {
    expect(droppedVerdict({ ...base, mine: 4, applied: 6, appliedOkEpoch: 2 })).toBe(false);
  });

  test("a response from before a decision (epoch changed) is dropped as a failure", () => {
    expect(droppedVerdict({ ...base, epoch: 4 })).toBe(false);
    expect(droppedVerdict({ ...base, epoch: 4, mine: 4, applied: 6, appliedOkEpoch: 3 })).toBe(false);
  });

  test("a response after the page is gone is dropped", () => {
    expect(droppedVerdict({ ...base, alive: false })).toBe(false);
  });
});
