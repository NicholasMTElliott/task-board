import { test, expect } from "@playwright/test";
import { apiConnectionString, testDbTarget, versionProblem } from "../playwright.config";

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

  test("a connection can't smuggle the live database past the check through quotes, ';' or a URL query", () => {
    for (const c of [
      "Host=h;Database='aiboard';Username=u",
      "Host=h;Database=aiboard_o;Username=u;Database=aiboard",
      "postgres://u@h/aiboard_o;Database=aiboard",
      "Host=h;Database=aiboard_o;Username=u'x",
      "Host=h x;Database=aiboard_o;Username=u",
    ]) {
      expect(() => testDbTarget(env({ TASKBOARD_TEST_PG_CONNECTION: c })), c).toThrow(/may only hold|live database/);
    }
  });

  test("a password holding ';Database=aiboard' is quoted, not parsed as a setting", () => {
    const target = testDbTarget(env({ TASKBOARD_TEST_PG_CONNECTION: "postgres://u:p%3BDatabase%3Daiboard%27x@h/aiboard_o" }));
    expect(target.password).toBe("p;Database=aiboard'x");
    expect(apiConnectionString(target)).toBe("Host=h;Port=5432;Database=aiboard_o;Username=u;Password='p;Database=aiboard''x'");
  });

  test("versionProblem compares with !=, and a reset message for a scratch database only", () => {
    expect(versionProblem(40, 41, "aiboard_test")).toContain("pwsh scripts/test-db.ps1 -Name aiboard_test -Reset");
    expect(versionProblem(42, 41, "aiboard_test")).toContain("-Reset");
    expect(versionProblem(null, 41, "aiboard_test")).toContain("version none");
    expect(versionProblem(41, 41, "aiboard_test")).toBeNull();
    expect(versionProblem(5, null, "aiboard_test")).toBeNull();
    const live = versionProblem(1, 41, "aiboard")!;
    expect(live).toContain("docker compose run --rm migrate");
    expect(live).not.toContain("-Reset");
  });

  test("the API connection string always names the database and leaves a file password out", () => {
    expect(apiConnectionString(testDbTarget(env({})))).toBe("Host=localhost;Port=5432;Database=aiboard_test;Username=aiboard");
  });
});
