import { useCallback, useEffect, useId, useRef, useState } from "react";
import "./sections.css";
import { ApiError, api, type Section } from "./api";
import { clearSectionDraft, readSectionDraft, sameText, writeSectionDraft, type SectionDraft } from "./drafts";
import { SectionConflict, type LatestSection } from "./SectionConflict";

// Card sections: what agents wrote about a card (the design, reviews). The brief is separate and
// only people write it. Section text is untrusted agent output, so it renders as plain text
// (pre-wrap): never HTML, never markdown. The owner may edit an existing section; the server
// refuses the save when the text changed since the editor opened (409) or while an agent works.
//
// An open edit is kept per tab (drafts.ts) and comes back after a reload. When the section changed
// under the owner, the page shows the latest saved text next to the draft instead of just an error.

type Props = {
  project: string;
  cardId: string;
  sections: Section[];
  column: string;
  /** Sections the owner reads in this column (from the workflow: an untrusted step's output waiting for review): opened by default. */
  reviewKeys?: string[];
  working: boolean;
  user: string;
  /** Reload the card; resolves when the new text is on screen. Resolve `false` when the re-read failed. */
  reload: () => Promise<void | boolean>;
  /** A section's editor has (true) or no longer has (false) text that differs from what it opened with. */
  onDirtyChange?: (key: string, dirty: boolean) => void;
  /** The newest text of every open edit (from `useDirtySections`): a draft outlives its editor and a full storage. */
  memory?: Map<string, SectionDraft>;
};

// ── what a decision screen needs ───────────────────────────────────────

/**
 * Tracks which section editors hold unsaved text. Pass `onDirtyChange` to `<Sections>`; `reason` is set while any
 * editor is dirty (use it as the block reason of generic, plan and step decisions); `goToEdit` is for the
 * "Go to your edit" button.
 */
export function useDirtySections(project: string, cardId: string, sections: Section[] | undefined) {
  // Editors on screen report here; a draft kept in the tab counts too, so the guard survives an editor that isn't mounted
  // (Focus has no sections, the Full card's editors unmount when the owner leaves it) and a reload (read at render, so
  // decisions never show enabled before the draft is known).
  const [live, setLive] = useState<string[]>([]);
  // The newest text of every open edit, in memory: it outlives the editor (Full → Focus) and a storage that refuses writes.
  const memory = useRef(new Map<string, SectionDraft>()).current;
  const onDirtyChange = useCallback((key: string, dirty: boolean) => {
    setLive((cur) => (dirty ? (cur.includes(key) ? cur : [...cur, key]) : cur.includes(key) ? cur.filter((k) => k !== key) : cur));
  }, []);
  const dirtyKeys = (sections ?? []).map((s) => s.key).filter((k) => {
    if (live.includes(k)) return true;
    const m = memory.get(k);
    if (m && !sameText(m.text, m.baseContent)) return true;
    const d = readSectionDraft(project, cardId, k);
    return !!d && !sameText(d.text, d.baseContent);
  });
  const names = dirtyKeys.map((k) => sections?.find((s) => s.key === k)?.title ?? k);
  const reason = dirtyKeys.length === 0
    ? undefined
    : `Save or discard your edit to ${names.join(" and ")} first. Approving now would use the saved text.`;
  const goToEdit = useCallback(() => goToSectionEdit(dirtyKeys[0]), [dirtyKeys]);
  return { onDirtyChange, dirtyKeys, reason, goToEdit, memory };
}

/** Opens the section's (collapsed) panel and moves focus to its editor. */
export function goToSectionEdit(key: string | undefined) {
  if (!key) return;
  const panel = document.querySelector<HTMLDetailsElement>(`details.section[data-section-key="${CSS.escape(key)}"]`);
  if (!panel) return;
  panel.open = true;
  const target = panel.querySelector<HTMLElement>("textarea");
  target?.scrollIntoView({ block: "center", behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth" });
  target?.focus({ preventScroll: true });
}

/** "Save or discard your edit to Design first…" with the button that jumps to it. Renders nothing without a reason. */
export function DirtyEditNotice({ reason, onGo, href }: { reason: string | undefined; onGo: () => void; href?: string }) {
  if (!reason) return null;
  return (
    <p className="dirty-notice" id="dirty-edit-reason">
      {reason}{" "}
      {/* Focus has no editors: the link opens the Full card, where the draft reopens. */}
      {href ? <a className="button" href={href}>Go to your edit</a> : <button type="button" onClick={onGo}>Go to your edit</button>}
    </p>
  );
}

// ── the panel ───────────────────────────────────────────────────────────

export function Sections({ project, cardId, sections, column, reviewKeys = [], working, user, reload, onDirtyChange, memory }: Props) {
  // No sections, no panel: an empty heading would promise content that isn't there.
  if (sections.length === 0) return null;
  return (
    <section className="sections" aria-labelledby="sections-h">
      <h2 id="sections-h">Card sections</h2>
      {working && <p className="quiet">Editing is off while an agent is working on this card.</p>}
      {sections.map((s) => (
        <SectionView key={s.key} project={project} cardId={cardId} section={s} open={(s.key === "design" && column === "Designed") || reviewKeys.includes(s.key)}
          working={working} user={user} reload={reload} onDirtyChange={onDirtyChange} memory={memory} />
      ))}
    </section>
  );
}

const normalise = (text: string) => text.replace(/\n$/, "");
const latestOf = (s: Section): LatestSection => ({ content: s.content, hash: s.contentHash, updatedBy: s.updatedBy, updatedKind: s.updatedKind, updatedAt: s.updatedAt });
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

type Editor = { editing: boolean; draft: string; baseText: string; baseHash: string; restored: boolean; conflict: LatestSection | null };

/** A draft kept from before a reload reopens the editor; one whose section changed since opens the compare. */
function initialEditor(project: string, cardId: string, section: Section, memory?: Map<string, SectionDraft>): Editor {
  // The in-memory copy is the newest (it also exists when the tab's storage refused the write).
  const stored = memory?.get(section.key) ?? readSectionDraft(project, cardId, section.key);
  if (stored && !sameText(stored.text, stored.baseContent)) {
    return {
      editing: true, draft: stored.text, baseText: stored.baseContent, baseHash: stored.baseHash, restored: true,
      conflict: stored.baseHash !== section.contentHash ? latestOf(section) : null,
    };
  }
  if (stored) clearSectionDraft(project, cardId, section.key);
  memory?.delete(section.key);
  return { editing: false, draft: "", baseText: "", baseHash: "", restored: false, conflict: null };
}

function SectionView({ project, cardId, section, open, working, user, reload, onDirtyChange, memory }: {
  project: string; cardId: string; section: Section; open: boolean; working: boolean; user: string; reload: Props["reload"];
  onDirtyChange?: (key: string, dirty: boolean) => void; memory?: Map<string, SectionDraft>;
}) {
  const [init] = useState(() => initialEditor(project, cardId, section, memory));
  const outsideNote = useId();
  const [editing, setEditing] = useState(init.editing);
  const [draft, setDraft] = useState(init.draft);
  const [baseText, setBaseText] = useState(init.baseText);
  const [baseHash, setBaseHash] = useState(init.baseHash);
  const [restored, setRestored] = useState(init.restored);
  // Set when the section changed under the owner: the saved text the owner has seen and can save over.
  const [conflict, setConflict] = useState<LatestSection | null>(init.conflict);
  const [notice, setNotice] = useState("");
  const [err, setErr] = useState("");
  const [busy, setBusy] = useState(false);
  const key = section.key;
  const editButton = useRef<HTMLButtonElement>(null);
  const conflictHead = useRef<HTMLDivElement>(null);
  const restoreFocus = useRef(false);
  const focusEditor = useRef(false);
  const focusConflict = useRef(false);
  const latest = useRef(section);
  latest.current = section;

  // Dirty = the editor is open and its text differs from what it opened with (same trailing-newline rule as startEdit).
  const dirty = editing && !sameText(draft, baseText);
  useEffect(() => {
    onDirtyChange?.(key, dirty);
    return () => onDirtyChange?.(key, false);
  }, [key, dirty, onDirtyChange]);

  // Keep the draft while it differs; nothing is stored for an editor that was only opened. Unmounting keeps it (reload).
  // A write that fails (storage blocked or full) also drops an older stored draft, so a reload can't bring back stale text
  // as "restored", and the editor says the edit won't survive one.
  const [unkept, setUnkept] = useState(false);
  const [retryRead, setRetryRead] = useState<{ message: string; sentHash: string } | null>(null);
  useEffect(() => {
    if (!editing) return;
    if (!sameText(draft, baseText)) {
      memory?.set(key, { text: draft, baseHash, baseContent: baseText });
      const kept = writeSectionDraft(project, cardId, key, { text: draft, baseHash, baseContent: baseText });
      if (!kept) clearSectionDraft(project, cardId, key);
      setUnkept(!kept);
    } else {
      memory?.delete(key);
      clearSectionDraft(project, cardId, key);
      setUnkept(false);
    }
  }, [editing, draft, baseText, baseHash, project, cardId, key, memory]);

  // After leaving the editor, focus goes back to the button that opened it.
  useEffect(() => {
    if (!editing && restoreFocus.current) {
      restoreFocus.current = false;
      editButton.current?.focus();
    }
  }, [editing]);

  useEffect(() => {
    if (conflict && focusConflict.current) {
      focusConflict.current = false;
      conflictHead.current?.focus();
    }
  }, [conflict]);

  const startEdit = () => {
    // The hash is taken now, not at save time: a change made by someone else while this is open must conflict.
    const text = normalise(section.content);
    focusEditor.current = true;
    setDraft(text);
    setBaseText(text);
    setBaseHash(section.contentHash);
    setConflict(null);
    setRestored(false);
    setNotice("");
    setErr("");
    setEditing(true);
  };
  const leave = () => {
    clearSectionDraft(project, cardId, key);
    memory?.delete(key);
    restoreFocus.current = true;
    setConflict(null);
    setRestored(false);
    setNotice("");
    setErr("");
    setRetryRead(null);
    setEditing(false);
  };

  const save = async () => {
    setBusy(true);
    setErr("");
    // In the compare, the draft goes over the text the owner has just reviewed.
    const sentHash = conflict ? conflict.hash : baseHash;
    try {
      await api.editSection(project, cardId, key, draft, sentHash);
      await reload();
      leave();
    } catch (x) {
      if (x instanceof ApiError && x.status === 409) await afterRefusal(x.message, sentHash);
      else setErr((x as Error).message); // the typed text stays in the box
    } finally {
      setBusy(false);
    }
  };

  // The server said 409. If the saved text changed, show it next to the draft; if not (an agent started working,
  // or the re-read failed) the server's own message stands and Save tries again.
  const afterRefusal = async (message: string, sentHash: string) => {
    // `reload` is the card-only read: what decides the compare is whether THIS read worked, not unrelated ones.
    const read = await reload().then((ok) => ok !== false, () => false);
    for (let i = 0; read && i < 12 && latest.current.contentHash === sentHash; i++) await sleep(25);
    const now = latest.current;
    if (!read) {
      // Nothing was compared: saying so (and offering to read again) beats letting Save resend a stale hash unseen.
      setErr(`${message} Couldn't read the latest text to compare.`);
      setRetryRead({ message, sentHash });
      return;
    }
    setRetryRead(null);
    if (now.contentHash === sentHash) {
      setErr(message);
      return;
    }
    setErr("");
    focusConflict.current = true;
    setNotice("This section was saved by someone else while you were editing. Compare it with your draft below.");
    setConflict(latestOf(now));
  };

  const by = section.updatedKind === "owner"
    ? `Edited by ${section.updatedBy === user ? "you" : section.updatedBy}`
    : `Written by ${section.updatedBy}`;
  const when = new Date(section.updatedAt);

  return (
    <details className="section" data-section-key={key} open={open || init.editing || undefined}>
      <summary aria-describedby={section.untrusted ? outsideNote : undefined}>{section.title}</summary>
      <p className="section-meta">
        {by} · <time dateTime={section.updatedAt}>{when.toLocaleString()}</time>
        {section.untrusted && <> · <span className="section-outside">From outside · not checked</span></>}
      </p>
      {section.untrusted && <p id={outsideNote} className="section-meta">Agents only see this if a later step asks for it.</p>}
      {editing ? (
        <div className="section-edit">
          {restored && <p className="quiet">Your unsaved edit is restored.</p>}
          {unkept && <p className="error" role="status">This edit can't be kept if you reload: the browser's storage is full or blocked. Save it, or copy it.</p>}
          {conflict && (
            <div className="conflict" ref={conflictHead} tabIndex={-1}>
              {notice
                ? <p className="error" role="alert">{notice}</p>
                : <p className="error">This section changed since you started this draft.</p>}
              <SectionConflict title={section.title} latest={conflict} baseContent={baseText} user={user} />
              <h3>Your draft</h3>
            </div>
          )}
          <label>
            Edit {section.title}
            <textarea value={draft} onChange={(e) => setDraft(e.target.value)} rows={12} autoFocus={focusEditor.current} />
          </label>
          {err && <p className="error" role="alert">{err}</p>}
          {retryRead && (
            <p><button type="button" disabled={busy} onClick={() => { setBusy(true); afterRefusal(retryRead.message, retryRead.sentHash).finally(() => setBusy(false)); }}>Try again</button></p>
          )}
          <div className="actions">
            {conflict
              ? (
                <>
                  <button className="primary" disabled={busy || !!retryRead} onClick={save}>Save my draft</button>
                  <button disabled={busy} onClick={leave}>Discard my draft</button>
                </>
              )
              : (
                <>
                  <button className="primary" disabled={busy || !!retryRead} onClick={save}>Save</button>
                  <button disabled={busy} onClick={leave}>Cancel</button>
                </>
              )}
          </div>
        </div>
      ) : (
        <>
          <pre className="agent-text section-text">{section.content}</pre>
          <button ref={editButton} disabled={working} aria-label={`Edit ${section.title}`} onClick={startEdit}>Edit</button>
        </>
      )}
    </details>
  );
}
