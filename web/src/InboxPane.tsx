import "./split.css";
import type { CardSummary, Column } from "./api";

// The inbox beside an open decision on a wide screen (UX3 slice 5 fills it in). Today it is an empty landmark: the seam
// App renders when a ticket reports the "split" layout.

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

export function InboxPane(_props: InboxPaneProps) {
  return <nav className="inbox-pane" aria-label="Inbox" data-testid="inbox-pane" />;
}
