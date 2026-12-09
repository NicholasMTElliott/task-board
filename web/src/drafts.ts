import { useCallback, useState } from "react";
import type { Question } from "./api";

// Typed answers and notes live in sessionStorage so a failed refresh, a reload, or a trip to
// another ticket and back never loses them. Keys: aiboard:q:{project}:{card}:{questionId} and
// aiboard:n:{project}:{card}:{kind} (kind: step-{stepId} | plan | generic). Cleared after a
// successful send. Storage can be blocked or full; every access is best-effort.

export type Draft = { selected: number[]; text: string };
/** What is stored: the draft plus enough of the question to show it later if the batch changes. */
type Stored = Draft & { header: string | null; question: string; labels: string[] };
export type Orphan = { id: number; header: string | null; question: string; chosen: string[]; text: string };

const store = {
  get(key: string): string | null {
    try { return sessionStorage.getItem(key); } catch { return null; }
  },
  set(key: string, value: string) {
    try { sessionStorage.setItem(key, value); } catch { /* storage unavailable */ }
  },
  remove(key: string) {
    try { sessionStorage.removeItem(key); } catch { /* storage unavailable */ }
  },
  keys(prefix: string): string[] {
    try {
      const out: string[] = [];
      for (let i = 0; i < sessionStorage.length; i++) {
        const k = sessionStorage.key(i);
        if (k?.startsWith(prefix)) out.push(k);
      }
      return out;
    } catch { return []; }
  },
};

const qPrefix = (project: string, cardId: string) => `aiboard:q:${project}:${cardId}:`;
const noteKey = (project: string, cardId: string, kind: string) => `aiboard:n:${project}:${cardId}:${kind}`;

function readAll(project: string, cardId: string): Record<number, Stored> {
  const prefix = qPrefix(project, cardId);
  const all: Record<number, Stored> = {};
  for (const k of store.keys(prefix)) {
    const id = Number(k.slice(prefix.length));
    try {
      const v = JSON.parse(store.get(k) ?? "null") as Stored | null;
      if (Number.isFinite(id) && v && Array.isArray(v.selected) && typeof v.text === "string") all[id] = v;
    } catch { /* ignore a corrupt entry */ }
  }
  return all;
}

const hasContent = (d: Draft) => d.selected.length > 0 || d.text.trim().length > 0;

export type QuestionDrafts = {
  get: (q: Question) => Draft;
  set: (q: Question, change: Partial<Draft>) => void;
  /** Drafts for questions that are no longer open (the agent replaced its batch). */
  orphans: Orphan[];
  dismiss: (id: number) => void;
  /** Forgets the drafts of these question ids (the ones just answered), not the card's other notes. */
  clear: (ids: number[]) => void;
};

/** Question drafts for one card. `questions` is the open batch, or undefined while it isn't known. */
export function useQuestionDrafts(project: string, cardId: string, questions: Question[] | undefined): QuestionDrafts {
  const [all, setAll] = useState(() => readAll(project, cardId));
  const prefix = qPrefix(project, cardId);

  const get = useCallback((q: Question): Draft => all[q.id] ?? { selected: [], text: "" }, [all]);

  const set = useCallback((q: Question, change: Partial<Draft>) => {
    setAll((cur) => {
      const base = cur[q.id] ?? { selected: [], text: "" };
      const next: Draft = { selected: change.selected ?? base.selected, text: change.text ?? base.text };
      const stored: Stored = {
        ...next, header: q.header, question: q.question,
        labels: q.options.map((o) => o.label),
      };
      if (hasContent(next)) store.set(prefix + q.id, JSON.stringify(stored));
      else store.remove(prefix + q.id);
      return { ...cur, [q.id]: stored };
    });
  }, [prefix]);

  const dismiss = useCallback((id: number) => {
    store.remove(prefix + id);
    setAll((cur) => {
      const { [id]: _gone, ...rest } = cur;
      return rest;
    });
  }, [prefix]);

  // Only the answered questions' drafts go: notes kept for a withdrawn batch stay until the owner dismisses them.
  const clear = useCallback((ids: number[]) => {
    for (const id of ids) store.remove(prefix + id);
    setAll((cur) => {
      const rest = { ...cur };
      for (const id of ids) delete rest[id];
      return rest;
    });
  }, [prefix]);

  const open = new Set((questions ?? []).map((q) => q.id));
  const orphans: Orphan[] = !questions || questions.length === 0
    ? []
    : Object.entries(all)
      .filter(([id, d]) => !open.has(Number(id)) && hasContent(d))
      .map(([id, d]) => ({
        id: Number(id), header: d.header, question: d.question, text: d.text.trim(),
        chosen: d.selected.map((i) => d.labels[i]).filter((l): l is string => !!l),
      }));

  return { get, set, orphans, dismiss, clear };
}

/**
 * A note kept for this card under another key of the same kind (`prefix`: "generic-", "step-", "plan-"): what the owner wrote
 * for an earlier attempt, plan or decision. Offered for explicit reuse; never applied by itself. Null when there is none.
 */
export function earlierNote(project: string, cardId: string, prefix: string, currentKind: string): string | null {
  const own = noteKey(project, cardId, currentKind);
  let found: string | null = null;
  for (const k of store.keys(noteKey(project, cardId, prefix))) {
    if (k === own) continue;
    const v = store.get(k);
    if (v && v.trim()) found = v;
  }
  return found;
}

/** One note (step or plan send-back note, generic decision note) kept per card. */
export function useNoteDraft(project: string, cardId: string, kind: string): [string, (v: string) => void, () => void] {
  const key = noteKey(project, cardId, kind);
  // The note belongs to `kind`: when it changes (the decision became another one) the field shows what was kept for that
  // decision, not the old one's text, which stays stored under its own key.
  const [held, setHeld] = useState(() => ({ key, value: store.get(key) ?? "" }));
  let value = held.value;
  if (held.key !== key) {
    value = store.get(key) ?? "";
    setHeld({ key, value });
  }
  const set = useCallback((v: string) => {
    setHeld({ key, value: v });
    if (v) store.set(key, v);
    else store.remove(key);
  }, [key]);
  const clear = useCallback(() => {
    store.remove(key);
    setHeld({ key, value: "" });
  }, [key]);
  return [value, set, clear];
}

// ── section drafts ──────────────────────────────────────────────────────
// An open section edit is saved per tab so a reload or an Access round trip brings it back.
// Key: aiboard:s:{project}:{card}:{sectionKey}. `baseHash`/`baseContent` are what the editor opened with, so a
// restored draft can tell whether the section changed in the meantime. Storage can fail (blocked, or full:
// sections hold up to 100,000 characters); the write reports it instead of pretending.

export type SectionDraft = { text: string; baseHash: string; baseContent: string };

const sectionKey = (project: string, cardId: string, key: string) => `aiboard:s:${project}:${cardId}:${key}`;

export function readSectionDraft(project: string, cardId: string, key: string): SectionDraft | null {
  try {
    const v = JSON.parse(store.get(sectionKey(project, cardId, key)) ?? "null") as SectionDraft | null;
    if (v && typeof v.text === "string" && typeof v.baseHash === "string" && typeof v.baseContent === "string") return v;
  } catch { /* ignore a corrupt entry */ }
  return null;
}

/** One trailing newline is not a difference: a draft and its base are compared after the same normalisation everywhere. */
export const sameText = (a: string, b: string) => a.replace(/\n$/, "") === b.replace(/\n$/, "");

/** True when the draft was stored. */
export function writeSectionDraft(project: string, cardId: string, key: string, draft: SectionDraft): boolean {
  try {
    sessionStorage.setItem(sectionKey(project, cardId, key), JSON.stringify(draft));
    return true;
  } catch {
    return false;
  }
}

export function clearSectionDraft(project: string, cardId: string, key: string) {
  store.remove(sectionKey(project, cardId, key));
}
