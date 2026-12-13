// Board rules the UI needs on top of the workflow columns: who a card is waiting on, which
// moves to offer, and how to turn history entries (comments and run-log events) into short, labelled history chunks.

import type { CardSummary, Column, HistoryEntry, MergeReceipt, QuotaWait, ResourceWait, Wait } from "./api";
import { serverNow } from "./serverTime";

export type Lane = "you" | "agents" | "queued" | "backlog" | "done" | "other";

/**
 * Where a card sits on the home screen. A card a worker is running stays in its stage column, so
 * "working" comes from the claim (`card.working`), not the column. Unclaimed agent stages and
 * the merge stage are "queued".
 */
export function laneOf(card: CardSummary, columns: Column[]): Lane {
  if (card.working) return "agents";
  // A card waiting for a provider's quota (P4-3): it needs the owner only while they are asked; otherwise it is queued.
  if (card.wait) return card.wait.needsOwner ? "you" : "queued";
  const column = card.column;
  const c = columns.find((x) => x.name === column);
  if (!c) return "other";
  switch (c.gateType) {
    case "manual_gate":
      return "you";
    case "holding":
      // "Waiting for Tasks" waits on child cards, not on the owner.
      return column.startsWith("Waiting") ? "other" : "you";
    case "agent_run":
    case "step_loop":
    case "system_merge":
      return "queued";
    case "manual_entry":
      return "backlog";
    case "terminal":
      return "done";
    default:
      return "other";
  }
}

export const laneText: Record<Lane, string> = {
  you: "Needs you",
  agents: "Agent working",
  queued: "Queued for an agent",
  backlog: "Backlog",
  done: "Done",
  other: "Waiting",
};

/** Short name of the stage a card is in: "Ready for Design" -> "design", "Approved" -> "merge". */
export function stageName(column: string): string {
  if (column.startsWith("Ready for ")) return column.slice("Ready for ".length).toLowerCase();
  if (column === "Steps") return "steps";
  if (column === "Approved") return "merge";
  return column;
}

/**
 * How long a worker has had the card: "under a minute", "12 min", "2 h 5 min", "3 d". `sinceMs`/`nowMs` are epoch ms in
 * server time (see serverTime.ts). Clamped at zero. This is elapsed time, never an estimate of what is left.
 */
export function elapsed(sinceMs: number, nowMs: number): string {
  const minutes = Math.max(0, Math.floor((nowMs - sinceMs) / 60_000));
  if (minutes < 1) return "under a minute";
  if (minutes < 60) return `${minutes} min`;
  if (minutes < 24 * 60) {
    const m = minutes % 60;
    return `${Math.floor(minutes / 60)} h${m ? ` ${m} min` : ""}`;
  }
  return `${Math.floor(minutes / 1440)} d`;
}

/** Tag text for a card an agent is running, e.g. "Agent working · design · 12 min". Without a claim time it is the stage only. */
export function workingTag(card: CardSummary, nowMs: number = serverNow()): string {
  const base = `Agent working · ${stageName(card.column)}`;
  const since = card.working ? Date.parse(card.working.since) : NaN;
  return Number.isNaN(since) ? base : `${base} · ${elapsed(since, nowMs)}`;
}

/** Plain-language question the owner answers for a card in their lane. */
export function askFor(card: CardSummary, columns: Column[] = []): string {
  const c = card.column;
  if (card.wait?.reason === "quota" && card.wait.needsOwner) {
    const alt = card.wait.substituteProvider ?? "the alternative";
    return `${card.wait.provider} quota is out${resetPhrase(card.wait)}. Wait, or run this step on ${alt}?`;
  }
  const canSplit = columns.length === 0 || columns.some((col) => col.name === "Ready for Tasking");
  if (c === "Designed") return isStory(card) && canSplit ? "Approve the design and split it into tasks?" : "Approve the design?";
  if (c === "Tested") return "Approve and merge?";
  if (c === "Contract Review") return "Approve the plan for this task?";
  if (c === "Research Review") return "Check the research and its sources.";
  if (c === "Step Review") {
    const p = card.steps;
    if (p?.currentLabel) {
      return `Step ${p.currentLabel}${p.currentAttempt ? `, attempt ${p.currentAttempt}` : ""} is ready for you to check.`;
    }
    return "A step is ready for you to check.";
  }
  if (c === "Review Questions") return "Code review keeps finding problems. Send it back with guidance, or accept it as is.";
  if (c.endsWith("Questions")) return "The agent has questions. Write your answer, then send it back.";
  if (c === "Error") return "The run failed. Read what happened, then retry it from a stage or park it.";
  if (c === "Backlog") return "Ready for an agent to design?";
  return "";
}

export type Action = { label: string; to: string; primary?: boolean };

/** Columns an Error card can be retried from: where an agent, the step loop or the merge picks a card up. */
export const retryStages = (columns: Column[]): string[] =>
  columns.filter((c) => c.gateType === "agent_run" || c.gateType === "step_loop" || c.gateType === "system_merge").map((c) => c.name);

/** The stage the failed run was in, when it is one of the listed columns; otherwise nothing is preselected. */
export const failedStage = (headline: Chunk | undefined, stages: string[]): string =>
  headline?.state && stages.includes(headline.state) ? headline.state : "";

/**
 * Suggested moves for a card, limited to columns that exist in the loaded workflow (the step
 * workflow approves a design into "Ready for Contract"; the classic one into implementation).
 * Every move is still checked by the API.
 */
export function actionsFor(card: CardSummary, columns: Column[] = []): Action[] {
  const has = (name: string) => columns.length === 0 || columns.some((c) => c.name === name);
  return suggested(card, has).filter((a) => has(a.to));
}

function suggested(card: CardSummary, has: (name: string) => boolean): Action[] {
  switch (card.column) {
    case "Backlog":
      return [
        { label: "Send to design", to: "Ready for Design", primary: true },
        { label: "Start research", to: "Ready for Research" },
      ];
    case "Research Review":
      return [
        { label: "Continue to design", to: "Ready for Design", primary: true },
        { label: "Redo research", to: "Ready for Research" },
      ];
    case "Designed":
      return [
        isStory(card) && has("Ready for Tasking")
          ? { label: "Approve, split into tasks", to: "Ready for Tasking", primary: true }
          : has("Ready for Contract")
            ? { label: "Approve, plan the steps", to: "Ready for Contract", primary: true }
            : { label: "Approve, start building", to: "Ready for Implementation", primary: true },
        { label: "Redo design", to: "Ready for Design" },
      ];
    case "Design Questions":
      return [{ label: "Send back to design", to: "Ready for Design", primary: true }];
    case "Implementation Questions":
      return [{ label: "Send back to build", to: "Ready for Implementation", primary: true }];
    case "Tested":
      return [
        { label: "Approve and merge", to: "Approved", primary: true },
        has("Steps")
          ? { label: "Send back to code review", to: "Ready for Code Review" }
          : { label: "Send back to build", to: "Ready for Implementation" },
      ];
    case "Review Questions":
      return [
        { label: "Send back to code review", to: "Ready for Code Review", primary: true },
        { label: "Accept as is", to: "Tested" },
      ];
    case "Error":
      return [{ label: "Park in backlog", to: "Backlog" }];
    default:
      return [];
  }
}

export const isStory = (card: CardSummary) => card.type === "story";
export const isEpic = (card: CardSummary) => card.type === "epic";

export function kindOf(card: CardSummary): string {
  if (isEpic(card)) return "Epic";
  if (isStory(card)) return "Story";
  return "Task";
}

/** "Task · P1 · Estimate 3 · in Step Review" (priority and estimate only when set); "Task in Tested" with neither. */
export function whereLine(card: CardSummary): string {
  const extra = [card.priority, card.estimate !== null && card.estimate !== undefined ? `Estimate ${card.estimate}` : null]
    .filter((x): x is string => !!x);
  return extra.length === 0
    ? `${kindOf(card)} in ${card.column}`
    : `${[kindOf(card), ...extra].join(" · ")} · in ${card.column}`;
}

/** "14:05" in the owner's locale, from an ISO time. */
export const clock = (iso: string) => new Date(iso).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });

export type Chunk = {
  title: string; kind: string; text: string; author: string; when: Date; isAgent: boolean; eventId: number | null;
  /** The workflow state the run was in (a run note from a failed run names where it failed); null for people's comments. */
  state: string | null;
  /** From an untrusted step's run (outside content): the history line says so in words. */
  untrusted?: boolean;
};

/** One history chunk per entry. The server says what it is: kind "comment" is a person, anything else is the worker's run log. */
export function toChunk(e: HistoryEntry): Chunk {
  const when = new Date(e.createdAt);
  // Plain text only (agent output is untrusted, HTML comments and all); drop markdown bold markers that read as noise.
  const raw = e.body.replaceAll("**", "").trim();
  if (e.kind === "comment") return { title: "Comment", kind: "human", text: raw, author: e.author, when, isAgent: false, eventId: null, state: null };

  const kind = e.kind;
  const step = (e.step ?? "").replaceAll("_", " ");
  const titles: Record<string, string> = {
    step: step ? `Step: ${step}` : "Step",
    gate: "Gate check",
    optional: step ? `Specialist review: ${step}` : "Specialist review",
    run: "Run note",
    cache_hit: step ? `Reused earlier result: ${step}` : "Reused earlier result",
    dependency_blocked: "Blocked by another card",
    step_loop: step === "done" ? "All steps accepted" : step === "halt" ? "Step stopped" : step === "rework" ? "Code review fixes" : step ? `Step ${step}` : "Step",
    completion_progress: "Progress",
    created_ticket_dedupe: "Created tickets",
    candidate: "Candidate run",
    shutdown_notice: "Run paused",
    rate_limit_notice: "Rate limited",
    cross_card_notification: "Note from another card",
    tool: "Web tools",
  };
  return { title: titles[kind] ?? kind.replaceAll("_", " "), kind, text: stripBoilerplate(raw), author: e.author, when, isAgent: true, eventId: e.eventId ?? null, state: e.state ?? null, untrusted: e.untrusted === true };
}

/** Consecutive identical lines become one line followed by "… (repeated N times)" (N = how many there were). */
export function foldRepeats(text: string): string {
  const out: string[] = [];
  const lines = text.split("\n");
  for (let i = 0; i < lines.length; ) {
    let j = i + 1;
    while (j < lines.length && lines[j] === lines[i] && lines[i].trim() !== "") j++;
    out.push(lines[i]);
    if (j - i > 1) out.push(`… (repeated ${j - i} times)`);
    i = j;
  }
  return out.join("\n");
}

const STACK_LINE = /^\s+at\s/;
/** Shown stack lines before the rest folds. */
const STACK_SHOWN = 2;

/**
 * A failure's text for reading: repeats folded, and stack lines (`   at Loader.Read (…)`) after the first two moved out,
 * so the cause reads first. `stack` holds the folded lines in order; plain text.
 */
export function foldError(text: string): { text: string; stack: string[] } {
  const kept: string[] = [];
  const stack: string[] = [];
  let seen = 0;
  for (const line of foldRepeats(text).split("\n")) {
    if (STACK_LINE.test(line) && ++seen > STACK_SHOWN) stack.push(line);
    else kept.push(line);
  }
  return { text: kept.join("\n").trim(), stack };
}

// Agent comments open with routing lines the owner never needs ("implementer in Implementing
// (Logan Fuller on HOST):", "Step: implement", "## Agent Complete", "---"). Drop them so each
// entry starts with what the agent actually said; markdown heading marks become plain text.
const boilerplate = [/^\S+ in .+ \(.+ on .+\):$/, /^Step: \S+$/, /^#*\s*Agent Complete$/i, /^-{3,}$/];

function stripBoilerplate(text: string): string {
  const lines = text.split("\n");
  let i = 0;
  while (i < lines.length && (lines[i].trim() === "" || boilerplate.some((re) => re.test(lines[i].trim())))) i++;
  const rest = lines.slice(i).map((l) => l.replace(/^#{1,6}\s+/, ""));
  return rest.join("\n").trim() || text;
}

/** Splits agent text into a one-line verdict and the rest. Skips "Outcome: X" status lines. */
export function splitVerdict(text: string): { verdict: string; rest: string } {
  const lines = text.split("\n").map((l) => l.trim()).filter(Boolean).filter((l) => !/^outcome:\s*\w+$/i.test(l));
  if (lines.length === 0) return { verdict: "", rest: "" };
  return { verdict: lines[0], rest: lines.slice(1).join("\n") };
}

const short = (sha: string) => sha.slice(0, 12);

/**
 * Bottom line for finished cards, from the merge the server resolved (the worker's receipt, matched to the accepted tip),
 * never from text. "not_merged" (no merge ever ran) is plain "Done.".
 */
export function outcomeLine(lane: Lane, merge: MergeReceipt | null | undefined): string {
  if (lane !== "done") return "";
  if (!merge || merge.reason === "not_merged") return "Done.";
  if (merge.status === "recorded" && merge.mergedSha) {
    const tip = merge.acceptedSha ? ` (accepted step tip ${short(merge.acceptedSha)})` : "";
    return `Done. Merge recorded on ${merge.branch ?? "the default branch"}: commit ${short(merge.mergedSha)}${tip}.`;
  }
  const why = merge.reason === "older_tip" ? "the receipt is for older work" : "no receipt recorded";
  return `Done · merge receipt unavailable (${why}).`;
}

/** What the owner sees after a move, so they never have to infer whether it worked. */
export function receiptFor(to: string, posted: boolean, from?: string): string {
  const sent = posted ? "Answer sent. " : "";
  if (from === "Error" && to !== "Backlog") return `${sent}Retrying from ${to}. The agent picks the card up again.`;
  if (to === "Ready for Contract") return `${sent}Design approved. An agent now splits the work into small steps for you to approve.`;
  if (to.startsWith("Ready for ")) {
    const stage = to.slice("Ready for ".length).toLowerCase();
    return `${sent}Queued for ${stage}. Next update when the agent finishes ${stage}.`;
  }
  if (to === "Tested") return `${sent}Accepted as is. The card now waits for your final approval.`;
  if (to === "Approved") return `${sent}Approved. Merge queued; the card moves to Done when it lands.`;
  if (to === "Backlog") return `${sent}Parked in backlog.`;
  return `${sent}Moved to ${to}.`;
}

/** What the main action will do, said before the owner taps it (the receipt says it again afterwards, `receiptFor`). */
export function consequenceFor(to: string): string {
  if (to === "Ready for Contract") return "Approving lets an agent split the work into small steps for you to approve.";
  if (to.startsWith("Ready for ")) {
    const stage = to.slice("Ready for ".length).toLowerCase();
    return `This queues the card for ${stage}. You hear back when the agent finishes ${stage}.`;
  }
  if (to === "Tested") return "This accepts the work as it is; the card then waits for your final approval.";
  if (to === "Approved") return "Approval queues the merge. The worker records the commit after it lands.";
  if (to === "Backlog") return "This parks the card in the backlog.";
  return `This moves the card to ${to}.`;
}

/** "Step 2 of 5: Add the greeting", or "All 5 steps accepted". Empty when the card has no steps. */
export function stepLine(card: CardSummary): string {
  const p = card.steps;
  if (!p || p.total === 0) return "";
  if (p.done === p.total) return p.total === 1 ? "1 step accepted" : `All ${p.total} steps accepted`;
  return `Step ${p.done + 1} of ${p.total}: ${p.currentTitle ?? ""}`.trimEnd();
}

/** The agent's first open question, as the home screen shows it. */
export function questionLine(q: NonNullable<CardSummary["question"]>): string {
  const more = q.count > 1 ? ` (+${q.count - 1} more)` : "";
  return `${q.header ? `${q.header}: ` : ""}${q.question}${more}`;
}

// Step reviews block an agent mid-task, so they come before end-of-task approvals.
// A quota question (P4-3) ranks with step reviews: it holds an agent's work, and the answer is quick.
const urgency = (c: CardSummary) =>
  c.column === "Error" ? 0 : c.column.endsWith("Questions") ? 1 : c.column === "Step Review" || c.wait?.needsOwner ? 2 : 3;
const prio = (c: CardSummary) => {
  const m = /^P(\d)$/i.exec(c.priority ?? "");
  return m ? Number(m[1]) : 9;
};
/** Milliseconds since the epoch the card entered its column; cards with no value sort as newest. */
const enteredAt = (c: CardSummary) => (c.waitingSince ? Date.parse(c.waitingSince) : Number.MAX_SAFE_INTEGER);
const dependents = (c: CardSummary) => c.unblocks ?? 0;

/**
 * Owner-queue order: urgency (failures, agent questions, step reviews, approvals), then priority, then the cards that
 * the most open tasks depend on, then whoever has waited longest, then card number.
 */
export function rankForOwner(cards: CardSummary[]): CardSummary[] {
  return [...cards].sort((a, b) =>
    urgency(a) - urgency(b) || prio(a) - prio(b) || dependents(b) - dependents(a)
    || enteredAt(a) - enteredAt(b) || Number(a.id) - Number(b.id));
}

/**
 * When a quota comes back, in the owner's local time: "14:00" today, "Mon 14 Dec, 09:00" on another day. Never a guess: an unknown
 * reset has its own wording (`resetPhrase`).
 */
export function resetStamp(iso: string, now: Date = new Date(serverNow())): string {
  const d = new Date(iso);
  // h23, not hour12:false: some locales print midnight as "24:00" with the latter.
  const time = d.toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit", hourCycle: "h23" });
  if (d.toDateString() === now.toDateString()) return time;
  // Fixed order, whatever the locale: "Mon 14 Dec, 09:00".
  const part = (type: Intl.DateTimeFormatPartTypes) =>
    new Intl.DateTimeFormat(undefined, { weekday: "short", day: "numeric", month: "short" }).formatToParts(d).find((p) => p.type === type)?.value ?? "";
  return `${part("weekday")} ${part("day")} ${part("month")}, ${time}`;
}

/** " until 14:00", or ", reset time unknown (trying again at 14:30)". Follows "quota is out". */
export function resetPhrase(w: QuotaWait): string {
  if (w.resetsAt) return ` until ${resetStamp(w.resetsAt)}`;
  if (w.nextTryAt) return `, reset time unknown (trying again at ${resetStamp(w.nextTryAt)})`;
  return "";
}

const HARNESS: Record<string, string> = { claude: "the Claude harness", codex: "the Codex harness", qwen: "the local Qwen harness" };
const OS: Record<string, string> = { windows: "Windows", linux: "Linux", macos: "macOS" };

/**
 * One requirement in plain words (P4-2): "gpu" is "a GPU", "ram>=16" is "16 GB of memory". Known names get a plain form; an
 * owner's tag is shown as it is (plain text, never markup).
 */
export function requirementText(req: string): string {
  const num = /^(ram|vram|cpu)>=(\d+)$/.exec(req);
  if (num) {
    const n = num[2];
    return num[1] === "ram" ? `${n} GB of memory` : num[1] === "vram" ? `${n} GB of GPU memory` : `${n} CPU cores`;
  }
  if (req === "gpu") return "a GPU";
  if (req === "docker") return "Docker";
  if (req === "executor:stub") return "the stub executor";
  if (req.startsWith("harness:")) return HARNESS[req.slice(8)] ?? req;
  if (req.startsWith("os:")) return OS[req.slice(3)] ?? req;
  return req;
}

/** "a GPU", "a GPU and Docker", "a GPU, Docker and godot". */
export function missingPhrase(missing: string[]): string {
  const parts = missing.map(requirementText);
  return parts.length <= 1 ? (parts[0] ?? "") : `${parts.slice(0, -1).join(", ")} and ${parts[parts.length - 1]}`;
}

/** "waiting for a worker with a GPU": the short form after a stage name or after "Waiting". */
export function capabilityPhrase(w: Wait): string {
  return w.reason === "capability" ? `waiting for a worker with ${missingPhrase(w.missing)}` : "";
}

/** What the card waits for, in words: "a free Claude slot" for a login, "the GPU" or "the local model" otherwise. */
function resourceWhat(w: ResourceWait): string {
  const r = w.resource;
  return r.display === "Claude" || r.display === "Codex" ? `a free ${r.display} slot` : r.display;
}

/** "Waiting for a free Claude slot (2 of 2 in use)" / "Waiting for the GPU (in use outside the board)". */
export function resourceTag(w: ResourceWait): string {
  const r = w.resource;
  return `Waiting for ${resourceWhat(w)} (${r.external ? "in use outside the board" : `${r.held} of ${r.capacity} in use`})`;
}

/** The short form after a stage name: "waiting for a Claude slot", "waiting for the GPU". */
export function resourcePhrase(w: Wait): string {
  if (w.reason !== "resource") return "";
  const r = w.resource;
  return r.display === "Claude" || r.display === "Codex" ? `waiting for a ${r.display} slot` : `waiting for ${r.display}`;
}

/** Tag text for a card waiting for quota: "Waiting for Claude quota · resets 14:00"; for a worker: "Waiting for a worker with a GPU". */
export function waitTag(w: Wait): string {
  if (w.reason === "capability") return `Waiting for a worker with ${missingPhrase(w.missing)}`;
  if (w.reason === "resource") return resourceTag(w);
  if (w.decided === "substitute") return `Will run on ${w.substituteProvider ?? "the alternative"}`;
  if (w.resetsAt) return `Waiting for ${w.provider} quota · resets ${resetStamp(w.resetsAt)}`;
  if (w.nextTryAt) return `Waiting for ${w.provider} quota · reset time unknown, trying again at ${resetStamp(w.nextTryAt)}`;
  return `Waiting for ${w.provider} quota`;
}

/** "09:14" for today, "Tue 09:14" for another day. */
function stamp(ms: number, now: Date): string {
  const d = new Date(ms);
  const time = d.toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit", hour12: false });
  return d.toDateString() === now.toDateString() ? time : `${d.toLocaleDateString(undefined, { weekday: "short" })} ${time}`;
}

/** How long a card has been in its column: "10 min", "3 h", "2 d". Null when the server gave no time. */
export function waited(card: CardSummary, now: Date = new Date()): { ago: string; since: string } | null {
  if (!card.waitingSince) return null;
  const ms = Date.parse(card.waitingSince);
  if (Number.isNaN(ms)) return null;
  const minutes = Math.max(0, Math.floor((now.getTime() - ms) / 60_000));
  const ago = minutes < 1 ? "under a minute" : minutes < 60 ? `${minutes} min` : minutes < 48 * 60 ? `${Math.floor(minutes / 60)} h` : `${Math.floor(minutes / 1440)} d`;
  return { ago, since: stamp(ms, now) };
}

/**
 * The one reason the first card is first: the factor that separates it from the second, in the order the queue is sorted by.
 * `sorted` is already in `rankForOwner` order. A single card has no rival, so it says how long it has waited.
 */
export function rankReason(sorted: CardSummary[], now: Date = new Date()): string {
  const [a, b] = sorted;
  if (!a) return "";
  if (!b) {
    const w = waited(a, now);
    return w ? `Waiting since ${w.since} (${w.ago}).` : "";
  }
  if (urgency(a) !== urgency(b)) {
    if (urgency(a) === 0) return "First: a failed run stops this card until you act.";
    if (urgency(a) === 1) return "First: an agent is waiting for your answer.";
    if (urgency(a) === 2) return "First: an agent is paused mid-task until you check this step.";
  }
  if (prio(a) !== prio(b)) return `First: priority ${a.priority}.`;
  if (dependents(a) !== dependents(b)) {
    const n = dependents(a);
    return `First: ${n} open ${n === 1 ? "task depends" : "tasks depend"} on this.`;
  }
  if (enteredAt(a) !== enteredAt(b)) {
    const w = waited(a, now);
    return w ? `First: waiting longest, since ${w.since}.` : "";
  }
  return "First by card number.";
}
