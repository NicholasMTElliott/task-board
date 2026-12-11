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

// TASKBOARD_TEST_PG_DATABASE: a scratch database from scripts/test-db.ps1. Lower-case letters, digits and '_' only (it goes into a
// connection string), never the live `aiboard`; anything else throws. Unset = undefined (the live default).
export function scratchDatabase(): string | undefined {
  const name = process.env.TASKBOARD_TEST_PG_DATABASE?.trim();
  if (!name) return undefined;
  if (!/^[a-z0-9_]+$/.test(name) || name === "aiboard")
    throw new Error("TASKBOARD_TEST_PG_DATABASE must be a scratch database name (lower-case letters, digits, '_'; not 'aiboard'). Create one with scripts/test-db.ps1.");
  return name;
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
      // Live updates (UX3 slice 2): short timers so reconnect and heartbeat paths run in seconds. Ignored until the API reads them.
      LiveUpdates__HeartbeatSeconds: "2",
      LiveUpdates__ReconnectSeconds: "1",
      LiveUpdates__RetryMs: "500",
      LiveUpdates__ListenerName: LISTENER,
      // A scratch database (scripts/test-db.ps1): the API follows the same name the seeds use. The password still comes from the owner file.
      ...(scratchDatabase()
        ? { Database__ConnectionString: `Host=localhost;Port=5432;Database=${scratchDatabase()};Username=aiboard` }
        : {}),
    },
  },
});
