import type { Action, Chunk } from "./board";
import { clock } from "./board";
import { BarButton, DecisionBar } from "./DecisionBar";

/**
 * The decision for a card that is only moved (Backlog, Designed, Tested, Error, plain answers): the agent's result,
 * the question, an optional note, then the column moves. All agent text renders as plain text.
 */
export function GenericDecision({ verdict, headline, gateChunks, missingProof, ask, answering, note, onNote, actionErr, busy, blockReason, actions, onMove }: {
  /** The headline result split into its first paragraph and the rest. */
  verdict: { verdict: string; rest: string } | null;
  headline: Chunk | undefined;
  /** Same-run gate checks, shown after the headline. */
  gateChunks: Chunk[];
  missingProof: boolean;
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
}) {
  return (
    <section className="decide" aria-label="Decision">
      {verdict?.verdict && <p className="verdict">{verdict.verdict}</p>}
      {headline && (
        <p className="proof-from">From: {headline.title} · <time dateTime={headline.when.toISOString()}>{clock(headline.when.toISOString())}</time></p>
      )}
      {missingProof && (
        <p className="proof-missing">No agent result is recorded for this decision. Read What happened below before deciding.</p>
      )}
      <p className="ask">{ask}</p>

      {headline && verdict?.rest && (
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

      <label className="note">
        {answering ? "Your answer" : "Note for the agent (optional)"}
        <textarea value={note} onChange={(e) => onNote(e.target.value)} rows={answering ? 3 : 2} />
      </label>
      {actionErr && <p className="error" role="alert">{actionErr}</p>}
      <DecisionBar blockReason={blockReason}>
        {[...actions.filter((a) => !a.primary), ...actions.filter((a) => a.primary)].map((a) => (
          <BarButton key={a.to} primary={a.primary} busy={busy} onClick={() => onMove(a.to, answering && a.primary === true)}>
            {answering && a.primary ? "Send answer" : a.label}
          </BarButton>
        ))}
      </DecisionBar>
    </section>
  );
}
