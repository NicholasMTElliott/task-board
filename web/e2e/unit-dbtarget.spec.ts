import { test, expect } from "@playwright/test";
import { apiConnectionString, testDbTarget } from "../playwright.config";

// Pure function tests: which database the e2e seeds and the e2e API use (mirrors the .NET TestDatabase.ResolveName).

const env = (o: Record<string, string>): NodeJS.ProcessEnv => o as NodeJS.ProcessEnv;

test.describe("testDbTarget", () => {
  test("defaults to the scratch database", () => {
    expect(testDbTarget(env({})).database).toBe("aiboard_test");
  });

  test("an override picks another scratch database", () => {
    expect(testDbTarget(env({ TASKBOARD_TEST_PG_DATABASE: "aiboard_p35" })).database).toBe("aiboard_p35");
  });

  for (const bad of ["aiboard", "postgres", "AIBOARD_X", "aiboard-x", "aiboard_", "aiboard_" + "a".repeat(41)]) {
    test(`refuses the override '${bad.slice(0, 20)}'`, () => {
      expect(() => testDbTarget(env({ TASKBOARD_TEST_PG_DATABASE: bad }))).toThrow(/scratch database name/);
    });
  }

  test("ALLOW_LIVE_DB selects the live database, but not together with an override", () => {
    expect(testDbTarget(env({ TASKBOARD_TEST_ALLOW_LIVE_DB: "1" })).database).toBe("aiboard");
    expect(() => testDbTarget(env({ TASKBOARD_TEST_ALLOW_LIVE_DB: "1", TASKBOARD_TEST_PG_DATABASE: "aiboard_x" }))).toThrow(/cannot be combined/);
  });

  test("a connection naming the live database is refused, in both forms, unless allowed", () => {
    for (const c of ["Host=h;Database=aiboard;Username=u", "postgres://u@h:5432/aiboard", "Host=h;Username=u", "postgresql://u@h/"]) {
      expect(() => testDbTarget(env({ TASKBOARD_TEST_PG_CONNECTION: c }))).toThrow(/live database/);
    }
    expect(testDbTarget(env({ TASKBOARD_TEST_PG_CONNECTION: "Host=h;Database=aiboard;Username=u", TASKBOARD_TEST_ALLOW_LIVE_DB: "1" })).database).toBe("aiboard");
  });

  test("a connection naming a scratch database wins, in both forms", () => {
    expect(testDbTarget(env({ TASKBOARD_TEST_PG_CONNECTION: "Host=h;Port=6543;Database=aiboard_o;Username=u;Password=p" }))).toMatchObject({
      host: "h", port: 6543, database: "aiboard_o", user: "u", password: "p",
    });
    expect(testDbTarget(env({ TASKBOARD_TEST_PG_CONNECTION: "postgres://u:p%40@h:6543/aiboard_o" }))).toMatchObject({
      host: "h", port: 6543, database: "aiboard_o", user: "u", password: "p@",
    });
  });

  test("the API connection string always names the database and leaves a file password out", () => {
    expect(apiConnectionString(testDbTarget(env({})))).toBe("Host=localhost;Port=5432;Database=aiboard_test;Username=aiboard");
  });
});
