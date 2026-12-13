import { useEffect, useRef } from "react";
import "./split.css";
import type { CardSummary, Column } from "./api";
import { askFor, capabilityPhrase, elapsed, laneOf, questionLine, rankReason, resourcePhrase, stageName, waited } from "./board";
import { useMinuteClock } from "./useMinuteClock";

// The inbox beside an open decision on a wide screen (UX3 slice 5): "Needs you" in the order Home ranks it, then the
// agents at work. App renders it only while the open ticket latched the split layout, and keeps it across Review next,
// so its scroll position survives. Card text is plain text.

export type InboxPaneProps = {
  project: string;
  columns: Column[];
  /** Every card of the project (undefined while the list loads). */
  cards?: CardSummary[];
  /** The owner's queue in Home's order (`rankForOwner` over the "you" lane). */
  queue: CardSummary[];
  /** The card open on the right. */
  openId: string;
};

const href = (project: string, id: string) => `#/p/${project}/c/${id}`;

export function InboxPane({ project, columns, cards, queue, openId }: InboxPaneProps) {
  const now = useMinuteClock();
  const navRef = useRef<HTMLElement>(null);
  const list = cards ?? [];

  // The open card stays under "Open" once it has left the owner's queue (decided here, or moved by a live update), until
  // the owner navigates to another card. A card that was never in the queue (a backlog card) is shown there too.
  const seen = useRef<{ id: string; queued: boolean }>({ id: openId, queued: false });
  if (seen.current.id !== openId) seen.current = { id: openId, queued: false };
  const inQueue = queue.some((c) => c.id === openId);
  if (inQueue) seen.current.queued = true;
  const open = inQueue ? undefined : list.find((c) => c.id === openId);
  // The pinned card is listed once, under "Open" (a card that moved to an agent stage must not be a second current link).
  const working = list.filter((c) => laneOf(c, columns) === "agents" && c.id !== open?.id);
  const queued = list.filter((c) => laneOf(c, columns) === "queued" && c.id !== open?.id);
  const reason = rankReason(queue);

  // The selected row comes into view when the selection changes; a live update never scrolls the list.
  useEffect(() => {
    navRef.current?.querySelector('[aria-current="page"]')?.scrollIntoView({ block: "nearest" });
  }, [openId]);

  const skip = () => document.querySelector<HTMLElement>(".ticket-focus h1")?.focus();

  return (
    <nav ref={navRef} className="inbox-pane" aria-label="Inbox" data-testid="inbox-pane">
      <button type="button" className="skip-decision" onClick={skip}>Skip to decision</button>

      {open && (
        <section aria-labelledby="pane-open-h">
          <h2 id="pane-open-h">Open</h2>
          <ul className="pane-list">
            <li>
              <a className="pane-row" href={href(project, open.id)} aria-current="page">
                <span className="pane-title"><span className="ref">#{open.id}</span> {open.title}</span>
                <span className="pane-meta">{seen.current.queued ? `now in ${open.column}` : `in ${open.column}`}</span>
              </a>
            </li>
          </ul>
        </section>
      )}

      <section aria-labelledby="pane-you-h">
        <h2 id="pane-you-h">Needs you ({queue.length})</h2>
        {queue.length === 0
          ? <p className="empty">Nothing to review. Agents will put work here when it needs a decision.</p>
          : (
            <ol className="pane-list">
              {queue.map((c, i) => {
                const w = waited(c);
                return (
                  <li key={c.id}>
                    <a className="pane-row" href={href(project, c.id)} aria-current={c.id === openId ? "page" : undefined}>
                      <span className="pane-title">
                        {c.column === "Error" && <span className="tag tag-stop">Run failed </span>}
                        <span className="ref">#{c.id}</span> {c.title}
                      </span>
                      <span className="pane-ask">{c.question ? questionLine(c.question) : askFor(c, columns)}</span>
                      {(c.priority || w) && (
                        <span className="pane-meta">
                          {c.priority && <span className="prio"><span className="visually-hidden">Priority </span>{c.priority}</span>}
                          {w && <span>waiting {w.ago}</span>}
                        </span>
                      )}
                      {i === 0 && reason && <span className="pane-reason">{reason}</span>}
                    </a>
                  </li>
                );
              })}
            </ol>
          )}
      </section>

      <section aria-labelledby="pane-agents-h">
        <h2 id="pane-agents-h">Agents</h2>
        {working.length === 0 && queued.length === 0
          ? <p className="empty">No agents are working.</p>
          : (
            <ul className="pane-list">
              {working.map((c) => (
                <li key={c.id}>
                  <a className="pane-row" href={href(project, c.id)} aria-current={c.id === openId ? "page" : undefined}>
                    <span className="pane-title"><span className="ref">#{c.id}</span> {c.title}</span>
                    <span className="pane-meta">{stageName(c.column)}{c.working ? ` · ${elapsed(Date.parse(c.working.since), now)}` : ""}</span>
                  </a>
                </li>
              ))}
              {queued.map((c) => (
                <li key={c.id}>
                  <a className="pane-row" href={href(project, c.id)} aria-current={c.id === openId ? "page" : undefined}>
                    <span className="pane-title"><span className="ref">#{c.id}</span> {c.title}</span>
                    <span className="pane-meta">
                      {c.wait?.reason === "capability"
                        ? `${stageName(c.column)} · ${capabilityPhrase(c.wait)}`
                        : c.wait?.reason === "resource"
                          ? `${stageName(c.column)} · ${resourcePhrase(c.wait)}`
                          : `${stageName(c.column)} ${c.wait?.reason === "quota" ? `waiting for ${c.wait.provider} quota` : "queued"}`}
                    </span>
                  </a>
                </li>
              ))}
            </ul>
          )}
      </section>
    </nav>
  );
}
