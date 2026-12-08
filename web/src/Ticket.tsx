import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import { api, type Blocker, type CardSummary, type Column, type DependencyGate } from "./api";
import { useNoteDraft, useQuestionDrafts } from "./drafts";
import { QuestionsDecision } from "./Questions";
import { dataOf, useResource, type Res } from "./resource";
import { Sections } from "./Sections";
import { ContractDecision, StepDecision, StepTimeline, currentStep, lastAttempt, stepHeading } from "./Steps";
import { actionsFor, askFor, kindOf, laneOf, laneText, outcomeLine, receiptFor, splitVerdict, toChunk, whereLine, workingTag, type Chunk } from "./board";

type Props = {
  project: string; cardId: string; columns: Column[]; user: string;
  /** The owner's queue in Home's order; "Review next" is its first card that isn't this one. */
  queue: CardSummary[];
  /** The owner got here by navigating inside the app: move focus to the heading once the card has loaded. */
  focusHeading: boolean;
  onChanged: () => void;
};

export function Ticket({ project, cardId, columns, user, queue, focusHeading, onChanged }: Props) {
  const headingRef = useRef<HTMLHeadingElement>(null);
  const nextRef = useRef<HTMLAnchorElement>(null);
  const headingFocused = useRef(false);
  const [actionErr, setActionErr] = useState("");
  const [receipt, setReceipt] = useState("");
  const [busy, setBusy] = useState(false);
  // Bumped when the owner submits a decision: responses to requests made before it are dropped.
  const epoch = useRef(0);
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, "generic");
  // A server refusal (the card or plan changed under the owner) stays visible even if its form is replaced.
  const [refusal, setRefusal] = useState("");
  const submitted = useCallback(() => { epoch.current++; setRefusal(""); }, []);
  // After a decision the old form must not come back until a re-read has succeeded (a failed re-read keeps it hidden).
  const [settling, setSettling] = useState(false);
  const [settleFailed, setSettleFailed] = useState(false);
  // Counts recorded decisions. Focus moves to "Review next" once per decision, even when the receipt text repeats.
  const [decisionCount, setDecisionCount] = useState(0);

  const fetchCard = useCallback(() => api.card(project, cardId), [project, cardId]);
  const fetchSteps = useCallback(() => api.steps(project, cardId), [project, cardId]);
  const fetchQuestions = useCallback(() => api.questions(project, cardId), [project, cardId]);
  const cardRes = useResource(fetchCard, epoch);
  const stepsRes = useResource(fetchSteps, epoch);
  const questionsRes = useResource(fetchQuestions, epoch);
  const detail = dataOf(cardRes.res);
  const steps = dataOf(stepsRes.res);
  const questions = dataOf(questionsRes.res);
  const drafts = useQuestionDrafts(project, cardId, questions);

  const { reload: reloadCard } = cardRes;
  const { reload: reloadSteps } = stepsRes;
  const { reload: reloadQuestions } = questionsRes;
  // True when all three resources were read successfully. Only then is a submitted decision's data replaced, so the form it
  // came from can show again (or not, if the card has moved on).
  const load = useCallback(async (): Promise<boolean> => {
    const ok = (await Promise.all([reloadSteps(), reloadQuestions(), reloadCard()])).every(Boolean);
    if (ok) { setSettling(false); setSettleFailed(false); }
    return ok;
  }, [reloadCard, reloadSteps, reloadQuestions]);

  const refused = (message: string) => { setRefusal(message); load(); };

  // The heading isn't rendered while the card loads, so focus waits for the first successful load.
  const loaded = detail !== undefined;
  useEffect(() => {
    if (focusHeading && loaded && !headingFocused.current) {
      headingFocused.current = true;
      headingRef.current?.focus();
    }
  }, [focusHeading, loaded]);

  // A decision was recorded: keep the receipt and put focus on what to do next.
  useEffect(() => {
    if (decisionCount > 0) nextRef.current?.focus();
  }, [decisionCount]);

  useEffect(() => {
    load();
    const t = setInterval(() => document.visibilityState === "visible" && load(), 10_000);
    return () => clearInterval(t);
  }, [load]);

  if (!detail) {
    return cardRes.res.status === "failed"
      ? (
        <p className="error" role="alert">
          {cardRes.res.error} <button onClick={() => load()}>Try again</button> <a href={`#/p/${project}`}>Back to board</a>
        </p>
      )
      : <p className="quiet">Loading…</p>;
  }
  const loadErr = cardRes.res.status === "failed" ? cardRes.res.error : "";

  const card = detail.card;
  const next = queue.find((c) => c.id !== card.id);
  const lane = laneOf(card, columns);
  const ask = lane === "you" || lane === "backlog" ? askFor(card, columns) : "";
  const chunks = detail.history.map(toChunk);
  const answering = card.column.endsWith("Questions");
  // The proof is chosen by the server (the result that produced this decision), never "the latest agent entry".
  const proof = detail.decisionProof;
  const proofChunks = proof?.status === "events"
    ? proof.eventIds.map((id) => chunks.find((c) => c.eventId === id)).filter((c): c is Chunk => !!c)
    : [];
  const headline = proofChunks[0];
  const gateChunks = proofChunks.slice(1);
  const verdict = headline ? splitVerdict(headline.text) : null;
  const missingProof = proof?.status === "missing" || (proof?.status === "events" && !headline);
  const done = outcomeLine(lane, detail.merge);
  const stepNow = steps ? currentStep(steps.steps) : null;
  const attemptNow = lastAttempt(stepNow);
  // A decision was submitted: show the receipt, re-read everything, then let the right form (if any) appear.
  const decided = (text: string) => {
    // New epoch: only reads that start now count, so a poll that began before the decision committed can't end the wait.
    epoch.current++;
    setReceipt(text);
    setDecisionCount((n) => n + 1);
    setSettling(true);
    setSettleFailed(false);
    load().then((ok) => { if (!ok) setSettleFailed(true); });
    onChanged();
  };
  const planDecision = card.column === "Contract Review" && steps?.contractStatus === "proposed" && steps.steps.length > 0;
  const stepDecision = card.column === "Step Review" && !!stepNow && !!attemptNow && (attemptNow.status === "presented" || attemptNow.status === "failed");
  const planOrStepColumn = card.column === "Contract Review" || card.column === "Step Review";

  // Which decision form shows is decided only from resolved data. While something needed is loading
  // or failed with nothing to show, the owner sees that, never a guess. The generic move form needs
  // questions that are confirmed empty and never shows in the plan and step review columns.
  let decision: ReactNode = null;
  let generic = false;
  let stepShown = false;
  // The last answer was "no open questions" but the latest read failed: that may be out of date, so nothing can be sent yet.
  const decidable = lane === "you" || lane === "backlog";
  const unconfirmed = !settling && decidable && questions !== undefined && questions.length === 0 && questionsRes.res.status === "failed";
  const retry = () => { load(); };
  if (settling) {
    if (settleFailed) {
      decision = (
        <section className="decide" aria-label="Decision">
          <p className="error" role="alert">
            Couldn't refresh this card after your decision. <button onClick={retry}>Try again</button>
          </p>
        </section>
      );
    }
  } else {
    if (decidable && questions === undefined) {
      decision = <Unresolved res={questionsRes.res} onRetry={retry} />;
    } else if (decidable && questions !== undefined && questions.length > 0) {
      decision = (
        <>
          {questionsRes.res.status === "failed" && <RefreshBanner what="answers" onRetry={retry} />}
          <QuestionsDecision project={project} cardId={cardId} questions={questions} drafts={drafts} onSubmit={submitted} onDone={decided} onFailed={refused} />
        </>
      );
    } else if (lane === "you" && planOrStepColumn) {
      if (steps === undefined) {
        decision = <Unresolved res={stepsRes.res} onRetry={retry} />;
      } else {
        const banner = (
          <>
            {unconfirmed && <UnconfirmedBanner onRetry={retry} />}
            {stepsRes.res.status === "failed" && <RefreshBanner what="note" onRetry={retry} />}
          </>
        );
        if (planDecision) {
          decision = <>{banner}<ContractDecision project={project} cardId={cardId} info={steps} blocked={unconfirmed} onSubmit={submitted} onDone={decided} onFailed={refused} onModeChanged={reloadSteps} /></>;
        } else if (stepDecision) {
          stepShown = true;
          decision = (
            <>
              {banner}
              <StepDecision key={stepNow!.id} project={project} cardId={cardId} step={stepNow!} attempt={attemptNow!}
                heading={stepHeading(steps.steps, stepNow!, attemptNow!)} blocked={unconfirmed}
                onSubmit={submitted} onDone={decided} onFailed={refused} />
            </>
          );
        } else {
          decision = (
            <section className="decide" aria-label="Decision">
              <p className="ask">{ask}</p>
              <p className="quiet">Nothing is waiting for your decision on this card right now.</p>
            </section>
          );
        }
      }
    } else if (ask) {
      generic = true;
      // The note stays on screen; only sending waits for a confirmed read.
      if (unconfirmed) decision = <UnconfirmedBanner onRetry={retry} />;
    }
  }
  const showDecide = generic;
  const dependencyNote = <DependencyNote project={project} columns={columns} blockers={detail.blockedBy} gate={detail.dependencyGate} />;

  // An answer is required only for the "send it back to the agent" action, not for manual moves.
  const move = async (to: string, needsAnswer = false) => {
    if (needsAnswer && !note.trim()) {
      setActionErr("Write your answer first.");
      return;
    }
    setBusy(true);
    setActionErr("");
    submitted();
    try {
      // The note and the move are one request: either both happen or neither, and it is refused
      // if the card left the column the owner was looking at.
      const posted = note.trim().length > 0;
      await api.decide(project, cardId, card.column, to, note.trim(), card.waitingSince);
      clearNote();
      decided(receiptFor(to, posted));
    } catch (x) {
      setActionErr((x as Error).message);
      refused((x as Error).message); // a refusal means the card changed: show what it is waiting on now
    } finally {
      setBusy(false);
    }
  };

  // Manual "Move to…" only moves; it never posts the decision note.
  const manualMove = async (to: string) => {
    setBusy(true);
    setActionErr("");
    submitted();
    try {
      await api.move(project, cardId, to);
      decided(receiptFor(to, false));
    } catch (x) {
      setActionErr((x as Error).message);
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
        <h1 ref={headingRef} tabIndex={-1}>
          <span className="ref">#{card.id}</span> {card.title}
        </h1>
        <p className="where">{whereLine(card)}</p>
      </header>

      {card.working && (
        <p className="working-note">
          {card.working.by} has been working on this since <time dateTime={card.working.since}>{clock(card.working.since)}</time>.
          If that worker stops, it runs again after <time dateTime={card.working.until}>{clock(card.working.until)}</time>.
        </p>
      )}

      {loadErr && <p className="banner error" role="alert">Can't refresh: {loadErr}. Showing the last loaded version.</p>}

      {actionErr && !showDecide && <p className="error" role="alert">{actionErr}</p>}
      {refusal && !(showDecide && actionErr === refusal) && (
        <p className="banner error refusal" aria-live="polite">
          {refusal} <button className="link" onClick={() => setRefusal("")}>Dismiss</button>
        </p>
      )}

      {receipt && (
        <div className="receipt">
          <p role="status">{receipt}</p>
          <p className="receipt-next">
            {/* One node whose text and target follow the live queue, so focus on it survives a poll. */}
            <a ref={nextRef} key="primary" className="next-link" href={next ? `#/p/${project}/c/${next.id}` : `#/p/${project}`}>
              {next ? `Review next: #${next.id} ${next.title}` : "Back to inbox"}
            </a>
            {!next && <span className="receipt-empty"> Nothing else needs you right now.</span>}
            {next && <a key="secondary" className="inbox-link" href={`#/p/${project}`}>Back to inbox</a>}
            <button className="link" onClick={() => { setReceipt(""); headingRef.current?.focus(); }}>Dismiss</button>
          </p>
        </div>
      )}

      {done && <p className="outcome">{done}</p>}

      {/* One note, directly above whichever decision is shown, or under the header when there is none. */}
      {!decision && !showDecide && dependencyNote}

      <Sections project={project} cardId={cardId} sections={detail.sections ?? []} column={card.column}
        working={!!card.working} user={user} reload={async () => { await load(); }} />

      {(decision || showDecide) && dependencyNote}

      {decision}

      {showDecide && (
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
            <textarea value={note} onChange={(e) => setNote(e.target.value)} rows={answering ? 3 : 2} />
          </label>
          {actionErr && <p className="error" role="alert">{actionErr}</p>}
          <div className="actions">
            {actionsFor(card, columns).map((a) => (
              <button key={a.to} className={a.primary ? "primary" : ""} disabled={busy || unconfirmed} onClick={() => move(a.to, answering && a.primary)}>
                {answering && a.primary ? "Send answer" : a.label}
              </button>
            ))}
          </div>
        </section>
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
        <StepTimeline project={project} cardId={cardId} info={steps} onChanged={reloadSteps} working={!!card.working}
          decidingStepId={stepShown ? stepNow!.id : undefined} />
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
          : <MoveTo columns={columns} current={card.column} disabled={busy} onMove={manualMove} />}
      </details>
    </article>
  );
}

/** What is available on a prerequisite, in the owner's terms ("needs you: Approve and merge?"). */
function availability(b: Blocker, columns: Column[]): string {
  const card: CardSummary = {
    id: b.id, title: b.title ?? "", column: b.column ?? "", labels: [], assignees: [], fields: {}, parentId: null,
    working: b.working, type: b.type, priority: null, estimate: null,
  };
  switch (laneOf(card, columns)) {
    case "you": return `needs you: ${askFor(card, columns)}`;
    case "agents": return "an agent is working on it";
    case "queued": return "waiting for an agent";
    case "backlog": return "not started";
    default: return "waiting";
  }
}

/**
 * Prerequisites that aren't done, once. With the worker enforcing the policy it is a BLOCKER (agents won't run the card);
 * otherwise only a note, because the worker does not wait for them on this board. Satisfied ones are not shown.
 */
function DependencyNote({ project, columns, blockers, gate }: { project: string; columns: Column[]; blockers: Blocker[]; gate: DependencyGate }) {
  const open = blockers.filter((b) => !b.satisfied);
  if (open.length === 0) return null;
  return (
    <section className={`callout dependency-note ${gate.enforced ? "blocker" : "notice"}`} aria-label="Prerequisites">
      {gate.enforced
        ? <p><strong>BLOCKER</strong> Agents won't run {gate.holdsAt.join(" or ")} until these are done.</p>
        : <p><strong>Depends on</strong></p>}
      <ul>
        {open.map((b) => (
          <li key={b.id}>
            <a href={`#/p/${project}/c/${b.id}`}>#{b.id} {b.title}</a> is in {b.column}: {availability(b, columns)}
          </li>
        ))}
      </ul>
      {!gate.enforced && <p>Agents don't wait for these prerequisites on this board.</p>}
    </section>
  );
}

/** A decision whose data isn't there yet: loading, or the first load failed. Never a guessed form. */
function Unresolved({ res, onRetry }: { res: Res<unknown>; onRetry: () => void }) {
  return (
    <section className="decide" aria-label="Decision" aria-busy={res.status === "loading"}>
      {res.status === "failed"
        ? (
          <p className="error" role="alert">
            Couldn't load this decision: {res.error} <button onClick={onRetry}>Try again</button>
          </p>
        )
        : <p className="quiet">Loading this decision…</p>}
    </section>
  );
}

/** The questions read failed after "no open questions": the form stays, but sending waits until the read works. */
function UnconfirmedBanner({ onRetry }: { onRetry: () => void }) {
  return (
    <p className="banner error refresh-failed unconfirmed" role="alert">
      Couldn't check for open questions. Your note is kept, but you can't send it until this refreshes. <button onClick={onRetry}>Try again</button>
    </p>
  );
}

/** The decision on screen is the last one loaded; what the owner typed is kept. */
function RefreshBanner({ what, onRetry }: { what: "answers" | "note"; onRetry: () => void }) {
  return (
    <p className="banner error refresh-failed" role="alert">
      Couldn't refresh. Your {what === "answers" ? "answers are" : "note is"} kept. <button onClick={onRetry}>Try again</button>
    </p>
  );
}

const clock = (iso: string) => new Date(iso).toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });

function History({ chunks, collapsed }: { chunks: Chunk[]; collapsed: boolean }) {
  const list = chunks.length === 0
    ? <p className="empty">No history yet. Entries appear here as agents and people work on the card.</p>
    : <ol className="history">{chunks.map((c, i) => <HistoryItem key={i} chunk={c} />)}</ol>;
  return collapsed ? (
    <details className="history-wrap">
      <summary>What happened ({chunks.length} {chunks.length === 1 ? "entry" : "entries"})</summary>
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
