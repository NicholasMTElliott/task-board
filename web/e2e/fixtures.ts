import { test as base, expect, type Page } from "@playwright/test";
import AxeBuilder from "@axe-core/playwright";
import pg from "pg";
import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import zlib from "node:zlib";
import { fileURLToPath } from "node:url";
import { ARTIFACTS, DEV_KEY, DEV_USER, PORT, fixCommand, testDbTarget, versionProblem } from "../playwright.config";

export const DEV_USER_NAME = DEV_USER;

/** The Claude account label the e2e API uses for quota (`Quota__ClaudeAccount` in playwright.config.ts). */
export const QUOTA_ACCOUNT = "e2e-quota";

/** The key a per-machine resource is counted and marked under (V46): the name's UTF-8 length keeps names and hosts apart. */
export const hostKey = (name: string, host: string) => `h|${Buffer.byteLength(name)}|${name}|${host}`;

// Seeds a throwaway project straight into Postgres (the same tables the worker writes), so UX
// tests can stage any board state without running agents. Deleted after each test.

// Connection: TASKBOARD_TEST_PG_CONNECTION wins (a postgres:// URL, or the Npgsql form the .NET tests use). Otherwise the
// password comes from AIBOARD_DB_PASSWORD_FILE, else ~/.aiboard/db-password, the same file the API resolves for itself.
// Nothing in git holds a password. Errors name the file, never its content.
// The database is the scratch `aiboard_test` unless told otherwise (testDbTarget in playwright.config.ts); the live one needs
// TASKBOARD_TEST_ALLOW_LIVE_DB=1. A missing or out-of-date scratch database fails the first seed with the test-db.ps1 command.
function dbConfig(): pg.ClientConfig {
  const target = testDbTarget();
  if (target.password) return { host: target.host, port: target.port, database: target.database, user: target.user, password: target.password };
  const file = process.env.AIBOARD_DB_PASSWORD_FILE?.trim() || path.join(os.homedir(), ".aiboard", "db-password");
  let text: string;
  try {
    text = fs.readFileSync(file, "utf8");
  } catch {
    throw new Error(`No database password: cannot read ${file}. Run: pwsh scripts/db-password.ps1 ensure`);
  }
  if (!/^[A-Za-z0-9_-]{43}$/.test(text)) throw new Error(`The database password file ${file} is not 43 characters of A-Z a-z 0-9 - _ (no newline).`);
  return { host: target.host, port: target.port, database: target.database, user: target.user, password: text };
}

let readiness: Promise<void> | undefined;

/** Once per process: the database exists and its schema is at the newest migration, else the test-db.ps1 command. */
function ensureReady(): Promise<void> {
  readiness ??= (async () => {
    const config = dbConfig();
    const name = config.database ?? "";
    const fix = fixCommand(name, false);
    const client = new pg.Client(config);
    try {
      await client.connect();
    } catch (e) {
      const code = (e as { code?: string }).code;
      if (code === "3D000") throw new Error(`Test database '${name}' does not exist. ${fix}`);
      if (code === "ECONNREFUSED" || code === "ETIMEDOUT")
        throw new Error(`Postgres is not reachable on ${config.host}:${config.port}. Start it: docker compose up -d --wait postgres`);
      throw e;
    }
    try {
      let have: number | null;
      try {
        const r = await client.query("SELECT max(version::int) AS v FROM flyway_schema_history WHERE success AND version ~ '^[0-9]+$'");
        have = r.rows[0].v ?? null;
      } catch (e) {
        if ((e as { code?: string }).code === "42P01") throw new Error(`Test database '${name}' has no schema. ${fix}`);
        throw e;
      }
      const dir = path.join(path.dirname(fileURLToPath(import.meta.url)), "..", "..", "db", "migrations");
      const want = fs.existsSync(dir)
        ? Math.max(0, ...fs.readdirSync(dir).map((f) => /^V(\d+)__/.exec(f)?.[1]).filter((v): v is string => !!v).map(Number))
        : 0;
      const problem = versionProblem(have, want > 0 ? want : null, name);
      if (problem) throw new Error(problem);
    } finally {
      await client.end();
    }
  })();
  return readiness;
}

/** The stored capability set of a worker row (P4-2); `{}` = an older build that reports nothing. */
export type Capabilities = { os?: string; ramGb?: number; cpu?: number; gpu?: { name: string; vramGb: number }; flags?: string[] };

export type StepSeed = {
  title: string;
  criteria?: string[];
  check?: string | null;
  proof?: string;
  needsOwner?: boolean;
  status?: "queued" | "running" | "presented" | "accepted" | "failed";
  kind?: "planned" | "fix";
};

export type AttemptSeed = {
  status: "running" | "presented" | "accepted" | "rejected" | "failed";
  verdict?: string;
  callouts?: { level: string; text: string }[];
  check?: "pass" | "fail" | "error" | "none";
  checkOutput?: string;
  checkExitCode?: number;
  rejectNote?: string;
  ownerNote?: string;
  autoAccepted?: boolean;
  files?: [number, number, number];
};

export type QuestionSeed = {
  question: string;
  header?: string;
  context?: string;
  multiSelect?: boolean;
  options?: { label: string; description?: string; pros?: string[]; cons?: string[]; ramifications?: string; recommended?: boolean; moveTo?: string }[];
  evidence?: { kind: string; caption: string; content: Buffer | string; contentType: string }[];
};

export class Seed {
  readonly project = "e2e-" + crypto.randomUUID().slice(0, 8);
  private constructor(private db: pg.Client) {}

  static async open(): Promise<Seed> {
    await ensureReady();
    const db = new pg.Client(dbConfig());
    await db.connect();
    const s = new Seed(db);
    await db.query("INSERT INTO board_project (project_id, name) VALUES ($1, $2)", [s.project, "E2E " + s.project]);
    return s;
  }

  /** Resource names this seed created (the rows are global, so they are removed with it). */
  private resources: string[] = [];

  /** A shared resource row (P4-4). `host` scope counts per machine. The e2e API names its Claude login "e2e-quota" (QUOTA_ACCOUNT). */
  async resource(name: string, capacity: number, scope: "global" | "host" = "global") {
    await this.db.query(
      `INSERT INTO resource (name, kind, scope, capacity) VALUES ($1, 'custom', $2, $3)
       ON CONFLICT (name) DO UPDATE SET capacity = EXCLUDED.capacity, scope = EXCLUDED.scope`, [name, scope, capacity]);
    this.resources.push(name);
  }

  /** A live lease held by `cardId` of this project (or of another project when `project` is given). Returns its id. */
  async lease(name: string, cardId: string, o: { host?: string; worker?: string; project?: string; secondsLeft?: number } = {}): Promise<string> {
    const host = o.host ?? "BUILD-PC";
    const r = await this.db.query(
      `INSERT INTO resource_lease (lease_id, resource_key, resource_name, project_id, card_id, claim_token, holder, worker_id, host, expires_at_utc)
       SELECT gen_random_uuid(), CASE WHEN scope = 'host' THEN 'h|' || octet_length(name) || '|' || name || '|' || $5 ELSE 'g|' || name END, name, $2, $3, 'e2e', 'e2e', $4, $5,
              NOW() + make_interval(secs => $6)
       FROM resource WHERE name = $1 RETURNING lease_id`,
      [name, o.project ?? this.project, cardId, o.worker ?? null, host, o.secondsLeft ?? 120]);
    return r.rows[0].lease_id as string;
  }

  async releaseLease(leaseId: string) {
    await this.db.query("DELETE FROM resource_lease WHERE lease_id = $1", [leaseId]);
  }

  /** Something outside the board is using the resource on a machine (the GPU signal). */
  async outside(name: string, host: string, reason: string, detail: string | null = null) {
    await this.db.query(
      `INSERT INTO resource_external (resource_key, until_utc, reason, detail) VALUES ($1, NOW() + interval '10 minutes', $2, $3)
       ON CONFLICT (resource_key) DO UPDATE SET until_utc = EXCLUDED.until_utc, reason = EXCLUDED.reason, detail = EXCLUDED.detail`,
      [hostKey(name, host), reason, detail]);
  }

  async clearOutside(name: string, host: string) {
    await this.db.query("DELETE FROM resource_external WHERE resource_key = $1", [hostKey(name, host)]);
  }

  async close() {
    for (const n of this.resources) {
      await this.db.query("DELETE FROM resource WHERE name = $1", [n]);
      await this.db.query("DELETE FROM resource_external WHERE resource_key = 'g|' || $1 OR resource_key LIKE 'h|%|' || $1 || '|%'", [n]);
    }
    await this.db.query("DELETE FROM resource_lease WHERE project_id = $1", [this.project]);
    await this.db.query("DELETE FROM harness_quota WHERE account_key = $1", [QUOTA_ACCOUNT]);
    await this.db.query("WITH c AS (DELETE FROM board_card WHERE project_id = $1) DELETE FROM board_project WHERE project_id = $1", [this.project]);
    await this.db.end();
  }

  /** Type, priority and estimate are columns (V36). A card is a "task" unless told otherwise. */
  async card(title: string, column: string, opts: { body?: string; type?: string | null; priority?: string; estimate?: number; parent?: string } = {}): Promise<string> {
    const r = await this.db.query(
      "INSERT INTO board_card (project_id, title, body, column_name, card_type, priority, estimate, parent_card_id) VALUES ($1, $2, $3, $4, $5, $6, $7, $8) RETURNING card_id",
      [this.project, title, opts.body ?? "", column, opts.type === undefined ? "task" : opts.type, opts.priority ?? null, opts.estimate ?? null, opts.parent ?? null],
    );
    return String(r.rows[0].card_id);
  }

  /** An agent- or owner-written card section (card_section; the trigger sets the hash). Position = next free. */
  async section(cardId: string, key: string, content: string, o: { kind?: "agent" | "owner"; by?: string; untrusted?: boolean } = {}) {
    await this.db.query(
      `INSERT INTO card_section (card_id, section_key, content, content_hash, position, updated_by, updated_kind, source_step, untrusted)
       SELECT $1, $2, $3, '', COALESCE(MAX(position) + 1, 0), $4, $5, $2, $6 FROM card_section WHERE card_id = $1`,
      [cardId, key, content, o.by ?? "Cairns on HOST", o.kind ?? "agent", o.untrusted ?? false],
    );
  }

  /** Changes a section behind the page's back (another tab, or an agent): the hash changes with the text. */
  async changeSection(cardId: string, key: string, content: string) {
    await this.db.query("UPDATE card_section SET content = $3 WHERE card_id = $1 AND section_key = $2", [cardId, key, content]);
  }

  async sectionRow(cardId: string, key: string): Promise<{ content: string; updated_kind: string; updated_by: string } | undefined> {
    return (await this.db.query("SELECT content, updated_kind, updated_by FROM card_section WHERE card_id = $1 AND section_key = $2", [cardId, key])).rows[0];
  }

  /** A person's comment (board_comment holds only what people write). */
  async comment(cardId: string, body: string, author = "owner@example.com") {
    await this.db.query("INSERT INTO board_comment (card_id, author, body) VALUES ($1, $2, $3)", [cardId, author, body]);
  }

  /** A run-log entry the way the worker writes it (card_event); the UI titles it from kind + step. */
  async event(cardId: string, kind: string, body: string,
    o: { step?: string; state?: string; outcome?: string; runId?: string; data?: Record<string, string>; untrusted?: boolean } = {}) {
    await this.db.query(
      "INSERT INTO card_event (card_id, kind, state_name, step_name, run_id, outcome, author, body, data, untrusted, created_at_utc) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9::jsonb, $10, clock_timestamp())",
      [cardId, kind, o.state ?? null, o.step ?? null, o.runId ?? null, o.outcome ?? null, "aiboard-agent", body, JSON.stringify(o.data ?? {}), o.untrusted ?? false],
    );
  }

  /**
   * One web tool call of a research run (tool_call, V42). `text` is a fetched page: it goes into the artifact store under its
   * sha, as the worker's ingest does. Returns the sha (or null). `ago` = minutes ago, to order runs.
   */
  async toolCall(cardId: string, run: string, c: { tool: "web_fetch" | "web_search"; arg: string; verdict?: "allowed" | "denied"; reason?: string; status?: number; text?: string; ago?: number; seq?: number }): Promise<string | null> {
    let sha: string | null = null;
    if (c.text !== undefined) {
      const bytes = Buffer.from(c.text, "utf8");
      sha = crypto.createHash("sha256").update(bytes).digest("hex");
      const file = path.join(ARTIFACTS, sha.slice(0, 2), sha);
      fs.mkdirSync(path.dirname(file), { recursive: true });
      fs.writeFileSync(file, bytes);
    }
    await this.db.query(
      `INSERT INTO tool_call (call_id, project_id, card_id, run_id, container, tool, args, verdict, reason, status, bytes, text_sha, created_at_utc)
       VALUES ($1, $2, $3, $4, 'aiboard-e2e', $5, $6::jsonb, $7, $8, $9, $10, $11, NOW() - make_interval(mins => $12) + make_interval(secs => $13))`,
      [crypto.randomUUID(), this.project, cardId, run, c.tool, JSON.stringify({ value: c.arg }), c.verdict ?? "allowed", c.reason ?? null,
        c.status ?? (c.verdict === "denied" ? 0 : 200), c.text?.length ?? 0, sha, c.ago ?? 0, c.seq ?? 0],
    );
    return sha;
  }

  /** The run's summary `tool` event the worker posts (always untrusted); `seeds` = what the gateway enforced, null = not recorded. */
  async toolEvent(cardId: string, run: string, seeds: string[] | null, body = "Web tools: calls of the research run.") {
    await this.event(cardId, "tool", body, { step: "research", state: "Ready for Research", runId: run, untrusted: true, data: seeds ? { seeds: JSON.stringify(seeds) } : {} });
  }

  /** The merge receipt MergeRunner writes after the push (a run event); `expected` is the accepted step tip it covers. */
  async receipt(cardId: string, o: { sha: string; expected?: string; branch?: string }) {
    const data: Record<string, string> = { merged_sha: o.sha, merge_receipt: "true", branch: o.branch ?? "mainline" };
    if (o.expected) data.expected_sha = o.expected;
    await this.event(cardId, "run", "Merged the work branch and pushed.", { state: "Approved", outcome: "merge_receipt", runId: "r-merge", data });
  }

  /** Removes every card in the project (between scenarios inside one test). */
  async reset() {
    await this.db.query("DELETE FROM board_card WHERE project_id = $1", [this.project]);
  }

  /**
   * The Claude quota row (V44, P4-3), as the executor wrapper writes it. The e2e API reads account `e2e-quota`
   * (`Quota__ClaudeAccount`), so nothing else's quota is touched. `resetsInMinutes` null = the CLI gave no time (next try in 30 min).
   * `probeOpen` makes the account probe-open (the next run is the probe), `slotTaken` also holds the slot.
   */
  async quotaOut(o: { resetsInMinutes?: number | null; limitType?: string; probeOpen?: boolean; slotTaken?: boolean } = {}) {
    const resets = o.resetsInMinutes === undefined ? 120 : o.resetsInMinutes;
    await this.db.query(
      `INSERT INTO harness_quota (provider, account_key, state, out_since_utc, resets_at_utc, limit_type, next_probe_utc, probe_until_utc)
       VALUES ('claude', $1, 'out', now(), CASE WHEN $2::int IS NULL THEN NULL ELSE now() + make_interval(mins => $2::int) END, $3,
               CASE WHEN $4 THEN now() - interval '1 second' WHEN $2::int IS NULL THEN now() + interval '30 minutes' ELSE now() + make_interval(mins => $2::int) + interval '60 seconds' END,
               CASE WHEN $5 THEN now() + interval '10 minutes' ELSE NULL END)
       ON CONFLICT (provider, account_key) DO UPDATE SET state = 'out', out_since_utc = EXCLUDED.out_since_utc, resets_at_utc = EXCLUDED.resets_at_utc,
         limit_type = EXCLUDED.limit_type, next_probe_utc = EXCLUDED.next_probe_utc, probe_until_utc = EXCLUDED.probe_until_utc, updated_at_utc = now()`,
      [QUOTA_ACCOUNT, resets, o.limitType ?? "five_hour", o.probeOpen ?? false, o.slotTaken ?? false],
    );
  }

  /** The quota is back: the row goes (the executor wrapper sets state ok, which reads the same). */
  async quotaBack() {
    await this.db.query("DELETE FROM harness_quota WHERE account_key = $1", [QUOTA_ACCOUNT]);
  }

  /** When the card entered its column. The V38 trigger sets it on a move; tests set a time directly (no move). */
  async waiting(cardId: string, since: Date) {
    await this.db.query("UPDATE board_card SET column_entered_utc = $2 WHERE card_id = $1", [cardId, since.toISOString()]);
  }

  /** `blocked` waits for `blocker` (board_card_dependency). */
  async depend(blocked: string, blocker: string) {
    await this.db.query("INSERT INTO board_card_dependency (blocked_card_id, blocker_card_id) VALUES ($1, $2)", [blocked, blocker]);
  }

  async commitSha(attemptId: number): Promise<string> {
    return (await this.db.query("SELECT commit_sha FROM step_attempt WHERE attempt_id = $1", [attemptId])).rows[0].commit_sha;
  }

  /**
   * A worker's claim on the card, the way PgCardClaims writes it: lease NOW()+secondsLeft (negative = expired),
   * claimed_column = the card's current column. The card shows as working only while the lease is live.
   */
  async claim(cardId: string, o: { by?: string; secondsLeft?: number; minutesAgo?: number } = {}) {
    await this.db.query(
      `UPDATE board_card SET claim_token = 'e2e', claim_expires_utc = NOW() + make_interval(secs => $2),
         claimed_by = $3, claimed_at_utc = NOW() - make_interval(mins => $4), claimed_column = column_name WHERE card_id = $1`,
      [cardId, o.secondsLeft ?? 120, o.by ?? "Cairns on HOST", o.minutesAgo ?? 1],
    );
  }

  /** A worker's lease renewal: only `claim_expires_utc` moves. The board shows nothing new, so nothing may be announced or refetched for it. */
  async renew(cardId: string) {
    await this.db.query("UPDATE board_card SET claim_expires_utc = NOW() + interval '2 minutes' WHERE card_id = $1", [cardId]);
  }

  /**
   * Listens on the board's UI channel (`aiboard_ui`, V39) for this seed's project only. Returns the payloads seen so far
   * (`{project} {card} {L|D}`) and a stop function. Other projects' changes (other tests, a dev board) are ignored.
   */
  async ui(): Promise<{ payloads: string[]; stop: () => Promise<void> }> {
    const client = new pg.Client(dbConfig());
    await client.connect();
    const payloads: string[] = [];
    client.on("notification", (m) => {
      if (m.payload?.startsWith(this.project + " ")) payloads.push(m.payload);
    });
    await client.query("LISTEN aiboard_ui");
    return { payloads, stop: () => client.end() };
  }

  /**
   * A worker process row (V43), as the worker registers and beats it. `seenSecondsAgo` is on the database clock; the API derives the
   * status from it (running or stopping and silent for 45 s = lost). Deleted with the project.
   */
  async worker(name: string, o: { state?: "running" | "stopping" | "stopped"; seenSecondsAgo?: number; host?: string; os?: string; version?: string; startedMinutesAgo?: number; capabilities?: Capabilities } = {}): Promise<string> {
    const r = await this.db.query(
      `INSERT INTO worker (worker_id, project_id, display_name, host, os, mode, version, state, started_at_utc, last_seen_utc, capabilities, capabilities_at_utc)
       VALUES (gen_random_uuid(), $1, $2, $3, $4, 'polling', $5, $6, NOW() - make_interval(mins => $7), NOW() - make_interval(secs => $8), $9::jsonb,
               CASE WHEN $9::text = '{}' THEN NULL ELSE NOW() - interval '3 minutes' END) RETURNING worker_id`,
      [this.project, name, o.host ?? "BUILD-PC", o.os ?? "Windows 11", o.version ?? "1.0.0+abc1234", o.state ?? "running", o.startedMinutesAgo ?? 30, o.seenSecondsAgo ?? 2,
        JSON.stringify(o.capabilities ?? {})],
    );
    return r.rows[0].worker_id as string;
  }

  /** What a worker reports it can run (P4-2). The default row, `{}`, is an older build: unknown, never a reason for a card to wait. */
  async setCapabilities(workerId: string, caps: Capabilities) {
    await this.db.query("UPDATE worker SET capabilities = $2::jsonb, capabilities_at_utc = NOW() WHERE worker_id = $1", [workerId, JSON.stringify(caps)]);
  }

  /** Changes a worker row behind the page's back (a heartbeat, a state change, the sweeper's lost mark). */
  async updateWorker(workerId: string, set: { state?: "running" | "stopping" | "stopped"; seenSecondsAgo?: number; lost?: boolean }) {
    if (set.state !== undefined) await this.db.query("UPDATE worker SET state = $2 WHERE worker_id = $1", [workerId, set.state]);
    if (set.seenSecondsAgo !== undefined) await this.db.query("UPDATE worker SET last_seen_utc = NOW() - make_interval(secs => $2) WHERE worker_id = $1", [workerId, set.seenSecondsAgo]);
    if (set.lost !== undefined) await this.db.query("UPDATE worker SET lost_at_utc = CASE WHEN $2 THEN NOW() ELSE NULL END WHERE worker_id = $1", [workerId, set.lost]);
  }

  /** The worker releases the card (what ReleaseAsync writes). */
  async release(cardId: string) {
    await this.db.query(
      "UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL, claimed_by = NULL, claimed_at_utc = NULL, claimed_column = NULL, claimed_worker_id = NULL WHERE card_id = $1",
      [cardId],
    );
  }

  async removeWorker(workerId: string) {
    await this.db.query("DELETE FROM worker WHERE worker_id = $1", [workerId]);
  }

  /** The worker holds the card: a claim like `claim`, plus claimed_worker_id. */
  async claimBy(cardId: string, workerId: string, o: { secondsLeft?: number; minutesAgo?: number } = {}) {
    await this.claim(cardId, { by: "e2e worker", ...o });
    await this.db.query("UPDATE board_card SET claimed_worker_id = $2 WHERE card_id = $1", [cardId, workerId]);
  }

  async column(cardId: string): Promise<string> {
    return (await this.db.query("SELECT column_name FROM board_card WHERE card_id = $1", [cardId])).rows[0].column_name;
  }

  /** Another tab or an agent moves the card behind the page's back. */
  async moveCard(cardId: string, column: string) {
    await this.db.query("UPDATE board_card SET column_name = $2 WHERE card_id = $1", [cardId, column]);
  }

  /** Changes a card's priority behind the page's back (reorders the inbox; no card starts or stops needing the owner). */
  async setPriority(cardId: string, priority: string) {
    await this.db.query("UPDATE board_card SET priority = $2 WHERE card_id = $1", [cardId, priority]);
  }

  async contract(cardId: string, status: "proposed" | "approved" | "rejected" | null) {
    await this.db.query("UPDATE board_card SET contract_status = $2 WHERE card_id = $1", [cardId, status]);
  }

  async approvalMode(cardId: string): Promise<string> {
    return (await this.db.query("SELECT approval_mode FROM board_card WHERE card_id = $1", [cardId])).rows[0].approval_mode;
  }

  /** `after` = how many planned steps the card already has (to append more: another proposal of the plan). */
  async steps(cardId: string, steps: StepSeed[], after = 0): Promise<number[]> {
    const ids: number[] = [];
    let planned = after, fixes = 0;
    for (const [i, s] of steps.entries()) {
      const label = s.kind === "fix" ? `F-${++fixes}` : String(++planned);
      const r = await this.db.query(
        `INSERT INTO task_step (card_id, seq, label, title, done_criteria, check_command, proof, needs_owner, kind, status)
         VALUES ($1, $2, $3, $4, $5::jsonb, $6, $7, $8, $9, $10) RETURNING step_id`,
        [cardId, i + 1 + after, label, s.title, JSON.stringify(s.criteria ?? [`shall ${s.title.toLowerCase()}`]),
          s.check === undefined ? "dotnet test" : s.check, s.proof ?? "", s.needsOwner ?? false, s.kind ?? "planned", s.status ?? "queued"],
      );
      ids.push(Number(r.rows[0].step_id));
    }
    return ids;
  }

  /** Stores an open question batch like the worker does; evidence is written to the artifact store. */
  async question(cardId: string, qs: QuestionSeed[], opts: { returnColumn?: string; attemptId?: number; askedIn?: string } = {}) {
    const batch = crypto.randomUUID();
    const ids: number[] = [];
    for (const [i, q] of qs.entries()) {
      const evidence = (q.evidence ?? []).map((e) => {
        const bytes = typeof e.content === "string" ? Buffer.from(e.content, "utf8") : e.content;
        const sha = crypto.createHash("sha256").update(bytes).digest("hex");
        const file = path.join(ARTIFACTS, sha.slice(0, 2), sha);
        fs.mkdirSync(path.dirname(file), { recursive: true });
        fs.writeFileSync(file, bytes);
        return { sha256: sha, contentType: e.contentType, kind: e.kind, caption: e.caption, bytes: bytes.length };
      });
      const r = await this.db.query(
        `INSERT INTO card_question (card_id, batch_id, seq, asked_in, return_column, attempt_id, header, question, context, multi_select, options, evidence)
         VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11::jsonb, $12::jsonb) RETURNING question_id`,
        [cardId, batch, i + 1, opts.askedIn ?? "Ready for Design: create design", opts.returnColumn ?? null, opts.attemptId ?? null,
          q.header ?? null, q.question, q.context ?? null, q.multiSelect ?? false, JSON.stringify(q.options ?? []), JSON.stringify(evidence)],
      );
      ids.push(Number(r.rows[0].question_id));
    }
    return ids;
  }

  /** The agent withdraws its open questions (it is about to ask a new batch). */
  async withdrawQuestions(cardId: string) {
    await this.db.query("UPDATE card_question SET status = 'withdrawn' WHERE card_id = $1 AND status = 'open'", [cardId]);
  }

  /** The agent re-proposes the plan: the old steps are replaced by new rows (new ids), as ProposeContractAsync does. */
  async replaceSteps(cardId: string, steps: StepSeed[]): Promise<number[]> {
    await this.db.query("DELETE FROM task_step WHERE card_id = $1", [cardId]);
    return this.steps(cardId, steps);
  }

  async questionState(id: number): Promise<{ status: string; answer: { selected: number[]; text?: string } | null }> {
    return (await this.db.query("SELECT status, answer FROM card_question WHERE question_id = $1", [id])).rows[0];
  }

  async comments(cardId: string): Promise<{ body: string; author: string }[]> {
    return (await this.db.query("SELECT body, author FROM board_comment WHERE card_id = $1 ORDER BY comment_id", [cardId])).rows;
  }

  async reworkRound(cardId: string, label: string, round: number) {
    await this.db.query("UPDATE task_step SET rework_round = $3 WHERE card_id = $1 AND label = $2", [cardId, label, round]);
  }

  async attempt(stepId: number, a: AttemptSeed): Promise<number> {
    const n = Number((await this.db.query("SELECT COALESCE(MAX(n), 0) + 1 AS n FROM step_attempt WHERE step_id = $1", [stepId])).rows[0].n);
    const r = await this.db.query(
      `INSERT INTO step_attempt (step_id, n, status, owner_note, base_sha, commit_sha, verdict, callouts, check_status, check_output, check_exit_code,
         files_changed, lines_added, lines_removed, reject_note, auto_accepted, decided_by, finished_at_utc)
       VALUES ($1, $2, $3, $4, 'aaaa', $5, $6, $7::jsonb, $8, $9, $16, $10, $11, $12, $13, $14, $15, NOW()) RETURNING attempt_id`,
      [stepId, n, a.status, a.ownerNote ?? null, crypto.randomBytes(20).toString("hex"), a.verdict ?? null,
        JSON.stringify(a.callouts ?? []), a.check ?? "pass", a.checkOutput ?? null,
        a.files?.[0] ?? 2, a.files?.[1] ?? 10, a.files?.[2] ?? 3, a.rejectNote ?? null, a.autoAccepted ?? false,
        a.status === "accepted" ? (a.autoAccepted ? "aiboard (auto)" : "owner") : null, a.checkExitCode ?? null],
    );
    return Number(r.rows[0].attempt_id);
  }

  /** Writes the file into the artifact store (same layout as FileArtifactStore) and links it as evidence. */
  async evidence(attemptId: number, kind: string, caption: string, content: Buffer | string, contentType: string, criterion: number | null = null) {
    const bytes = typeof content === "string" ? Buffer.from(content, "utf8") : content;
    const sha = crypto.createHash("sha256").update(bytes).digest("hex");
    const file = path.join(ARTIFACTS, sha.slice(0, 2), sha);
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, bytes);
    await this.db.query(
      `INSERT INTO step_evidence (attempt_id, seq, kind, caption, criterion_index, artifact_sha256, content_type, bytes)
       SELECT $1, COALESCE(MAX(seq), 0) + 1, $2, $3, $4, $5, $6, $7 FROM step_evidence WHERE attempt_id = $1`,
      [attemptId, kind, caption, criterion, sha, contentType, bytes.length],
    );
  }

  async attemptStatus(attemptId: number): Promise<{ status: string; reject_note: string | null }> {
    return (await this.db.query("SELECT status, reject_note FROM step_attempt WHERE attempt_id = $1", [attemptId])).rows[0];
  }
}

/** A real PNG (solid colour with a darker band) so an <img> has pixels to show. */
export function samplePng(width = 160, height = 90, rgb: [number, number, number] = [11, 107, 106]): Buffer {
  const row = (y: number) => {
    const r = Buffer.alloc(1 + width * 3);
    for (let x = 0; x < width; x++) {
      const band = y > height * 0.4 && y < height * 0.6;
      r[1 + x * 3] = band ? rgb[0] >> 1 : rgb[0];
      r[2 + x * 3] = band ? rgb[1] >> 1 : rgb[1];
      r[3 + x * 3] = band ? rgb[2] >> 1 : rgb[2];
    }
    return r;
  };
  const raw = Buffer.concat(Array.from({ length: height }, (_, y) => row(y)));
  const chunk = (type: string, data: Buffer) => {
    const len = Buffer.alloc(4);
    len.writeUInt32BE(data.length);
    const td = Buffer.concat([Buffer.from(type, "ascii"), data]);
    const crc = Buffer.alloc(4);
    crc.writeUInt32BE(zlib.crc32(td) >>> 0);
    return Buffer.concat([len, td, crc]);
  };
  const ihdr = Buffer.alloc(13);
  ihdr.writeUInt32BE(width, 0);
  ihdr.writeUInt32BE(height, 4);
  ihdr[8] = 8; // bit depth
  ihdr[9] = 2; // RGB
  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    chunk("IHDR", ihdr),
    chunk("IDAT", zlib.deflateSync(raw)),
    chunk("IEND", Buffer.alloc(0)),
  ]);
}

/**
 * Ends the e2e API's LISTEN connection (the one named by `AIBOARD_E2E_LISTENER`, see playwright.config.ts) so a test can watch
 * the live stream go down and come back. Matches that exact application name only: never a dev API's or another run's listener.
 * Returns how many backends it ended.
 */
export async function killLiveListener(): Promise<number> {
  const name = process.env.AIBOARD_E2E_LISTENER;
  if (!name) throw new Error("AIBOARD_E2E_LISTENER is not set; the e2e API's listener can't be told apart from another one.");
  const db = new pg.Client(dbConfig());
  await db.connect();
  try {
    const r = await db.query("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = $1 AND pid <> pg_backend_pid()", [name]);
    return r.rowCount ?? 0;
  } finally {
    await db.end();
  }
}

type Fixtures = { seed: Seed; owner: Page };

export const test = base.extend<Fixtures>({
  seed: async ({}, use) => {
    const s = await Seed.open();
    await use(s);
    await s.close();
  },
  // A signed-in owner: the dev-login cookie the API accepts only on loopback in Development.
  owner: async ({ page, context }, use) => {
    await context.addCookies([{ name: "aiboard_dev", value: DEV_KEY, domain: "127.0.0.1", path: "/", sameSite: "Strict", httpOnly: true }]);
    await use(page);
  },
});

export { expect };

export const projectUrl = (s: Seed, card?: string) => `/#/p/${s.project}` + (card ? `/c/${card}` : "");

/** The full card page for a card (`/full`). On a screen 64rem or wider a decision card opens as the split, so tests that assert full-card content (sections, history, timeline, the note box) open this. */
export const fullUrl = (s: Seed, card: string) => `${projectUrl(s, card)}/full`;

/** Accessibility scan (WCAG 2.1 AA, including colour contrast). Returns readable violations. */
export async function axe(page: Page): Promise<string[]> {
  const r = await new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21a", "wcag21aa"]).analyze();
  return r.violations.map((v) => `${v.id}: ${v.help} → ${v.nodes.slice(0, 3).map((n) => n.target.join(" ")).join(" | ")}`);
}

export const apiBase = `http://127.0.0.1:${PORT}`;
