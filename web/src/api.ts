// Typed client for the aiboard API (lambda/src/TaskBoard.Api). Auth is the Cloudflare Access
// cookie/header added by the edge; in local dev the API's DevUser stands in.

import { noteServerDate } from "./serverTime";

export type Project = { id: string; name: string };
export type Column = {
  name: string; gateType: string; pipelineOrder: number;
  /** Section keys an untrusted step writes before sending the card here: the owner reads them in this column. */
  reviewSections?: string[] | null;
};
/**
 * Why a card waits for a provider's quota (P4-3), computed by the server. `resetsAt`: from the CLI when it said so;
 * `nextTryAt`: the reset, else the next probe. `needsOwner`: asked to choose. `decided`: "wait" (stop asking) or "substitute"
 * (the card runs on the alternative at its next pickup). `episode` goes back with a decision so a stale page is refused.
 */
export type QuotaWait = {
  reason: "quota"; family: string; provider: string; resetsAt: string | null; nextTryAt: string | null; limitType: string | null;
  policy: "wait" | "ask"; needsOwner: boolean; canSubstitute: boolean; substituteProvider: string | null;
  decided: "wait" | "substitute" | null; episode: string;
};
/**
 * No running worker can run the card (P4-2). `missing`: what the closest running worker still lacks (requirement texts such as
 * "gpu", "harness:codex", "ram>=16" or an owner tag); `workers`: how many are running. Never asks the owner anything.
 */
export type CapabilityWait = { reason: "capability"; missing: string[]; workers: number; needsOwner: false };
/**
 * A Claude, Codex or local-model slot is full, or the GPU is in use outside the board (P4-4). `held` of `capacity` slots are
 * taken; `heldBy` names up to three cards of this project, `otherHolders` counts the rest (other projects' are never named).
 * Names and reasons are plain text. Never asks the owner anything.
 */
export type ResourceWait = {
  reason: "resource"; needsOwner: false;
  resource: {
    resource: string; display: string; held: number; capacity: number; external: boolean;
    externalReason: string | null; externalDetail: string | null;
    heldBy: { cardId: string; title: string }[]; otherHolders: number;
  };
};
export type Wait = QuotaWait | CapabilityWait | ResourceWait;
export type QuotaChoice = "wait" | "substitute" | "try_now";
export type CardSummary = {
  id: string;
  title: string;
  column: string;
  labels: string[];
  assignees: string[];
  fields: Record<string, string>;
  parentId: string | null;
  steps?: StepProgress | null;
  question?: { header: string | null; question: string; count: number } | null;
  /** A worker holds a live claim and the card is still in the column it claimed it in. */
  working?: { by: string; since: string; until: string } | null;
  /** Card type key ("story", "task"); null = untyped. A column, not a label. */
  type: string | null;
  /** "P0".."P9", or null. */
  priority: string | null;
  estimate: number | null;
  /** When the card entered its current column (moves only). */
  waitingSince?: string | null;
  /** Open cards that depend on this one (counted whether or not the workflow enforces dependencies). */
  unblocks?: number;
  /** Set while the card waits for a provider's quota. */
  wait?: Wait | null;
};
export type QuestionOption = {
  label: string; description?: string | null; pros?: string[] | null; cons?: string[] | null;
  ramifications?: string | null; recommended?: boolean; moveTo?: string | null;
};
export type Question = {
  id: number; seq: number; askedIn: string; header: string | null; question: string; context: string | null;
  multiSelect: boolean; options: QuestionOption[];
  evidence: { sha256: string; contentType: string; kind: Evidence["kind"]; caption: string; bytes: number }[];
};
export type Answer = { questionId: number; selected: number[]; text: string | null };
export type StepProgress = {
  done: number; total: number; currentLabel: string | null; currentTitle: string | null; currentStatus: string | null;
  /** The newest attempt number of the current step; null before the first attempt. */
  currentAttempt?: number | null;
};
/** One history line: kind "comment" is a person; any other kind is the worker's run log (card_event). */
export type HistoryEntry = {
  kind: string; step: string | null; author: string; body: string; createdAt: string; isAgent: boolean;
  /** The run-log event id; null for a person's comment. */
  eventId: number | null; state: string | null; outcome: string | null;
  /** Written during an untrusted step's run (outside content); never shown to a later agent. */
  untrusted?: boolean;
};
/**
 * Which events are the proof for the decision the card waits on, resolved by the server from the workflow.
 * `events`: `eventIds` (headline first, then gate events of the same run); `structured`: plan, step and question decisions
 * carry their own proof; `missing`: nothing recorded matches; `none`: the column asks nothing of the owner.
 */
/** The merge of a finished card, resolved by the server. Null unless the card is in a terminal column. */
export type MergeReceipt = {
  status: "recorded" | "unavailable";
  reason: "no_receipt" | "older_tip" | "not_merged" | null;
  branch: string | null; mergedSha: string | null; acceptedSha: string | null; recordedAt: string | null;
};
export type DecisionProof ={ status: "events" | "structured" | "missing" | "none"; eventIds: number[]; sectionKey: string | null };
export type CardRef = { id: string; title: string | null; column?: string | null };
/** One agent-written (or owner-edited) part of a card. `contentHash` is sent back as `baseHash` when editing. */
export type Section = {
  key: string; title: string; content: string; contentHash: string;
  updatedBy: string; updatedKind: "agent" | "owner"; updatedAt: string;
  /** Outside content (a step marked untrusted wrote it). Agents see it only if a later step asks for it. */
  untrusted?: boolean;
};
/** A prerequisite of the card; `satisfied` follows the worker's rule. `type` and `working` say what is available on it. */
export type Blocker = {
  id: string; title: string | null; column: string | null; satisfied: boolean;
  type: string | null; working: { by: string; since: string; until: string } | null;
};
/** `enforced`: the worker refuses to run a blocked card. `holdsAt`: the columns where it does. */
export type DependencyGate = { enforced: boolean; holdsAt: string[] };
/** One web tool call of a research run. `arg` (a URL or a query) and `reason` are agent-chosen text: show them as plain text only. */
export type WebCall = {
  callId: string; tool: string; arg: string; verdict: "allowed" | "denied"; reason: string | null;
  /** A known refusal code in words; an unknown one is repeated as text. */
  reasonText: string | null; status: number; bytes: number;
  /** Set only while the page text is still stored. */
  textSha: string | null;
};
/** `seeds`: the URLs the run was allowed to start from (the brief's); null = not recorded. */
export type WebRun = { runId: string; at: string; seeds: string[] | null; calls: WebCall[] };
export type WebTools = { runs: WebRun[] };
export type CardDetail = {
  card: CardSummary;
  /** Web tool calls of the card's research runs, newest run first; null when it has none. */
  webTools?: WebTools | null;
  /** The brief: only what people wrote. Agent output is in `sections`. */
  body: string;
  sections: Section[];
  history: HistoryEntry[];
  parent: CardRef | null;
  children: CardRef[];
  blockedBy: Blocker[];
  dependencyGate: DependencyGate;
  decisionProof: DecisionProof;
  merge: MergeReceipt | null;
};

export type Evidence = {
  id: number; seq: number; kind: "image" | "video" | "markdown" | "diff" | "log"; caption: string;
  criterionIndex: number | null; sha256: string; contentType: string; bytes: number;
  /** Computed by the server. "server" only for a diff; every log, image and note is "agent", whatever its caption says. */
  source?: "agent" | "server";
  /** A log whose bytes equal the attempt's recorded check output: shown once, from `checkOutput`. */
  duplicatesCheckOutput?: boolean;
};
export type Callout = { level: "BLOCKER" | "CAUTION" | "NOTE"; text: string };
export type Attempt = {
  id: number; n: number; status: string; ownerNote: string | null;
  baseSha: string | null; commitSha: string | null; verdict: string | null; detail: string | null;
  callouts: Callout[]; checkStatus: "pass" | "fail" | "error" | "none" | null; checkExitCode: number | null; checkOutput: string | null;
  filesChanged: number | null; linesAdded: number | null; linesRemoved: number | null;
  decidedBy: string | null; decidedAt: string | null; rejectNote: string | null; autoAccepted: boolean;
  startedAt: string; finishedAt: string | null; evidence: Evidence[];
};
export type Step = {
  id: number; seq: number; label: string; title: string; doneCriteria: string[]; checkCommand: string | null;
  proof: string; needsOwner: boolean; kind: "planned" | "fix"; status: string; stale: boolean; attempts: Attempt[];
  reworkRound: number | null;
};
export type StepsInfo = { approvalMode: "checkpoints" | "every_step"; contractStatus: string | null; steps: Step[] };

/** The card a worker holds right now (the working rule). `secondsLeft` is the lease left when the response was made. */
export type WorkerCard = { id: string; title: string; column: string; workingSince: string; secondsLeft: number };
/**
 * One worker process. `status` is derived by the server on the database clock; `secondsSinceSeen` is its age when the response
 * was made (the page adds the time since). Names, hosts and versions are plain text.
 */
export type Worker = {
  id: string; name: string; host: string; os: string; mode: string; version: string;
  state: "running" | "stopping" | "stopped"; status: "running" | "stopping" | "stopped" | "lost";
  startedAt: string; secondsSinceSeen: number; card: WorkerCard | null;
  /** What it can run (P4-2). `known` false = an older build that has not reported it. All text is plain. */
  can?: WorkerCan | null;
};
export type WorkerCan = {
  known: boolean; os: string | null; ramGb: number; cpu: number; gpuName: string | null; vramGb: number; flags: string[];
  /** When the set last changed. */
  at: string | null;
};
/**
 * A shared resource (P4-4): the Claude or Codex login (counted across every project and worker), or the local model or the GPU
 * (counted per machine, one row per machine, `host` set). `holders` name a worker and a card of this project when known; a slot
 * held by another project shows no card. `external`: something outside the board is using it. All text is plain.
 */
export type ResourceRow = {
  id: string; name: string; scope: "global" | "host"; host: string | null; capacity: number; held: number;
  holders: { worker: string | null; cardId: string | null; cardTitle: string | null }[];
  external: { reason: string; detail: string | null } | null;
};
export type WorkersInfo = { lostAfterSeconds: number; workers: Worker[]; resources?: ResourceRow[] | null };

export class ApiError extends Error {
  constructor(public status: number, message: string) {
    super(message);
  }
}

/** A change (POST, PUT) got no answer in time: it may or may not have happened. The page re-reads before anything else is sent. */
export class UnconfirmedError extends Error {
  constructor() {
    super("Couldn't confirm your decision. Check the card below before trying again.");
  }
}

/** Changes give up after this long (request and body); reads are left to the browser. */
const MUTATION_TIMEOUT_MS = 30_000;

async function call<T>(method: string, path: string, body?: unknown): Promise<T> {
  if (method === "GET") return settle<T>(await fetch(path, { method, credentials: "same-origin" }));
  const ctl = new AbortController();
  const timer = setTimeout(() => ctl.abort(), MUTATION_TIMEOUT_MS);
  try {
    const res = await fetch(path, {
      method,
      headers: body === undefined ? undefined : { "Content-Type": "application/json" },
      body: body === undefined ? undefined : JSON.stringify(body),
      credentials: "same-origin",
      signal: ctl.signal,
    });
    return await settle<T>(res);
  } catch (e) {
    if (ctl.signal.aborted) throw new UnconfirmedError();
    throw e;
  } finally {
    clearTimeout(timer);
  }
}

async function settle<T>(res: Response): Promise<T> {
  noteServerDate(res.headers.get("date"));
  if (!res.ok) {
    let message = `${res.status} ${res.statusText}`;
    try {
      const j = await res.json();
      if (j?.error) message = j.error;
    } catch {
      /* not JSON */
    }
    if (res.status === 401) message = "You are signed out. Reload the page to sign in again.";
    throw new ApiError(res.status, message);
  }
  return res.status === 204 || res.status === 201 && res.headers.get("content-length") === "0"
    ? (undefined as T)
    : ((await res.json()) as T);
}

const p = (project: string) => `/api/projects/${encodeURIComponent(project)}`;

export const api = {
  me: () => call<{ name: string }>("GET", "/api/me"),
  workflow: () => call<Column[]>("GET", "/api/workflow"),
  projects: () => call<Project[]>("GET", "/api/projects"),
  createProject: (id: string, name: string) => call<Project>("POST", "/api/projects", { id, name }),
  cards: (project: string) => call<CardSummary[]>("GET", `${p(project)}/cards`),
  workers: (project: string) => call<WorkersInfo>("GET", `${p(project)}/workers`),
  card: (project: string, id: string) => call<CardDetail>("GET", `${p(project)}/cards/${encodeURIComponent(id)}`),
  createCard: (project: string, req: { title: string; body: string; type?: string; parentId?: string }) =>
    call<{ id: string }>("POST", `${p(project)}/cards`, req),
  editSection: (project: string, id: string, key: string, content: string, baseHash: string) =>
    call<Section>("PUT", `${p(project)}/cards/${encodeURIComponent(id)}/sections/${encodeURIComponent(key)}`, { content, baseHash }),
  move: (project: string, id: string, column: string) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/move`, { column }),
  comment: (project: string, id: string, body: string) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/comments`, { body }),
  steps: (project: string, id: string) => call<StepsInfo>("GET", `${p(project)}/cards/${encodeURIComponent(id)}/steps`),
  setApprovalMode: (project: string, id: string, mode: StepsInfo["approvalMode"]) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/approval-mode`, { mode }),
  /** A decision that is a note and a move, in one transaction; refused (409) if the card left `fromColumn`. */
  // fromColumnEnteredAt is the card's waitingSince as displayed, sent back unchanged: a card that left the column and
  // came back has a newer one, and the decision is refused.
  decide: (project: string, id: string, fromColumn: string, to: string, note: string, fromColumnEnteredAt?: string | null) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/decide`,
      { fromColumn, to, note: note || null, fromColumnEnteredAt: fromColumnEnteredAt ?? null }),
  /** Quota decision for a card waiting on a provider; 409 when the quota state or the card changed since the owner looked. */
  quotaDecision: (project: string, id: string, choice: QuotaChoice, episode: string) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/quota-decision`, { choice, episode }),
  /** `stepIds` = the plan the owner was shown; the server refuses (409) if the plan was replaced since. */
  approveContract: (project: string, id: string, stepIds: number[]) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/contract/approve`, { stepIds }),
  rejectContract: (project: string, id: string, note: string) =>
    call<void>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/contract/reject`, { note }),
  acceptAttempt: (project: string, attemptId: number) => call<void>("POST", `${p(project)}/attempts/${attemptId}/accept`),
  rejectAttempt: (project: string, attemptId: number, note: string) =>
    call<void>("POST", `${p(project)}/attempts/${attemptId}/reject`, { note }),
  questions: (project: string, id: string) => call<Question[]>("GET", `${p(project)}/cards/${encodeURIComponent(id)}/questions`),
  answer: (project: string, id: string, answers: Answer[]) =>
    call<{ movedTo: string | null }>("POST", `${p(project)}/cards/${encodeURIComponent(id)}/questions/answers`, { answers }),
  artifactUrl: (project: string, sha: string) => `${p(project)}/artifacts/${sha}`,
  /** The text of a page a research run fetched; served as plain text. */
  webTextUrl: (project: string, id: string, sha: string) => `${p(project)}/cards/${encodeURIComponent(id)}/web-text/${sha}`,
};
