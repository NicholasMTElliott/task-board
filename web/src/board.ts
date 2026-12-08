// Board rules the UI needs on top of the workflow columns: who a card is waiting on, which
// moves to offer, and how to turn agent log comments into short, labelled history chunks.

import type { CardSummary, Column, Comment } from "./api";

export type Lane = "you" | "agents" | "queued" | "backlog" | "done" | "other";

export function laneOf(column: string, columns: Column[]): Lane {
  const c = columns.find((x) => x.name === column);
  if (!c) return "other";
  switch (c.gateType) {
    case "manual_gate":
      return "you";
    case "holding":
      // "Waiting for Tasks" waits on child cards, not on the owner.
      return column.startsWith("Waiting") ? "other" : "you";
    case "in_progress":
    case "system_merge":
      return "agents";
    case "agent_run":
    case "step_loop":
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

/** Plain-language question the owner answers for a card in their lane. */
export function askFor(card: CardSummary, columns: Column[] = []): string {
  const c = card.column;
  const canSplit = columns.length === 0 || columns.some((col) => col.name === "Ready for Tasking");
  if (c === "Designed") return isStory(card) && canSplit ? "Approve the design and split it into tasks?" : "Approve the design?";
  if (c === "Tested") return "Approve and merge?";
  if (c === "Contract Review") return "Approve the plan for this task?";
  if (c === "Step Review") return "A step is ready for you to check.";
  if (c === "Review Questions") return "Code review keeps finding problems. Send it back with guidance, or accept it as is.";
  if (c.endsWith("Questions")) return "The agent has questions. Write your answer, then send it back.";
  if (c === "Error") return "The run failed. Read the last entry, then park it or move it to retry (Details).";
  if (c === "Backlog") return "Ready for an agent to design?";
  return "";
}

export type Action = { label: string; to: string; primary?: boolean };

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
      return [{ label: "Send to design", to: "Ready for Design", primary: true }];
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

export const isStory = (card: CardSummary) => card.labels.some((l) => l === "type:story");
export const isEpic = (card: CardSummary) => card.labels.some((l) => l === "type:epic");

export function kindOf(card: CardSummary): string {
  if (isEpic(card)) return "Epic";
  if (isStory(card)) return "Story";
  return "Task";
}

export type Chunk = { title: string; kind: string; text: string; author: string; when: Date; isAgent: boolean };

// Only a marker at the very start of the body is trusted: the orchestrator writes it there.
// Agent text after it is untrusted and may contain look-alike markers or hidden HTML comments,
// so nothing else is stripped — the owner sees exactly what downstream agents will read.
const leadingMarkerRe = /^\s*<!--\s*aiboard-log\s+([^>]*?)-->/;
const attrRe = /(\w+):("([^"]*)"|\S+)/g;

/** One history chunk per comment. Agent vs human comes from the server (stored author kind). */
export function toChunk(c: Comment): Chunk {
  const when = new Date(c.createdAt);
  const m = c.isAgent ? c.body.match(leadingMarkerRe) : null;
  // Plain text only (agent output is untrusted); drop markdown bold markers that read as noise.
  const raw = (m ? c.body.slice(m[0].length) : c.body).replaceAll("**", "").trim();
  if (!c.isAgent) return { title: "Comment", kind: "human", text: raw, author: c.author, when, isAgent: false };

  const attrs: Record<string, string> = {};
  if (m) for (const a of m[1].matchAll(attrRe)) attrs[a[1]] = a[3] ?? a[2];
  const kind = attrs.kind ?? "log";
  const step = (attrs.step ?? "").replaceAll("_", " ");
  const titles: Record<string, string> = {
    step: step ? `Step: ${step}` : "Step",
    gate: "Gate check",
    optional: step ? `Specialist review: ${step}` : "Specialist review",
    run: "Run note",
    cache_hit: step ? `Reused earlier result: ${step}` : "Reused earlier result",
    dependency_blocked: "Blocked by another card",
    step_loop: step === "done" ? "All steps accepted" : step === "halt" ? "Step stopped" : step === "rework" ? "Code review fixes" : step ? `Step ${step}` : "Step",
    log: "Agent note",
  };
  return { title: titles[kind] ?? kind.replaceAll("_", " "), kind, text: stripBoilerplate(raw), author: c.author, when, isAgent: true };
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

/** Bottom line for finished cards, e.g. "Merged to mainline." */
export function outcomeLine(card: CardSummary, chunks: Chunk[], lane: Lane): string {
  if (lane !== "done") return "";
  const merge = [...chunks].reverse().find((c) => /merge complete|merged into/i.test(c.text));
  return merge ? "Done. Merged to mainline." : `Done (${card.column}).`;
}

/** What the owner sees after a move, so they never have to infer whether it worked. */
export function receiptFor(to: string, posted: boolean): string {
  const sent = posted ? "Answer sent. " : "";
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

/** "Step 2 of 5: Add the greeting", or "All 5 steps accepted". Empty when the card has no steps. */
export function stepLine(card: CardSummary): string {
  const p = card.steps;
  if (!p || p.total === 0) return "";
  if (p.done === p.total) return `All ${p.total} steps accepted`;
  return `Step ${p.done + 1} of ${p.total}: ${p.currentTitle ?? ""}`.trimEnd();
}

/** The agent's first open question, as the home screen shows it. */
export function questionLine(q: NonNullable<CardSummary["question"]>): string {
  const more = q.count > 1 ? ` (+${q.count - 1} more)` : "";
  return `${q.header ? `${q.header}: ` : ""}${q.question}${more}`;
}

/** Owner-queue order: blockers and failures first, then agent questions, then approvals; then priority, then oldest. */
export function rankForOwner(cards: CardSummary[]): CardSummary[] {
  // Step reviews block an agent mid-task, so they come before end-of-task approvals.
  const urgency = (c: CardSummary) =>
    c.column === "Error" ? 0 : c.column.endsWith("Questions") ? 1 : c.column === "Step Review" ? 2 : 3;
  const prio = (c: CardSummary) => {
    const v = Object.entries(c.fields).find(([k]) => k.toLowerCase() === "priority")?.[1] ?? "";
    const m = /^P(\d)$/i.exec(v);
    return m ? Number(m[1]) : 9;
  };
  return [...cards].sort((a, b) => urgency(a) - urgency(b) || prio(a) - prio(b) || Number(a.id) - Number(b.id));
}
