import { useState } from "react";
import { api, type Answer, type Question } from "./api";
import { EvidenceList } from "./Steps";

// Agent questions as decisions: what is being decided, the situation, the evidence, then a few
// options with pros, cons and what happens next. The owner can always type their own answer.
// All agent text renders as plain text.

type Draft = { selected: number[]; text: string };

export function QuestionsDecision({ project, cardId, questions, onDone }: {
  project: string; cardId: string; questions: Question[]; onDone: (receipt: string) => void;
}) {
  const [drafts, setDrafts] = useState<Record<number, Draft>>({});
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState("");

  const draft = (q: Question): Draft => drafts[q.id] ?? { selected: [], text: "" };
  const update = (q: Question, d: Partial<Draft>) => setDrafts((all) => ({ ...all, [q.id]: { ...draft(q), ...d } }));
  const answered = (q: Question) => draft(q).selected.length > 0 || draft(q).text.trim().length > 0;
  const missing = questions.filter((q) => !answered(q));

  const send = async () => {
    if (missing.length > 0) {
      setErr(`Answer ${missing.map((q) => q.header ?? `question ${q.seq}`).join(", ")} first.`);
      return;
    }
    setBusy(true);
    setErr("");
    try {
      const answers: Answer[] = questions.map((q) => ({
        questionId: q.id, selected: draft(q).selected, text: draft(q).text.trim() || null,
      }));
      const r = await api.answer(project, cardId, answers);
      onDone(r.movedTo
        ? `Answers sent. The card moved to ${r.movedTo}; the agent reads your answers first.`
        : "Answers sent.");
    } catch (x) {
      setErr((x as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="decide questions" aria-label="Decision">
      <p className="ask">
        {questions.length === 1 ? "The agent needs one answer to continue." : `The agent needs ${questions.length} answers to continue.`}
      </p>
      {questions.map((q) => (
        <QuestionBlock key={q.id} project={project} q={q} d={draft(q)} onChange={(d) => update(q, d)} />
      ))}
      {err && <p className="error" role="alert">{err}</p>}
      <div className="actions">
        <button className="primary" disabled={busy} onClick={send}>
          {questions.length === 1 ? "Send answer" : "Send answers"}
        </button>
        {questions.length > 1 && <span className="quiet">{questions.length - missing.length} of {questions.length} answered</span>}
      </div>
    </section>
  );
}

function QuestionBlock({ project, q, d, onChange }: {
  project: string; q: Question; d: Draft; onChange: (d: Partial<Draft>) => void;
}) {
  const name = `q-${q.id}`;
  const toggle = (i: number) => {
    if (q.multiSelect) onChange({ selected: d.selected.includes(i) ? d.selected.filter((x) => x !== i) : [...d.selected, i] });
    else onChange({ selected: [i] });
  };
  const picked = d.selected.length > 0;

  return (
    <fieldset className="question">
      <legend>
        {q.header && <span className="q-header">{q.header}</span>}
        <span className="q-text">{q.question}</span>
      </legend>
      {q.context && <p className="q-context">{q.context}</p>}
      {q.evidence.length > 0 && (
        <EvidenceList project={project} evidence={q.evidence.map((e, i) => ({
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
