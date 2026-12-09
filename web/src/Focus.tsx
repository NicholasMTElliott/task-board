import { useEffect, useRef, type RefObject } from "react";
import "./focus.css";
import type { CardSummary } from "./api";

// Pieces shared by the phone Focus layout and the full card: the receipt that follows a decision, and the Focus header and
// notices. Agent text never reaches these components except through the card title, which renders as plain text.

const cardLink = (project: string, id: string) => `#/p/${project}/c/${id}`;

// Was focus inside the ticket, and has it since dropped to <body> without the owner moving it? A removed element may fire no
// blur (or one after it is gone), so `inTicket` is cleared only when the element that lost focus is still on the page.
let inTicket = false;
if (typeof document !== "undefined") {
  document.addEventListener("focusin", (e) => { inTicket = !!(e.target as Element | null)?.closest?.(".ticket"); });
  document.addEventListener("focusout", (e) => {
    const target = e.target as Node | null;
    if (e.relatedTarget) return;
    setTimeout(() => { if (target?.isConnected && (!document.activeElement || document.activeElement === document.body)) inTicket = false; }, 0);
  });
}

/** True when focus was in the ticket and an update removed that element (focus is now on <body> or nowhere). */
export function focusLostWithTicket(): boolean {
  const active = document.activeElement;
  return inTicket && (!active || active === document.body);
}

/** "‹ Inbox", the card's number and title (two lines at most), and "Card ›" for the full card. */
export function FocusHeader({ project, card, headingRef, split, position }: {
  project: string; card: CardSummary; headingRef: RefObject<HTMLHeadingElement | null>;
  /** Beside the inbox pane on a wide screen: the pane is the inbox, so "‹ Inbox" gives way to a kicker and "Exit focus". */
  split?: boolean;
  /** Where this card sits in the owner's queue ("Review 2 of 5"); unset when it isn't in the queue. */
  position?: { index: number; total: number };
}) {
  if (split) {
    return (
      <header className="focus-head focus-head-split">
        {position && <p className="focus-kicker">Review {position.index} of {position.total}</p>}
        <h1 ref={headingRef} tabIndex={-1} title={card.title}>
          <span className="ref">#{card.id}</span> {card.title}
        </h1>
        <a className="focus-exit" href={`${cardLink(project, card.id)}/full`}>Exit focus</a>
      </header>
    );
  }
  return (
    <header className="focus-head">
      <a className="focus-back" href={`#/p/${project}`}><span aria-hidden="true">‹ </span>Inbox</a>
      <h1 ref={headingRef} tabIndex={-1} title={card.title}>
        <span className="ref">#{card.id}</span> {card.title}
      </h1>
      <a className="focus-full" href={`${cardLink(project, card.id)}/full`}>Card<span aria-hidden="true"> ›</span></a>
    </header>
  );
}

/**
 * What happened to the decision just made, and where to go next. One component for both layouts: the node holding
 * "Review next" keeps its identity (`key="primary"`) while its text and target follow the live queue, so focus on it
 * survives a poll. Plain text only.
 */
export function Receipt({ text, project, cardId, next, nextRef, compact, onDismiss }: {
  text: string; project: string; cardId: string; next: CardSummary | undefined;
  nextRef: RefObject<HTMLAnchorElement | null>; compact: boolean; onDismiss: () => void;
}) {
  const primary = (
    <a ref={nextRef} key="primary" className="next-link" href={next ? cardLink(project, next.id) : `#/p/${project}`}>
      {next ? `Review next: #${next.id} ${next.title}` : "Back to inbox"}
    </a>
  );
  if (compact) {
    return (
      <div className="receipt receipt-focus">
        <p role="status">{text}</p>
        {!next && <p className="receipt-empty">Nothing else needs you right now.</p>}
        <p className="receipt-next">
          <a key="details" className="inbox-link" href={`${cardLink(project, cardId)}/full`}>Details</a>
          {next && <a key="secondary" className="inbox-link" href={`#/p/${project}`}>Back to inbox</a>}
          {primary}
        </p>
      </div>
    );
  }
  return (
    <div className="receipt">
      <p role="status">{text}</p>
      <p className="receipt-next">
        {primary}
        {!next && <span className="receipt-empty"> Nothing else needs you right now.</span>}
        {next && <a key="secondary" className="inbox-link" href={`#/p/${project}`}>Back to inbox</a>}
        <button className="link" onClick={onDismiss}>Dismiss</button>
      </p>
    </div>
  );
}

/** The card needs the owner again after a decision (the next step, a reviewer's question): the receipt gives way to it. */
export function NeedsAgain({ ask, onContinue }: { ask: string; onContinue: () => void }) {
  return (
    <p className="focus-notice needs-again">
      This card needs you again: {ask}{" "}
      <button type="button" className="primary" onClick={onContinue}>Continue</button>
    </p>
  );
}

/** The card moved on while the owner had it open (another tab, an agent, a worker took it). */
export function NoLongerNeeds({ project, card, next }: { project: string; card: CardSummary; next: CardSummary | undefined }) {
  // The decision the owner was in is gone from the page. Only when the update removed the focused control does the notice
  // take focus; focus anywhere else stays where it is.
  const ref = useRef<HTMLElement>(null);
  useEffect(() => {
    if (focusLostWithTicket()) ref.current?.focus();
  }, []);
  return (
    <section ref={ref} tabIndex={-1} className="focus-notice no-longer" aria-label="Status">
      <p>This card no longer needs you: it's in {card.column}.</p>
      <p className="receipt-next">
        <a className="inbox-link" href={`${cardLink(project, card.id)}/full`}>Full card</a>
        <a className="next-link" href={next ? cardLink(project, next.id) : `#/p/${project}`}>
          {next ? `Review next: #${next.id} ${next.title}` : "Back to inbox"}
        </a>
      </p>
    </section>
  );
}
