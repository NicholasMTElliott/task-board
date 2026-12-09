import { useEffect, useId, useRef, useState } from "react";
import type { Action, Chunk } from "./board";
import { clock, consequenceFor } from "./board";
import { BarButton, DecisionBar, useBarGate } from "./DecisionBar";
import { ClampedText, EarlierNote, ErrorText, ProofSummary, ReadMore } from "./ProofParts";

/**
 * The decision for a card that is only moved (Backlog, Designed, Tested, Error, plain answers): the agent's result,
 * the question, an optional note, then the column moves. All agent text renders as plain text.
 * `compact` is the phone Focus layout: the question, a short proof summary, folded reading, then the bar.
 */
export function GenericDecision({ verdict, headline, gateChunks, missingProof, hasHistory, ask, answering, note, onNote, actionErr, busy, blockReason, actions, onMove, compact = false, readMore = [], retry, brief, earlier }: {
  /** The headline result split into its first paragraph and the rest. */
  verdict: { verdict: string; rest: string } | null;
  headline: Chunk | undefined;
  /** Same-run gate checks, shown after the headline. */
  gateChunks: Chunk[];
  missingProof: boolean;
  /** The card has any history entries (so "read What happened" has something to point at). */
  hasHistory: boolean;
  ask: string;
  /** The card is in a Questions column: the note is the answer. */
  answering: boolean;
  note: string;
  onNote: (text: string) => void;
  actionErr: string;
  busy: boolean;
  /** Why sending waits (e.g. open questions couldn't be checked). Unset = not blocked. */
  blockReason?: string;
  actions: Action[];
  onMove: (to: string, needsAnswer: boolean) => void;
  compact?: boolean;
  /** Folded reading for the phone layout ("Read design", "Read full brief"): plain text. */
  readMore?: { label: string; text: string }[];
  /** An Error card: the stage to retry from. `value` "" = none chosen yet (Retry waits). */
  retry?: { stages: string[]; value: string; onChange: (stage: string) => void };
  /** A Backlog card's brief, shown (clamped) above Send to design on the phone. */
  brief?: string;
  /** The owner's note from an earlier decision of this card, offered for reuse (never applied by itself). */
  earlier?: string;
}) {
  const gate = useBarGate(compact);
  // The phone's note: a field behind "Add note" with Done / Cancel; Cancel puts back what was there when it opened.
  const [noteOpen, setNoteOpen] = useState(false);
  const [noteBefore, setNoteBefore] = useState("");
  const noteArea = useRef<HTMLTextAreaElement>(null);
  const noteSummary = useRef<HTMLElement>(null);
  const noteFocus = useRef<"field" | "summary" | null>(null);
  useEffect(() => {
    if (noteFocus.current === "field") noteArea.current?.focus();
    else if (noteFocus.current === "summary") noteSummary.current?.focus();
    noteFocus.current = null;
  }, [noteOpen]);
  const ordered = [...actions.filter((a) => !a.primary), ...actions.filter((a) => a.primary)];
  const primary = actions.find((a) => a.primary);
  const buttons = ordered.map((a) => (
    <BarButton key={a.to} primary={a.primary} busy={busy} onClick={() => onMove(a.to, answering && a.primary === true)}>
      {answering && a.primary ? "Send answer" : a.label}
    </BarButton>
  ));

  // Error cards: Retry from the chosen stage is the main action; "Park in backlog" stays beside it.
  const retryReasonId = useId();
  const retryButton = retry && (
    <BarButton key="retry" primary busy={busy} blockReason={retry.value ? undefined : "Choose a stage to retry from first."}
      describedBy={retryReasonId} onClick={() => onMove(retry.value, false)}>
      {retry.value ? `Retry from ${retry.value}` : "Retry"}
    </BarButton>
  );
  const retryPicker = retry && (
    <div className="retry-stage">
      <label>
        Choose retry stage
        <select value={retry.value} onChange={(e) => retry.onChange(e.target.value)}>
          <option value="">{retry.stages.length ? "Not chosen" : "No stage available"}</option>
          {retry.stages.map((s) => <option key={s} value={s}>{s}</option>)}
        </select>
      </label>
      {/* What Retry's disabled state refers to (its aria-describedby points here). */}
      {!retry.value && <p id={retryReasonId} className="retry-reason quiet">Choose a stage to retry from first.</p>}
    </div>
  );
  const errorText = retry && headline ? <ErrorText text={headline.text} /> : null;

  if (!compact) {
    return (
      <section className="decide" aria-label="Decision">
        {errorText}
        {!retry && verdict?.verdict && <p className="verdict">{verdict.verdict}</p>}
        {headline && (
          <p className="proof-from">From: {headline.title} · <time dateTime={headline.when.toISOString()}>{clock(headline.when.toISOString())}</time></p>
        )}
        {missingProof && (
          <p className="proof-missing">
            No agent result is recorded for this decision.{hasHistory ? " Read What happened below before deciding." : ""}
          </p>
        )}
        <p className="ask">{ask}</p>

        {!retry && headline && verdict?.rest && (
          <div className="evidence">
            <p className="evidence-title">From the agent: {headline.title}</p>
            <pre className="agent-text">{verdict.rest.split("\n").slice(0, 10).join("\n")}</pre>
          </div>
        )}
        {gateChunks.map((g) => (
          <div className="evidence gate-warning" key={g.eventId}>
            <p className="evidence-title">{g.title}, same run</p>
            <pre className="agent-text">{g.text.split("\n").slice(0, 8).join("\n")}</pre>
          </div>
        ))}

        {earlier && <EarlierNote text={earlier} onUse={() => onNote(earlier)} />}
        <label className="note">
          {answering ? "Your answer" : "Note for the agent (optional)"}
          <textarea value={note} onChange={(e) => onNote(e.target.value)} rows={answering ? 3 : 2} />
        </label>
        {actionErr && <p className="error" role="alert">{actionErr}</p>}
        {retryPicker}
        <DecisionBar blockReason={blockReason}>{buttons}{retryButton}</DecisionBar>
      </section>
    );
  }

  return (
    <section className="decide focus-decide" aria-label="Decision">
      <h2 className="ask">{ask}</h2>
      <ProofSummary gate={gate}>
        {errorText}
        {brief && <ClampedText text={brief} moreLabel="Read full brief" />}
        {!retry && verdict?.verdict && <ClampedText text={headline && verdict.rest ? `${verdict.verdict}\n${verdict.rest}` : verdict.verdict} />}
        {headline && (
          <p className="proof-from">From: {headline.title} · <time dateTime={headline.when.toISOString()}>{clock(headline.when.toISOString())}</time></p>
        )}
        {missingProof && (
          <p className="proof-missing">
            No agent result is recorded for this decision.{hasHistory ? " The full card has what happened." : ""}
          </p>
        )}
        {gateChunks.map((g) => {
          const [first, ...rest] = g.text.split("\n").filter((l) => l.trim());
          return (
            <details className="gate-line" key={g.eventId}>
              <summary><span>{g.title}, same run: {first ?? ""}</span> <span className="more-link">Details</span></summary>
              {rest.length > 0 && <pre className="agent-text">{rest.join("\n")}</pre>}
            </details>
          );
        })}
      </ProofSummary>
      {readMore.map((r) => <ReadMore key={r.label} label={r.label} text={r.text} />)}
      {primary && !answering && <p className="consequence">{consequenceFor(primary.to)}</p>}

      {earlier && (
        <EarlierNote text={earlier} onUse={() => { setNoteBefore(""); onNote(earlier); noteFocus.current = "field"; setNoteOpen(true); }} />
      )}
      {answering
        ? (
          <label className="note">
            Your answer
            <textarea value={note} onChange={(e) => onNote(e.target.value)} rows={4} />
          </label>
        )
        : (
          <details className="add-note focus-extra" open={noteOpen}>
            {/* Controlled by this state alone (the native toggle is cancelled), so Done and Cancel can close it without racing the toggle event. */}
            <summary ref={noteSummary} onClick={(e) => {
              e.preventDefault();
              if (!noteOpen) setNoteBefore(note);
              // Opening puts the cursor in the field; closing puts focus back on this summary, which stays on screen.
              noteFocus.current = noteOpen ? "summary" : "field";
              setNoteOpen(!noteOpen);
            }}>{note.trim() ? "Edit note" : "Add note"}{note.trim() && !noteOpen ? " (kept)" : ""}</summary>
            <label className="note">
              Note for the agent (optional)
              <textarea ref={noteArea} value={note} onChange={(e) => onNote(e.target.value)} rows={4} />
            </label>
            <div className="actions">
              <button type="button" onClick={() => { onNote(noteBefore); noteFocus.current = "summary"; setNoteOpen(false); }}>Cancel</button>
              <button type="button" className="note-done" onClick={() => { noteFocus.current = "summary"; setNoteOpen(false); }}>Done</button>
            </div>
          </details>
        )}
      {actionErr && <p className="error" role="alert">{actionErr}</p>}
      {retryPicker}
      {/* Answering keeps the main action next to the field it sends; every other decision uses the pinned bar. */}
      <DecisionBar blockReason={blockReason} gate={answering ? undefined : gate}>{buttons}{retryButton}</DecisionBar>
    </section>
  );
}
