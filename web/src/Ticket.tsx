import { useCallback, useEffect, useState } from "react";
import { api, type CardDetail, type Column, type Question, type StepsInfo } from "./api";
import { QuestionsDecision } from "./Questions";
import { Sections } from "./Sections";
import { ContractDecision, StepDecision, StepTimeline, currentStep, lastAttempt } from "./Steps";
import { actionsFor, askFor, kindOf, laneOf, laneText, outcomeLine, receiptFor, splitVerdict, toChunk, workingTag, type Chunk } from "./board";

type Props = { project: string; cardId: string; columns: Column[]; user: string; onChanged: () => void };

export function Ticket({ project, cardId, columns, user, onChanged }: Props) {
  const [detail, setDetail] = useState<CardDetail | null>(null);
  const [loadErr, setLoadErr] = useState("");
  const [actionErr, setActionErr] = useState("");
  const [receipt, setReceipt] = useState("");
  const [busy, setBusy] = useState(false);
  const [note, setNote] = useState("");
  const [steps, setSteps] = useState<StepsInfo | null>(null);
  const [questions, setQuestions] = useState<Question[]>([]);

  const load = useCallback((): Promise<void> => {
    api.steps(project, cardId).then(setSteps).catch(() => { /* no step data for this card */ });
    api.questions(project, cardId).then(setQuestions).catch(() => setQuestions([]));
    return api.card(project, cardId)
      .then((d) => { setDetail(d); setLoadErr(""); })
      .catch((e) => setLoadErr(e.message)); // keep showing what we have; polling retries
  }, [project, cardId]);

  useEffect(() => {
    setDetail(null);
    setSteps(null);
    setQuestions([]);
    setReceipt("");
    load();
    const t = setInterval(() => document.visibilityState === "visible" && load(), 10_000);
    return () => clearInterval(t);
  }, [load]);

  if (!detail) {
    return loadErr
      ? <p className="error" role="alert">{loadErr} <a href={`#/p/${project}`}>Back to board</a></p>
      : <p className="quiet">Loading…</p>;
  }

  const card = detail.card;
  const lane = laneOf(card, columns);
  const ask = lane === "you" || lane === "backlog" ? askFor(card, columns) : "";
  const chunks = detail.history.map(toChunk);
  const latestAgent = [...chunks].reverse().find((c) => c.isAgent);
  const answering = card.column.endsWith("Questions");
  const verdict = latestAgent ? splitVerdict(latestAgent.text) : null;
  const done = outcomeLine(card, chunks, lane);
  const stepNow = steps ? currentStep(steps.steps) : null;
  const attemptNow = lastAttempt(stepNow);
  const decided = (text: string) => { setReceipt(text); load(); onChanged(); };
  // Plan and step decisions have their own boxes; the generic move box covers everything else.
  // Structured questions take over the decision box wherever the card waits on the owner.
  const asking = questions.length > 0 && lane === "you";
  const planDecision = !asking && card.column === "Contract Review" && steps?.contractStatus === "proposed" && steps.steps.length > 0;
  const stepDecision = !asking && card.column === "Step Review" && stepNow && attemptNow && (attemptNow.status === "presented" || attemptNow.status === "failed");

  const showDecide = !!ask && !asking && !planDecision && !stepDecision;

  // An answer is required only for the "send it back to the agent" action, not for manual moves.
  const move = async (to: string, needsAnswer = false) => {
    if (needsAnswer && !note.trim()) {
      setActionErr("Write your answer first.");
      return;
    }
    setBusy(true);
    setActionErr("");
    let posted = false;
    try {
      if (note.trim()) {
        await api.comment(project, cardId, note.trim());
        setNote(""); // posted; a failed move below must not post it again on retry
        posted = true;
      }
      await api.move(project, cardId, to);
      setReceipt(receiptFor(to, posted));
      load();
      onChanged();
    } catch (x) {
      const msg = (x as Error).message;
      setActionErr(posted ? `Answer saved, but moving the card failed: ${msg} Retry the button to move it.` : msg);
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
        <span className={`tag tag-${lane}`}>{lane === "agents" ? workingTag(card) : laneText[lane]}</span>
        <h1>
          <span className="ref">#{card.id}</span> {card.title}
        </h1>
        <p className="where">{kindOf(card)} in {card.column}</p>
      </header>

      {card.working && (
        <p className="working-note">
          {card.working.by} has been working on this since <time dateTime={card.working.since}>{clock(card.working.since)}</time>.
          If that worker stops, it runs again after <time dateTime={card.working.until}>{clock(card.working.until)}</time>.
        </p>
      )}

      {loadErr && <p className="banner error" role="alert">Can't refresh: {loadErr}. Showing the last loaded version.</p>}

      {actionErr && !showDecide && <p className="error" role="alert">{actionErr}</p>}

      {receipt && (
        <p className="receipt" role="status">
          {receipt} <button className="link" onClick={() => setReceipt("")}>Dismiss</button>
        </p>
      )}

      {done && <p className="outcome">{done}</p>}

      <Sections project={project} cardId={cardId} sections={detail.sections ?? []} column={card.column}
        working={!!card.working} user={user} reload={load} />

      {asking && <QuestionsDecision project={project} cardId={cardId} questions={questions} onDone={decided} />}
      {planDecision && <ContractDecision project={project} cardId={cardId} info={steps!} onDone={decided} />}
      {stepDecision && <StepDecision project={project} step={stepNow!} attempt={attemptNow!} onDone={decided} />}

      {showDecide && (
        <section className="decide" aria-label="Decision">
          {verdict?.verdict && <p className="verdict">{verdict.verdict}</p>}
          <p className="ask">{ask}</p>

          {detail.blockedBy.length > 0 && (
            <p className="callout blocker">
              <strong>BLOCKER</strong> Waiting on{" "}
              {detail.blockedBy.map((b, i) => (
                <span key={b.id}>
                  {i > 0 && ", "}
                  <a href={`#/p/${project}/c/${b.id}`}>#{b.id} {b.title}</a> ({b.column})
                </span>
              ))}
              .
            </p>
          )}

          {latestAgent && verdict?.rest && (
            <div className="evidence">
              <p className="evidence-title">From the agent: {latestAgent.title}</p>
              <pre className="agent-text">{verdict.rest.split("\n").slice(0, 10).join("\n")}</pre>
            </div>
          )}

          <label className="note">
            {answering ? "Your answer" : "Note for the agent (optional)"}
            <textarea value={note} onChange={(e) => setNote(e.target.value)} rows={answering ? 3 : 2} />
          </label>
          {actionErr && <p className="error" role="alert">{actionErr}</p>}
          <div className="actions">
            {actionsFor(card, columns).map((a) => (
              <button key={a.to} className={a.primary ? "primary" : ""} disabled={busy} onClick={() => move(a.to, answering && a.primary)}>
                {answering && a.primary ? "Send answer" : a.label}
              </button>
            ))}
          </div>
        </section>
      )}

      {!ask && detail.blockedBy.length > 0 && (
        <p className="callout blocker">
          <strong>BLOCKER</strong> Waiting on {detail.blockedBy.map((b) => `#${b.id} ${b.title ?? ""} (${b.column})`).join(", ")}.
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

      {steps && steps.steps.length > 0 && !planDecision && (
        <StepTimeline project={project} cardId={cardId} info={steps} onChanged={load} working={!!card.working}
          decidingStepId={stepDecision ? stepNow!.id : undefined} />
      )}

      <History chunks={chunks} collapsed={lane === "done"} />

      <section aria-labelledby="comment-h">
        <h2 id="comment-h" className="visually-hidden">Comment</h2>
        <CommentBox project={project} cardId={cardId} onPosted={load} />
      </section>

      <details className="details">
        <summary>Details: description and manual moves</summary>
        <pre className="agent-text">{detail.body || "(empty)"}</pre>
        {card.working
          ? <p className="quiet">Moves are off while an agent is working on this card.</p>
          : <MoveTo columns={columns} current={card.column} disabled={busy} onMove={move} />}
      </details>
    </article>
  );
}

const clock = (iso: string) => new Date(iso).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });

function History({ chunks, collapsed }: { chunks: Chunk[]; collapsed: boolean }) {
  const list = chunks.length === 0
    ? <p className="empty">No history yet. Entries appear here as agents and people work on the card.</p>
    : <ol className="history">{chunks.map((c, i) => <HistoryItem key={i} chunk={c} />)}</ol>;
  return collapsed ? (
    <details className="history-wrap">
      <summary>What happened ({chunks.length} entries)</summary>
      {list}
    </details>
  ) : (
    <section aria-labelledby="history-h">
      <h2 id="history-h">What happened</h2>
      {list}
    </section>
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
          setErr("");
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
