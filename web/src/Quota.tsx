import { useState } from "react";
import { api, type QuotaChoice, type QuotaWait as Wait } from "./api";
import { resetPhrase } from "./board";
import { BarButton, DecisionBar } from "./DecisionBar";

/** One line on where the quota stands: "Claude quota is out until 14:00." Plain text from the server's own fields. */
export function quotaStatus(w: Wait): string {
  if (w.decided === "substitute") return `${w.provider} quota is out${resetPhrase(w)}. This card will run once on ${w.substituteProvider ?? "its alternative"} when an agent picks it up.`;
  return `${w.provider} quota is out${resetPhrase(w)}. Other cards keep running.`;
}

const receipts: Record<QuotaChoice, (w: Wait) => string> = {
  wait: (w) => `Waiting for ${w.provider} quota. Other cards keep running.`,
  substitute: (w) => `This card runs once on ${w.substituteProvider ?? "its alternative"} when an agent picks it up. The history will say so.`,
  try_now: (w) => `Asked to try ${w.provider} again now. If it works, the card runs; if not, it keeps waiting.`,
};

/**
 * What the owner can do about a card waiting for a provider's quota (P4-3): wait (the default), run this card once on the
 * alternative, or try the provider now. The question is asked only when the role's policy is `ask` and an alternative exists
 * for every role of the stage; a plain waiting card shows the status and the options that make sense. A decision is for this
 * quota episode only (`wait.episode`): the server refuses a stale page. Nothing here moves the card or touches its claim.
 */
export function QuotaDecision({ project, cardId, wait, ask, compact = false, locked, blockReason, onSubmit, onDone, onFailed }: {
  project: string;
  cardId: string;
  wait: Wait;
  /** The question, when the owner is being asked. */
  ask: string;
  compact?: boolean;
  /** Another decision is being sent (the Ticket's send lock). */
  locked: boolean;
  blockReason?: string;
  /** Takes the Ticket's send lock; false = someone else holds it. */
  onSubmit: () => boolean;
  onDone: (receipt: string) => void;
  onFailed: (message: string) => void;
}) {
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState("");
  const send = async (choice: QuotaChoice) => {
    if (!onSubmit()) return;
    setBusy(true);
    setErr("");
    try {
      await api.quotaDecision(project, cardId, choice, wait.episode);
      onDone(receipts[choice](wait));
    } catch (x) {
      setErr((x as Error).message);
      onFailed((x as Error).message); // a refusal means the quota changed: the page re-reads
    } finally {
      setBusy(false);
    }
  };
  const off = busy || locked;
  const useAlt = wait.canSubstitute && wait.decided !== "substitute";
  const altName = wait.substituteProvider ?? "the alternative";

  const status = wait.needsOwner ? null : <p className="quota-status">{quotaStatus(wait)}</p>;
  const tryNow = (
    <BarButton key="try" busy={off} blockReason={blockReason} onClick={() => send("try_now")}>Try now</BarButton>
  );
  const tryNote = <p className="quiet quota-note">Try now lets one card try {wait.provider} again at once. Any waiting {wait.provider} card may go first.</p>;
  const buttons = [
    ...(wait.decided === "substitute"
      ? [<BarButton key="wait" busy={off} blockReason={blockReason} onClick={() => send("wait")}>Wait instead</BarButton>]
      : []),
    ...(useAlt
      ? [<BarButton key="sub" busy={off} blockReason={blockReason} onClick={() => send("substitute")}>Use {altName} for this run</BarButton>]
      : []),
    ...(wait.needsOwner
      ? [<BarButton key="wait" primary busy={off} blockReason={blockReason} onClick={() => send("wait")}>Wait</BarButton>]
      : []),
  ];

  return (
    <section className={`decide quota-decide${compact ? " focus-decide" : ""}`} aria-label={wait.needsOwner ? "Decision" : "Waiting for quota"}>
      {wait.needsOwner && (compact ? <h2 className="ask">{ask}</h2> : <p className="ask">{ask}</p>)}
      {status}
      {wait.needsOwner && (
        <p className="consequence">
          Waiting keeps the card here and lets other cards run. Using {altName} runs this stage once; the card's later stages go back to {wait.provider} when it returns.
        </p>
      )}
      {err && <p className="error" role="alert">{err}</p>}
      {/* A card with nothing to choose shows its status and Try now only, so no button is a no-op (L2). On a phone Try now is folded. */}
      {compact
        ? (
          <>
            {buttons.length > 0 && <DecisionBar blockReason={blockReason}>{buttons}</DecisionBar>}
            <details className="focus-extra">
              <summary>More</summary>
              <div className="actions">{tryNow}</div>
              {tryNote}
            </details>
          </>
        )
        : (
          <>
            <DecisionBar blockReason={blockReason}>{[...buttons, tryNow]}</DecisionBar>
            {tryNote}
          </>
        )}
    </section>
  );
}
