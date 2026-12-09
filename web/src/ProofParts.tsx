import { useState, type ReactNode } from "react";
import { foldError } from "./board";
import type { BarGate } from "./DecisionBar";

// Pieces of the phone decision (Focus): the proof summary the owner reads before deciding, and clamped agent text.
// Agent text is untrusted: it renders as plain text only.

/**
 * What the owner reads before deciding: the result, what they asked for, the check, the blockers. The decision bar's
 * Review proof and View proof scroll here and focus it. The zero-height end marker lets the bar tell whether the whole
 * summary is clear of it.
 */
export function ProofSummary({ gate, children }: { gate: BarGate; children: ReactNode }) {
  return (
    <div className="proof-summary" ref={gate.summaryRef} tabIndex={-1}>
      {children}
      <span ref={gate.sentinelRef} className="proof-end" aria-hidden="true" />
    </div>
  );
}

/**
 * The first three lines of agent text. A longer text is a disclosure: the clamped text is its summary, and opening it
 * shows the whole result ("Read full result").
 */
export function ClampedText({ text, moreLabel = "Read full result" }: { text: string; moreLabel?: string }) {
  const [open, setOpen] = useState(false);
  const long = text.length > 140 || text.includes("\n");
  if (!long) return <p className="verdict">{text}</p>;
  return (
    <details className="read-more verdict-fold" open={open} onToggle={(e) => setOpen((e.target as HTMLDetailsElement).open)}>
      <summary>
        {!open && <span className="verdict clamp-3">{text}</span>}
        <span className="more-link">{open ? "Show less" : moreLabel}</span>
      </summary>
      <pre className="agent-text">{text}</pre>
    </details>
  );
}

/**
 * A failed run's text: the cause first (repeated lines folded into "… (repeated N times)"), the stack trace after the first
 * two lines behind "Show stack trace (N lines)". Plain text.
 */
export function ErrorText({ text }: { text: string }) {
  const folded = foldError(text);
  const [first, ...rest] = folded.text.split("\n");
  const more = rest.join("\n").trim();
  return (
    <div className="error-text">
      <p className="verdict">{first}</p>
      {more && <pre className="agent-text">{more}</pre>}
      {folded.stack.length > 0 && (
        <details className="stack-fold">
          <summary>Show stack trace ({folded.stack.length} {folded.stack.length === 1 ? "line" : "lines"})</summary>
          <pre className="agent-text">{folded.stack.join("\n")}</pre>
        </details>
      )}
    </div>
  );
}

/** The owner's own note from an earlier attempt or decision, offered back. Copying it in is their choice, never automatic. */
export function EarlierNote({ text, onUse }: { text: string; onUse: () => void }) {
  const short = text.trim().replace(/\s+/g, " ");
  return (
    <p className="earlier-note">
      <button type="button" className="link" onClick={onUse}>Use your earlier note</button>{" "}
      <span className="quiet">“{short.length > 70 ? `${short.slice(0, 70)}…` : short}”</span>
    </p>
  );
}

/** A plain-text disclosure ("Read design", "Read full brief"). Closed until opened. */
export function ReadMore({ label, text }: { label: string; text: string }) {
  return (
    <details className="read-more focus-extra">
      <summary>{label}</summary>
      <pre className="agent-text">{text}</pre>
    </details>
  );
}
