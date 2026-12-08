import { useEffect, useRef, useState } from "react";
import { api, type Section } from "./api";

// Card sections: what agents wrote about a card (the design, reviews). The brief is separate and
// only people write it. Section text is untrusted agent output, so it renders as plain text
// (pre-wrap): never HTML, never markdown. The owner may edit an existing section; the server
// refuses the save when the text changed since the editor opened (409) or while an agent works.

type Props = {
  project: string;
  cardId: string;
  sections: Section[];
  column: string;
  working: boolean;
  user: string;
  /** Reload the card; resolves when the new text is on screen. */
  reload: () => Promise<void>;
};

export function Sections({ project, cardId, sections, column, working, user, reload }: Props) {
  // No sections, no panel: an empty heading would promise content that isn't there.
  if (sections.length === 0) return null;
  return (
    <section className="sections" aria-labelledby="sections-h">
      <h2 id="sections-h">Card sections</h2>
      {working && <p className="quiet">Editing is off while an agent is working on this card.</p>}
      {sections.map((s) => (
        <SectionView key={s.key} project={project} cardId={cardId} section={s} open={s.key === "design" && column === "Designed"}
          working={working} user={user} reload={reload} />
      ))}
    </section>
  );
}

function SectionView({ project, cardId, section, open, working, user, reload }: {
  project: string; cardId: string; section: Section; open: boolean; working: boolean; user: string; reload: () => Promise<void>;
}) {
  const [editing, setEditing] = useState(false);
  const [draft, setDraft] = useState("");
  const [baseHash, setBaseHash] = useState("");
  const [err, setErr] = useState("");
  const [busy, setBusy] = useState(false);
  const editButton = useRef<HTMLButtonElement>(null);
  const restoreFocus = useRef(false);

  // After leaving the editor, focus goes back to the button that opened it.
  useEffect(() => {
    if (!editing && restoreFocus.current) {
      restoreFocus.current = false;
      editButton.current?.focus();
    }
  }, [editing]);

  const startEdit = () => {
    // The hash is taken now, not at save time: a change made by someone else while this is open must conflict.
    setDraft(section.content.replace(/\n$/, ""));
    setBaseHash(section.contentHash);
    setErr("");
    setEditing(true);
  };
  const leave = () => {
    restoreFocus.current = true;
    setEditing(false);
  };
  const save = async () => {
    setBusy(true);
    setErr("");
    try {
      await api.editSection(project, cardId, section.key, draft, baseHash);
      await reload();
      leave();
    } catch (x) {
      setErr((x as Error).message); // the typed text stays in the box
    } finally {
      setBusy(false);
    }
  };

  const when = new Date(section.updatedAt);
  const by = section.updatedKind === "owner"
    ? `Edited by ${section.updatedBy === user ? "you" : section.updatedBy}`
    : `Written by ${section.updatedBy}`;

  return (
    <details className="section" open={open || undefined}>
      <summary>{section.title}</summary>
      <p className="section-meta">
        {by} · <time dateTime={section.updatedAt}>{when.toLocaleString()}</time>
      </p>
      {editing ? (
        <div className="section-edit">
          <label>
            Edit {section.title}
            <textarea value={draft} onChange={(e) => setDraft(e.target.value)} rows={12} autoFocus />
          </label>
          {err && <p className="error" role="alert">{err}</p>}
          <div className="actions">
            <button className="primary" disabled={busy} onClick={save}>Save</button>
            <button disabled={busy} onClick={leave}>Cancel</button>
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
