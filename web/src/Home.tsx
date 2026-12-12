import { useEffect, useRef, useState, type SyntheticEvent } from "react";
import "./home.css";
import { api, type CardSummary, type Column } from "./api";
import { askFor, kindOf, laneOf, laneText, questionLine, rankForOwner, rankReason, stepLine, waited, waitTag, workingTag, type Lane } from "./board";
import { parseHash } from "./route";
import { useMinuteClock } from "./useMinuteClock";

type Props = { project: string; columns: Column[]; cards: CardSummary[]; onChanged: () => void };

// Which lane disclosures the owner opened, kept for the session: Back from a ticket remounts Home, and the scroll position
// it restores belongs to the page as it was (with the lists open).
// Kept per history entry (the index useInboxScroll tags it with), so a later visit to the inbox can't change the height of an
// earlier one the owner comes Back to.
const openLanes = new Map<number | string, Set<string>>();
const entryOf = () => (history.state as { idx?: number } | null)?.idx ?? "new";
const laneToggle = (key: string) => ({
  open: openLanes.get(entryOf())?.has(key) || undefined,
  onToggle: (e: SyntheticEvent<HTMLDetailsElement>) => {
    const at = entryOf();
    const set = openLanes.get(at) ?? new Set<string>();
    if (e.currentTarget.open) set.add(key); else set.delete(key);
    openLanes.set(at, set);
  },
});

export function Home({ project, columns, cards, onChanged }: Props) {
  // Both the inbox and the New card page (#/p/{p}/new) render here: App re-renders on every hash change, and the
  // note "Added #57 to the backlog." has to survive the trip from the page back to the inbox.
  const [added, setAdded] = useState("");
  const isNew = !!parseHash().isNew;
  const created = (id: string) => {
    setAdded(`Added #${id} to the backlog.`);
    onChanged();
  };
  const by = (lane: Lane) => cards.filter((c) => laneOf(c, columns) === lane);
  const you = rankForOwner(by("you"));
  const reason = rankReason(you);
  const working = by("agents");
  const queued = by("queued");
  const backlog = by("backlog");
  const done = by("done");
  const waiting = by("other");

  if (isNew) return <NewCardPage project={project} onCreated={created} />;

  return (
    <>
    {added && <p className="banner flash" role="status">{added}</p>}
    <div className="home">
      <section className="lane-you" aria-labelledby="you-h">
        <h2 id="you-h">Waiting on you</h2>
        {you.length === 0 ? (
          <p className="empty">Nothing to review. Agents will put work here when it needs a decision.</p>
        ) : (
          <ol className="decision-list">
            {you.map((c, i) => (
              <li key={c.id}>
                <a className={i === 0 ? "decision next" : "decision"} href={`#/p/${project}/c/${c.id}`}>
                  {c.column === "Error" && <span className="tag tag-stop">Run failed</span>}
                  <span className="decision-title">
                    <span className="ref">#{c.id}</span> {c.title}
                  </span>
                  <span className="decision-ask">{c.question ? questionLine(c.question) : askFor(c, columns)}</span>
                  {stepLine(c) && <StepMeter card={c} />}
                  <span className="decision-where"><Priority card={c} />{kindOf(c)}<span className="where-in"> in {c.column}</span><Waiting card={c} /></span>
                  {i === 0 && reason && <span className="decision-reason">{reason}</span>}
                </a>
              </li>
            ))}
          </ol>
        )}
      </section>

      <section className="lane-agents" aria-labelledby="agents-h">
        <h2 id="agents-h">In progress</h2>
        {working.length === 0 && queued.length === 0 && waiting.length === 0 ? (
          <p className="empty">Nothing is in progress. Send a backlog card to design to start an agent.</p>
        ) : (
          <ul className="run-list">
            {working.map((c) => <Row key={c.id} project={project} card={c} lane="agents" />)}
            {queued.map((c) => <Row key={c.id} project={project} card={c} lane="queued" />)}
            {waiting.map((c) => <Row key={c.id} project={project} card={c} lane="other" />)}
          </ul>
        )}
      </section>

      <section className="lane-backlog" aria-labelledby="backlog-h">
        <h2 id="backlog-h">Backlog</h2>
        <NewCard project={project} onCreated={created} />
        {backlog.length > BACKLOG_SHOWN ? (
          <details className="backlog-more" {...laneToggle(`${project}:backlog`)}>
            <summary>Backlog cards ({backlog.length})</summary>
            <ul className="run-list">
              {backlog.map((c) => <Row key={c.id} project={project} card={c} lane="backlog" />)}
            </ul>
          </details>
        ) : backlog.length > 0 && (
          <ul className="run-list">
            {backlog.map((c) => <Row key={c.id} project={project} card={c} lane="backlog" />)}
          </ul>
        )}
      </section>

      {done.length > 0 && (
        <details className="lane-done" {...laneToggle(`${project}:done`)}>
          <summary>Done ({done.length})</summary>
          <ul className="run-list">
            {done.map((c) => <Row key={c.id} project={project} card={c} lane="done" />)}
          </ul>
        </details>
      )}
    </div>
    </>
  );
}

/** The card's priority as a small tag; nothing when it has none. Words and a border, never colour alone. */
function Priority({ card }: { card: CardSummary }) {
  return card.priority ? <span className="prio"><span className="visually-hidden">Priority </span>{card.priority}</span> : null;
}

/** " · waiting 3 h", from when the card entered its column; nothing when the server has no time. */
function Waiting({ card }: { card: CardSummary }) {
  const w = waited(card);
  return w ? <span className="waiting"> · waiting {w.ago}</span> : null;
}

/** More than this many backlog cards collapse behind a summary, so New card and the lanes above stay in reach. */
const BACKLOG_SHOWN = 5;

function Row({ project, card, lane }: { project: string; card: CardSummary; lane: Lane }) {
  const now = useMinuteClock();
  return (
    <li>
      <a className="row" href={`#/p/${project}/c/${card.id}`}>
        <span className="row-title">
          <span className="ref">#{card.id}</span> {card.title}
        </span>
        <span className="row-meta">
          <span className={`tag tag-${lane}`}>{lane === "agents" ? workingTag(card, now) : card.wait && lane === "queued" ? waitTag(card.wait) : lane === "other" ? card.column : laneText[lane]}</span>
          <Priority card={card} />
          {/* One flex child, so "Task · waiting 3 h" reads as one phrase and the row gap doesn't split it. */}
          <span>
            <span className="row-kind">{kindOf(card)}</span>
            {(lane === "queued" || lane === "other") && <Waiting card={card} />}
          </span>
        </span>
        {lane !== "done" && stepLine(card) && <StepMeter card={card} />}
      </a>
    </li>
  );
}

/** Plan position as text plus a segmented bar (one segment per step). The text carries the meaning. */
function StepMeter({ card }: { card: CardSummary }) {
  const p = card.steps!;
  return (
    <span className="step-meter">
      <span className="step-meter-text">{stepLine(card)}</span>
      <span className="step-meter-bar" aria-hidden="true">
        {Array.from({ length: p.total }, (_, i) => (
          <span key={i} className={i < p.done ? "seg done" : i === p.done ? `seg now ${p.currentStatus ?? ""}` : "seg"} />
        ))}
      </span>
    </span>
  );
}

/** The Backlog lane's button: opens the form in place. */
function NewCard({ project, onCreated }: { project: string; onCreated: (id: string) => void }) {
  const [open, setOpen] = useState(false);
  if (!open) return <button onClick={() => setOpen(true)}>New card</button>;
  return <NewCardForm project={project} autoFocusTitle onCreated={(id) => { setOpen(false); onCreated(id); }} onCancel={() => setOpen(false)} />;
}

/** The New card page (#/p/{project}/new): the same form on its own screen. Adding returns to the inbox, which says what was added. */
export function NewCardPage({ project, onCreated }: { project: string; onCreated: (id: string) => void }) {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => { heading.current?.focus(); }, []);
  const inbox = `#/p/${encodeURIComponent(project)}`;
  return (
    <section className="new-card-page" aria-labelledby="new-card-h">
      <p className="crumbs"><a href={inbox}>Back to inbox</a></p>
      <h1 id="new-card-h" ref={heading} tabIndex={-1}>New card</h1>
      <NewCardForm project={project} onCreated={(id) => { onCreated(id); location.hash = inbox; }} onCancel={() => { location.hash = inbox; }} />
    </section>
  );
}

function NewCardForm({ project, autoFocusTitle = false, onCreated, onCancel }: {
  project: string; autoFocusTitle?: boolean; onCreated: (id: string) => void; onCancel: () => void;
}) {
  const [title, setTitle] = useState("");
  const [body, setBody] = useState("");
  const [kind, setKind] = useState<"task" | "story" | "epic">("task");
  const [err, setErr] = useState("");
  const [busy, setBusy] = useState(false);

  return (
    <form
      className="new-card"
      onSubmit={async (e) => {
        e.preventDefault();
        setBusy(true);
        try {
          const made = await api.createCard(project, { title, body, type: kind });
          onCreated(made.id);
        } catch (x) {
          setErr((x as Error).message);
          setBusy(false);
        }
      }}
    >
      <label>
        Title
        <input value={title} onChange={(e) => setTitle(e.target.value)} required autoFocus={autoFocusTitle} maxLength={200} />
      </label>
      <fieldset className="kind-pick">
        <legend>Card type</legend>
        {(["task", "story", "epic"] as const).map((k) => (
          <label key={k}>
            <input type="radio" name="kind" checked={kind === k} onChange={() => setKind(k)} />
            {k === "task" ? "Task: one small change" : k === "story" ? "Story: a feature, split into tasks" : "Epic: a goal, split into stories"}
          </label>
        ))}
      </fieldset>
      <label>
        What should be true when it's done?
        <textarea value={body} onChange={(e) => setBody(e.target.value)} rows={5} />
      </label>
      {err && <p className="error" role="alert">{err}</p>}
      <div className="actions">
        <button className="primary" disabled={busy}>Add to backlog</button>
        <button type="button" onClick={onCancel}>Cancel</button>
      </div>
    </form>
  );
}
