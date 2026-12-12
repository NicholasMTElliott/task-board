import { defineConfig, devices } from "@playwright/test";
import path from "node:path";
import { fileURLToPath } from "node:url";

// UX tests run the real API (dev-login, Development) against the local Postgres, serving the
// built UI from wwwroot. Each spec seeds its own throwaway project and deletes it afterwards.
// Run: npm run test:e2e   (needs `docker compose up -d` for Postgres)

const here = path.dirname(fileURLToPath(import.meta.url));
export const PORT = Number(process.env.AIBOARD_E2E_PORT ?? 5099);
export const DEV_KEY = "e2e-dev-key";
export const DEV_USER = "owner@example.com";
export const ARTIFACTS = path.join(here, ".e2e", "artifacts");

// The API's live-update listener gets a name no other process has (this run's), so a test can end exactly that connection.
// Set on process.env first: Playwright workers load this file again and must see the same name as the API.
process.env.AIBOARD_E2E_LISTENER ??= `aiboard-api-live-e2e-${Math.random().toString(16).slice(2, 10)}`;
export const LISTENER = process.env.AIBOARD_E2E_LISTENER;

// Which database the tests use (P3-5; mirrors TestDatabase.ResolveName in the .NET helpers). Never the live `aiboard` by default:
//   - default `aiboard_test` (create it with `pwsh scripts/test-db.ps1`);
//   - TASKBOARD_TEST_PG_DATABASE picks another scratch database, ^aiboard_[a-z0-9_]{1,40}$;
//   - TASKBOARD_TEST_ALLOW_LIVE_DB=1 selects the live one (not together with TASKBOARD_TEST_PG_DATABASE);
//   - TASKBOARD_TEST_PG_CONNECTION (a postgres:// URL or the Npgsql form) wins whole, but one naming `aiboard` is refused without ALLOW_LIVE_DB=1.
const SAFE_NAME = /^[A-Za-z0-9_.-]+$/;

export type DbTarget ={ host: string; port: number; database: string; user: string; password?: string };

export function parseConnection(explicit: string): DbTarget {
  if (/^postgres(ql)?:\/\//i.test(explicit)) {
    const u = new URL(explicit);
    return {
      host: u.hostname || "localhost",
      port: u.port ? Number(u.port) : 5432,
      database: decodeURIComponent(u.pathname.replace(/^\//, "")),
      user: decodeURIComponent(u.username),
      password: u.password ? decodeURIComponent(u.password) : undefined,
    };
  }
  const kv = Object.fromEntries(
    explicit.split(";").map((p) => p.trim()).filter(Boolean).map((p) => {
      const i = p.indexOf("=");
      return [p.slice(0, i).trim().toLowerCase(), p.slice(i + 1).trim()];
    }),
  );
  return {
    host: kv.host || "localhost",
    port: kv.port ? Number(kv.port) : 5432,
    database: kv.database ?? "",
    user: kv.username ?? kv.user ?? "aiboard",
    password: kv.password,
  };
}

export function testDbTarget(env: NodeJS.ProcessEnv = process.env): DbTarget {
  const allowLive = env.TASKBOARD_TEST_ALLOW_LIVE_DB?.trim() === "1";
  const override = env.TASKBOARD_TEST_PG_DATABASE?.trim();
  if (allowLive && override) throw new Error("TASKBOARD_TEST_ALLOW_LIVE_DB=1 cannot be combined with TASKBOARD_TEST_PG_DATABASE. Pick one.");

  const explicit = env.TASKBOARD_TEST_PG_CONNECTION;
  if (explicit?.trim()) {
    const target = parseConnection(explicit);
    // Host, database and user go into a connection string for the API: plain names only, so quotes, ';' or spaces can't smuggle in
    // another `Database=`. (The password is quoted instead, see apiConnectionString.)
    for (const [field, value] of [["host", target.host], ["database", target.database], ["user", target.user]] as const) {
      if (value && !SAFE_NAME.test(value))
        throw new Error(`TASKBOARD_TEST_PG_CONNECTION: the ${field} may only hold letters, digits, '_', '.' and '-'.`);
    }
    // No database named: the server would use the user name, which is the live database.
    const database = target.database || "aiboard";
    if (database.toLowerCase() === "aiboard" && !allowLive)
      throw new Error("TASKBOARD_TEST_PG_CONNECTION names the live database 'aiboard'. Tests use a scratch database (pwsh scripts/test-db.ps1); set TASKBOARD_TEST_ALLOW_LIVE_DB=1 to use the live one on purpose.");
    return { ...target, database };
  }

  let database = "aiboard_test";
  if (allowLive) database = "aiboard";
  else if (override) {
    if (!/^aiboard_[a-z0-9_]{1,40}$/.test(override))
      throw new Error("TASKBOARD_TEST_PG_DATABASE must be a scratch database name: 'aiboard_' then lower-case letters, digits or '_' (1-40). Create one with scripts/test-db.ps1.");
    database = override;
  }
  return { host: "localhost", port: 5432, database, user: "aiboard" };
}

/** The command that fixes a missing or out-of-date database. Only `aiboard_*` names are scratch databases. */
export function fixCommand(name: string, reset: boolean): string {
  return /^aiboard_[a-z0-9_]{1,40}$/.test(name)
    ? `Run: pwsh scripts/test-db.ps1 -Name ${name}${reset ? " -Reset" : ""}`
    : "Run: pwsh scripts/db-password.ps1 ensure, then docker compose run --rm migrate (that is the live database; test-db.ps1 never touches it)";
}

/** Null when the schema is at the newest migration (or no migration files were found); else what to tell the developer. */
export function versionProblem(have: number | null, want: number | null, name: string): string | null {
  if (want === null || have === want) return null;
  return `Test database '${name}' is at schema version ${have ?? "none"}, but the newest migration is V${want}. ${fixCommand(name, true)}`;
}

/** The Npgsql connection string the e2e API gets. The password is left out when the owner file supplies it. */
export function apiConnectionString(target: DbTarget): string {
  const parts = [`Host=${target.host}`, `Port=${target.port}`, `Database=${target.database}`, `Username=${target.user}`];
  // Quoted, with ' doubled, so a password holding ';' or '=' can't add a setting.
  if (target.password) parts.push(`Password='${target.password.replaceAll("'", "''")}'`);
  return parts.join(";");
}

export default defineConfig({
  testDir: "./e2e",
  // Playwright empties its output dir at the start of every run. Keep that to traces and failure
  // artifacts, so screenshots written under test-results/screens (the tour baselines) survive.
  outputDir: "test-results/artifacts",
  fullyParallel: false,
  workers: 1,
  retries: 0,
  reporter: [["list"], ["html", { open: "never" }]],
  use: {
    baseURL: `http://127.0.0.1:${PORT}`,
    trace: "retain-on-failure",
    screenshot: "only-on-failure",
  },
  projects: [
    // Phone-only specs (the tour, Focus) are tagged @phone-only: desktop skips them, both phone projects run them.
    { name: "desktop", use: { ...devices["Desktop Chrome"], viewport: { width: 1280, height: 900 } }, grepInvert: /@phone-only/ },
    { name: "phone", use: { ...devices["Pixel 7"] }, grep: /@phone/ },
    { name: "phone-390", use: { ...devices["Pixel 7"], viewport: { width: 390, height: 844 } }, grep: /@phone/ },
  ],
  webServer: {
    command: "dotnet run --project ../lambda/src/TaskBoard.Api --no-launch-profile",
    url: `http://127.0.0.1:${PORT}/healthz`,
    reuseExistingServer: false,
    timeout: 180_000,
    env: {
      ASPNETCORE_ENVIRONMENT: "Development",
      Urls: `http://127.0.0.1:${PORT}`,
      CloudflareAccess__DevUser: DEV_USER,
      CloudflareAccess__DevKey: DEV_KEY,
      WorkflowConfigPath: "../../../workflow.steps.json",
      Artifacts__Root: ARTIFACTS,
      // P4-3: the quota account the specs write (fixtures.ts QUOTA_ACCOUNT); never a real login's label.
      Quota__ClaudeAccount: "e2e-quota",
      // Live updates (UX3 slice 2): short timers so reconnect and heartbeat paths run in seconds. Ignored until the API reads them.
      LiveUpdates__HeartbeatSeconds: "2",
      LiveUpdates__ReconnectSeconds: "1",
      LiveUpdates__RetryMs: "500",
      LiveUpdates__ListenerName: LISTENER,
      // ALWAYS set: the API follows the same database the seeds use (the scratch one by default), never its own default.
      // The password comes from the owner file unless TASKBOARD_TEST_PG_CONNECTION carries one.
      Database__ConnectionString: apiConnectionString(testDbTarget()),
    },
  },
});
