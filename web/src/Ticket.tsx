import { useCallback, useEffect, useState } from "react";
import { api, type CardDetail, type Column } from "./api";
import { actionsFor, askFor, kindOf, laneOf, laneText, toChunk, type Chunk } from "./board";

type Props = { project: string; cardId: string; columns: Column[]; onChanged: () => void };

export function Ticket({ project, cardId, columns, onChanged }: Props) {
  const [detail, setDetail] = useState<CardDetail | null>(null);
  const [err, setErr] = useState("");
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState("");

  const load = useCallback(() => {
    api.card(project, cardId).then(setDetail).catch((e) => setErr(e.message));
  }, [project, cardId]);

  useEffect(() => {
    setDetail(null);
    load();
    const t = setInterval(() => document.visibilityState === "visible" && load(), 10_000);
    return () => clearInterval(t);
  }, [load]);

  if (err) return <p className="error" role="alert">{err} <a href={`#/p/${project}`}>Back to board</a></p>;
  if (!detail) return <p className="quiet">Loading…</p>;

  const card = detail.card;
  const lane = laneOf(card.column, columns);
  const ask = lane === "you" || lane === "backlog" ? askFor(card) : "";
  const chunks = detail.comments.map(toChunk);
  const latestAgent = [...chunks].reverse().find((c) => c.isAgent);
  const answering = card.column.endsWith("Questions");

  const move = async (to: string) => {
    setBusy(true);
    setErr("");
    try {
      if (note.trim()) {
        await api.comment(project, cardId, note.trim());
        setNote(""); // posted; a failed move below must not post it again on retry
      }
      await api.move(project, cardId, to);
      load();
      onChanged();
    } catch (x) {
      setErr((x as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <article className="ticket">
      <nav className="crumbs" aria-label="Breadcrumb">
        <a href={`#/p/${project}`}>Board</a>
        {detail.parent && (
          <a href={`#/p/${project}/c/${detail.parent.id}`}>#{detail.parent.id} {detail.parent.title}</a>
        )}
      </nav>

      <header className="ticket-head">
        <span className={`tag tag-${lane}`}>{lane === "agents" ? card.column : laneText[lane]}</span>
        <h1>
          <span className="ref">#{card.id}</span> {card.title}
        </h1>
        <p className="where">{kindOf(card)} in {card.column}</p>
      </header>

      {ask && (
        <section className="decide" aria-label="Decision">
          {latestAgent && (
            <div className="evidence">
              <p className="evidence-title">Latest from the agent: {latestAgent.title}</p>
              <pre className="agent-text">{latestAgent.text.split("\n").filter((l) => l.trim()).slice(0, 12).join("\n")}</pre>
            </div>
          )}
          <p className="ask">{ask}</p>
          <label className="note">
            {answering ? "Your answer" : "Note for the agent (optional)"}
            <textarea value={note} onChange={(e) => setNote(e.target.value)} rows={2} />
          </label>
          <div className="actions">
            {actionsFor(card).map((a) => (
              <button key={a.to} className={a.primary ? "primary" : ""} disabled={busy} onClick={() => move(a.to)}>
                {a.label}
              </button>
            ))}
            <MoveTo columns={columns} current={card.column} disabled={busy} onMove={move} />
          </div>
        </section>
      )}

      {detail.blockedBy.length > 0 && (
        <p className="callout caution">
          Blocked until {detail.blockedBy.map((b) => `#${b.id} ${b.title ?? ""} (${b.column})`).join(", ")} is done.
        </p>
      )}

      {detail.children.length > 0 && (
        <section aria-labelledby="children-h">
          <h2 id="children-h">{kindOf(card) === "Epic" ? "Stories" : "Tasks"}</h2>
          <ul className="run-list">
            {detail.children.map((c) => (
              <li key={c.id}>
                <a className="row" href={`#/p/${project}/c/${c.id}`}>
                  <span className="row-title"><span className="ref">#{c.id}</span> {c.title}</span>
                </a>
              </li>
            ))}
          </ul>
        </section>
      )}

      <section aria-labelledby="history-h">
        <h2 id="history-h">What happened</h2>
        {chunks.length === 0 ? (
          <p className="empty">No history yet. Entries appear here as agents and people work on the card.</p>
        ) : (
          <ol className="history">
            {chunks.map((c, i) => <HistoryItem key={i} chunk={c} />)}
          </ol>
        )}
        <CommentBox project={project} cardId={cardId} onPosted={load} />
      </section>

      <details className="details">
        <summary>Details: full card text</summary>
        <pre className="agent-text">{detail.body || "(empty)"}</pre>
        {lane !== "you" && lane !== "backlog" && (
          <MoveTo columns={columns} current={card.column} disabled={busy} onMove={move} />
        )}
      </details>
    </article>
  );
}

function HistoryItem({ chunk }: { chunk: Chunk }) {
  const lines = chunk.text.split("\n").filter((l) => l.trim());
  const short = lines.slice(0, 3).join("\n");
  const long = lines.length > 3;
  return (
    <li className={chunk.isAgent ? "h-agent" : "h-human"}>
      <div className="h-head">
        <span className="h-title">{chunk.title}</span>
        <span className="h-meta">
          {chunk.author}, <time dateTime={chunk.when.toISOString()}>{chunk.when.toLocaleString()}</time>
        </span>
      </div>
      {/* Agent output is untrusted (prompt injection): plain text only, never HTML. */}
      {long ? (
        <details>
          <summary><pre className="agent-text">{short}</pre></summary>
          <pre className="agent-text">{lines.slice(3).join("\n")}</pre>
        </details>
      ) : (
        <pre className="agent-text">{short}</pre>
      )}
    </li>
  );
}

function MoveTo({ columns, current, disabled, onMove }: {
  columns: Column[]; current: string; disabled: boolean; onMove: (to: string) => void;
}) {
  const [to, setTo] = useState("");
  return (
    <span className="move-to">
      <label>
        <span className="visually-hidden">Move to column</span>
        <select value={to} onChange={(e) => setTo(e.target.value)} disabled={disabled}>
          <option value="">Move to…</option>
          {columns.filter((c) => c.name !== current).map((c) => (
            <option key={c.name} value={c.name}>{c.name}</option>
          ))}
        </select>
      </label>
      {to && <button disabled={disabled} onClick={() => onMove(to)}>Move</button>}
    </span>
  );
}

function CommentBox({ project, cardId, onPosted }: { project: string; cardId: string; onPosted: () => void }) {
  const [text, setText] = useState("");
  const [err, setErr] = useState("");
  return (
    <form
      className="comment-box"
      onSubmit={async (e) => {
        e.preventDefault();
        try {
          await api.comment(project, cardId, text.trim());
          setText("");
          onPosted();
        } catch (x) {
          setErr((x as Error).message);
        }
      }}
    >
      <label>
        Add a comment
        <textarea value={text} onChange={(e) => setText(e.target.value)} rows={2} />
      </label>
      {err && <p className="error">{err}</p>}
      <button disabled={!text.trim()}>Post comment</button>
    </form>
  );
}
