import { useRef, useState } from "react";
import { api, type Answer, type Question } from "./api";
import "./questions.css";
import { BarButton, DecisionBar, scrollBehavior, useBarGate } from "./DecisionBar";
import { EvidenceList } from "./Evidence";
import type { Draft, QuestionDrafts } from "./drafts";

// Agent questions as decisions: what is being decided, the situation, the evidence, then a few
// options with pros, cons and what happens next. The owner can always type their own answer.
// All agent text renders as plain text.

export function QuestionsDecision({ project, cardId, questions, drafts, compact = false, locked = false, onSubmit, onDone, onFailed }: {
  project: string; cardId: string; questions: Question[]; drafts: QuestionDrafts;
  /** Phone Focus layout: the bar is pinned to the bottom of the screen. */
  compact?: boolean;
  /** A decision for this card is being sent (maybe from the other layout). */
  locked?: boolean;
  /** Called when a send starts: the page drops responses to requests made before it. false = another send holds the card; do nothing. */
  onSubmit: () => boolean; onDone: (receipt: string) => void; onFailed: (message: string) => void;
}) {
  const [sending, setBusy] = useState(false);
  const busy = sending || locked;
  const [err, setErr] = useState("");

  const draft = (q: Question): Draft => drafts.get(q);
  const update = (q: Question, d: Partial<Draft>) => drafts.set(q, d);
  const answered = (q: Question) => draft(q).selected.length > 0 || draft(q).text.trim().length > 0;
  const missing = questions.filter((q) => !answered(q));
  const gate = useBarGate(compact);
  // Every question block stays mounted; the jump row, Go to unanswered and an incomplete Send move focus to a block's fieldset.
  const blocks = useRef(new Map<number, HTMLFieldSetElement>());
  const jump = (q: Question) => {
    const el = blocks.current.get(q.id);
    if (!el) return;
    el.scrollIntoView({ block: "start", behavior: scrollBehavior() });
    el.focus({ preventScroll: true });
  };
  const label = (q: Question) => q.header ?? `Question ${q.seq}`;
  const many = questions.length > 1;
  const Ask = compact ? "h2" : "p";

  const send = async () => {
    if (missing.length > 0) {
      setErr(`Answer ${missing.map((q) => q.header ?? `question ${q.seq}`).join(", ")} first.`);
      jump(missing[0]);
      return;
    }
    if (!onSubmit()) return;
    setBusy(true);
    setErr("");
    try {
      const answers: Answer[] = questions.map((q) => ({
        questionId: q.id, selected: draft(q).selected, text: draft(q).text.trim() || null,
      }));
      const r = await api.answer(project, cardId, answers);
      drafts.clear(questions.map((q) => q.id));
      onDone(r.movedTo
        ? `Answers sent. The card moved to ${r.movedTo}; the agent reads your answers first.`
        : "Answers sent.");
    } catch (x) {
      setErr((x as Error).message);
      onFailed((x as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className={`decide questions${compact ? " focus-decide" : ""}`} aria-label="Decision">
      <Ask className="ask">
        {questions.length === 1 ? "The agent needs one answer to continue." : `The agent needs ${questions.length} answers to continue.`}
      </Ask>
      {many && (
        <>
          {/* Not a live region: it would chatter on every keystroke. */}
          <p className="q-progress">{questions.length} questions · {questions.length - missing.length} answered</p>
          <ul className="q-jump" aria-label="Jump to a question">
            {questions.map((q) => (
              <li key={q.id}>
                <button type="button" onClick={() => jump(q)}>
                  {label(q)}
                  {answered(q) && <><span aria-hidden="true"> ✓</span><span className="visually-hidden"> Answered</span></>}
                </button>
              </li>
            ))}
          </ul>
        </>
      )}
      {drafts.orphans.length > 0 && (
        <section className="callout notice" aria-label="Questions changed">
          <p><strong>The agent changed its questions.</strong> Your earlier notes are kept here as text. Copy anything you still need.</p>
          <ul className="orphans">
            {drafts.orphans.map((o) => (
              <li key={o.id}>
                <p className="orphan-q">{o.header ? `${o.header}: ` : ""}{o.question}</p>
                {o.chosen.length > 0 && <p>You chose: {o.chosen.join(", ")}</p>}
                {o.text && <p className="orphan-text">{o.text}</p>}
                <button type="button" className="link" onClick={() => drafts.dismiss(o.id)}>
                  Dismiss earlier notes{o.header ? ` for ${o.header}` : ""}
                </button>
              </li>
            ))}
          </ul>
        </section>
      )}
      {questions.map((q) => (
        <QuestionBlock key={q.id} project={project} q={q} d={draft(q)} frozen={busy} onChange={(d) => update(q, d)}
          fieldsetRef={(el) => { if (el) blocks.current.set(q.id, el); else blocks.current.delete(q.id); }} />
      ))}
      {err && <p className="error" role="alert">{err}</p>}
      <DecisionBar gate={gate} status={many ? `${questions.length - missing.length} of ${questions.length} answered` : undefined}>
        {many && missing.length > 0 && <BarButton busy={busy} onClick={() => jump(missing[0])}>Go to unanswered</BarButton>}
        <BarButton primary busy={busy} onClick={send}>
          {questions.length === 1 ? "Send answer" : "Send answers"}
        </BarButton>
      </DecisionBar>
    </section>
  );
}

function QuestionBlock({ project, q, d, frozen, onChange, fieldsetRef }: {
  project: string; q: Question; d: Draft; frozen: boolean; onChange: (d: Partial<Draft>) => void;
  fieldsetRef: (el: HTMLFieldSetElement | null) => void;
}) {
  const name = `q-${q.id}`;
  const toggle = (i: number) => {
    if (q.multiSelect) onChange({ selected: d.selected.includes(i) ? d.selected.filter((x) => x !== i) : [...d.selected, i] });
    else onChange({ selected: [i] });
  };
  const picked = d.selected.length > 0;

  return (
    // Frozen while the answers are being sent: what is typed now would not be in the request, and a success would erase it.
    <fieldset ref={fieldsetRef} tabIndex={-1} className="question" disabled={frozen}>
      <legend>
        {q.header && <span className="q-header">{q.header}</span>}
        <span className="q-text">{q.question}</span>
      </legend>
      {q.context && <p className="q-context">{q.context}</p>}
      {q.evidence.length > 0 && (
        <EvidenceList project={project} idPrefix="ev-q" provenance={q.header ? `Question: ${q.header}` : "Question"} evidence={q.evidence.map((e, i) => ({
          id: q.id * 100 + i, seq: i + 1, kind: e.kind, caption: e.caption, criterionIndex: null,
          sha256: e.sha256, contentType: e.contentType, bytes: e.bytes,
        }))} />
      )}
      {q.multiSelect && <p className="quiet">Pick any that apply.</p>}
      <div className="options">
        {q.options.map((o, i) => {
          const on = d.selected.includes(i);
          return (
            <label key={i} className={`option${on ? " on" : ""}${o.recommended ? " recommended" : ""}`}>
              <input type={q.multiSelect ? "checkbox" : "radio"} name={name} checked={on} onChange={() => toggle(i)} />
              <span className="opt-body">
                <span className="opt-head">
                  <span className="opt-label">{o.label}</span>
                  {o.recommended && <span className="tag tag-you">Recommended</span>}
                </span>
                {o.description && <span className="opt-desc">{o.description}</span>}
                {((o.pros?.length ?? 0) > 0 || (o.cons?.length ?? 0) > 0) && (
                  <span className="opt-pc">
                    {(o.pros?.length ?? 0) > 0 && (
                      <span className="pc pros"><span className="pc-title">Pros</span>
                        <ul>{o.pros!.map((x, j) => <li key={j}>{x}</li>)}</ul></span>
                    )}
                    {(o.cons?.length ?? 0) > 0 && (
                      <span className="pc cons"><span className="pc-title">Cons</span>
                        <ul>{o.cons!.map((x, j) => <li key={j}>{x}</li>)}</ul></span>
                    )}
                  </span>
                )}
                {o.ramifications && <span className="opt-then"><strong>Then:</strong> {o.ramifications}</span>}
              </span>
            </label>
          );
        })}
      </div>
      <label className="note own-answer">
        {q.options.length === 0 ? "Your answer" : picked ? "Add a note (optional)" : "Or type your own answer"}
        <textarea value={d.text} onChange={(e) => onChange({ text: e.target.value })} rows={2} />
      </label>
      {picked && !q.multiSelect && (
        <button type="button" className="link clear-choice" onClick={() => onChange({ selected: [] })}>Clear choice</button>
      )}
    </fieldset>
  );
}
