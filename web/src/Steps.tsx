import { useEffect, useState, type ReactNode } from "react";
import { api, type Attempt, type Callout, type Evidence, type Step, type StepsInfo } from "./api";
import { useNoteDraft } from "./drafts";

// Phase 2 step views: the plan (contract) decision, the step decision, and the step timeline.
// Agent text is untrusted: everything renders as plain text; evidence files come from the
// artifact endpoint, which serves only images/videos inline and everything else as text/plain.

const statusText: Record<string, string> = {
  queued: "Not started",
  running: "Agent working",
  verifying: "Checking",
  presented: "Needs you",
  accepted: "Accepted",
  failed: "Failed",
};

/** "Step 2 of 5", or "All 5 steps accepted". */
export function planPosition(steps: Step[]): string {
  if (steps.length === 0) return "";
  const i = steps.findIndex((s) => s.status !== "accepted");
  return i < 0 ? `All ${steps.length} steps accepted` : `Step ${i + 1} of ${steps.length}`;
}

export const currentStep = (steps: Step[]) => steps.find((s) => s.status !== "accepted") ?? null;
export const lastAttempt = (step: Step | null) => step?.attempts.at(-1) ?? null;

// ── plan (contract) decision ─────────────────────────────────────────

export function ContractDecision({ project, cardId, info, onSubmit, onDone, onFailed }: {
  project: string; cardId: string; info: StepsInfo; onSubmit: () => void; onDone: (receipt: string) => void;
  /** The server refused or failed: re-read, so what is on screen is the current decision. */
  onFailed: (message: string) => void;
}) {
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, "plan");
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState("");
  const flagged = info.steps.filter((s) => s.needsOwner).length;

  const act = async (approve: boolean) => {
    if (!approve && !note.trim()) {
      setErr("Say what to change first.");
      return;
    }
    setBusy(true);
    setErr("");
    onSubmit();
    try {
      if (approve) await api.approveContract(project, cardId, info.steps.map((s) => s.id));
      else await api.rejectContract(project, cardId, note.trim());
      clearNote();
      onDone(approve
        ? "Plan approved. The agent starts step 1; you'll see each step as it finishes."
        : "Sent back. The agent will rewrite the plan using your note.");
    } catch (x) {
      setErr((x as Error).message);
      onFailed((x as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="decide" aria-label="Decision">
      <p className="ask">Approve this plan?</p>
      <p className="plan-sum">
        {info.steps.length} {info.steps.length === 1 ? "step" : "steps"}, one commit each.{" "}
        {flagged === 0
          ? "No step waits for you; each is accepted when its check passes."
          : `${flagged} ${flagged === 1 ? "step waits" : "steps wait"} for you; the rest are accepted when their check passes.`}
      </p>
      <ol className="plan">
        {info.steps.map((s) => (
          <li key={s.id}>
            <p className="plan-title">
              {s.title} {s.needsOwner && <span className="tag tag-you">You check this</span>}
            </p>
            <ul className="criteria">
              {s.doneCriteria.map((c, i) => <li key={i}>{c}</li>)}
            </ul>
            <p className="plan-meta">{s.checkCommand ? <>Check: <code>{s.checkCommand}</code></> : "No automatic check"}</p>
            {s.proof && <p className="plan-meta">Proof: {s.proof}</p>}
          </li>
        ))}
      </ol>
      <label className="note">
        What to change (needed to send it back)
        <textarea value={note} onChange={(e) => setNote(e.target.value)} rows={2} />
      </label>
      {err && <p className="error" role="alert">{err}</p>}
      <div className="actions">
        <button className="primary" disabled={busy} onClick={() => act(true)}>Approve plan</button>
        <button disabled={busy} onClick={() => act(false)}>Send back with changes</button>
      </div>
    </section>
  );
}

// ── step decision ────────────────────────────────────────────────────

export function StepDecision({ project, cardId, step, attempt, onSubmit, onDone, onFailed }: {
  project: string; cardId: string; step: Step; attempt: Attempt; onSubmit: () => void; onDone: (receipt: string) => void;
  onFailed: (message: string) => void;
}) {
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, `step-${step.id}`);
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState("");
  const failed = attempt.status === "failed";

  const act = async (accept: boolean) => {
    if (!accept && !note.trim()) {
      setErr(failed ? "Tell the agent what to do differently." : "Say what to change first.");
      return;
    }
    setBusy(true);
    setErr("");
    onSubmit();
    try {
      if (accept) await api.acceptAttempt(project, attempt.id);
      else await api.rejectAttempt(project, attempt.id, note.trim());
      clearNote();
      onDone(accept
        ? `Step ${step.label} accepted. The agent moves on to the next step.`
        : `Sent back. The agent redoes step ${step.label} from the same starting point, with your note.`);
    } catch (x) {
      setErr((x as Error).message);
      onFailed((x as Error).message);
    } finally {
      setBusy(false);
    }
  };

  return (
    <section className="decide" aria-label="Decision">
      {attempt.verdict && <p className="verdict">{attempt.verdict}</p>}
      <p className="ask">
        {failed ? `Step ${step.label} stopped. What should the agent do?` : `Accept step ${step.label}: ${step.title}?`}
      </p>
      <p className="check-line">
        <CheckBadge attempt={attempt} /> {attempt.filesChanged !== null && <ChangeSize attempt={attempt} />}
      </p>
      <Callouts callouts={attempt.callouts} />
      <Criteria project={project} step={step} attempt={attempt} />
      <EvidenceList project={project} evidence={attempt.evidence} />
      <label className="note">
        {failed ? "Your answer for the agent" : "What to change (needed to send it back)"}
        <textarea value={note} onChange={(e) => setNote(e.target.value)} rows={2} />
      </label>
      {err && <p className="error" role="alert">{err}</p>}
      <div className="actions">
        {!failed && <button className="primary" disabled={busy} onClick={() => act(true)}>Accept step {step.label}</button>}
        <button className={failed ? "primary" : ""} disabled={busy} onClick={() => act(false)}>
          {failed ? "Retry with this answer" : "Send back with changes"}
        </button>
      </div>
    </section>
  );
}

// ── timeline ─────────────────────────────────────────────────────────

export function StepTimeline({ project, cardId, info, onChanged, decidingStepId, working }: {
  project: string; cardId: string; info: StepsInfo; onChanged: () => void; decidingStepId?: number;
  /** The card has a live worker claim. A running step without one means the worker stopped. */
  working: boolean;
}) {
  const current = currentStep(info.steps);
  const [err, setErr] = useState("");
  // Shown immediately; reverted if the server refuses.
  const [mode, setModeShown] = useState(info.approvalMode);
  useEffect(() => setModeShown(info.approvalMode), [info.approvalMode]);
  const setMode = async (next: StepsInfo["approvalMode"]) => {
    const prev = mode;
    setModeShown(next);
    try {
      setErr("");
      await api.setApprovalMode(project, cardId, next);
      onChanged();
    } catch (x) {
      setModeShown(prev);
      setErr(`Could not change when you check steps: ${(x as Error).message}`);
    }
  };

  return (
    <section aria-labelledby="steps-h">
      <div className="steps-head">
        <h2 id="steps-h">Plan: {planPosition(info.steps)}</h2>
        <fieldset className="mode">
          <legend className="visually-hidden">When do you check steps?</legend>
          <label>
            <input type="radio" name="mode" checked={mode === "checkpoints"} onChange={() => setMode("checkpoints")} />
            Only flagged steps
          </label>
          <label>
            <input type="radio" name="mode" checked={mode === "every_step"} onChange={() => setMode("every_step")} />
            Every step
          </label>
        </fieldset>
      </div>
      {err && <p className="error" role="alert">{err}</p>}
      <ol className="steps">
        {info.steps.map((s) => (
          <StepRow key={s.id} project={project} step={s} open={s.id === current?.id} shownAbove={s.id === decidingStepId} working={working} />
        ))}
      </ol>
    </section>
  );
}

function StepRow({ project, step, open, shownAbove, working }: {
  project: string; step: Step; open: boolean; shownAbove: boolean; working: boolean;
}) {
  const a = lastAttempt(step);
  const stopped = (step.status === "running" || step.status === "verifying") && !working;
  const status = stopped ? "Stopped; will retry"
    : step.status === "accepted" && a?.autoAccepted ? "Accepted automatically" : statusText[step.status] ?? step.status;
  return (
    <li className={`step step-${step.status}`}>
      <details open={open}>
        <summary>
          <span className="step-label">{step.label}</span>
          <span className="step-title">
            {step.title}
            {step.kind === "fix" && <span className="step-origin">Fix from code review{step.reworkRound ? `, round ${step.reworkRound}` : ""}</span>}
          </span>
          <span className={`chip chip-${stopped ? "stopped" : step.status}`}>{status}</span>
          {a && a.checkStatus && a.checkStatus !== "none" && <CheckBadge attempt={a} />}
        </summary>
        <div className="step-body">
          {shownAbove && <p className="quiet">Details are in the decision above.</p>}
          {!shownAbove && a?.verdict && <p className="step-verdict">{a.verdict}</p>}
          {!a && (
            <ul className="criteria">
              {step.doneCriteria.map((c, i) => <li key={i}>{c}</li>)}
            </ul>
          )}
          {a && !shownAbove && (
            <>
              <Callouts callouts={a.callouts} />
              <Criteria project={project} step={step} attempt={a} />
              <EvidenceList project={project} evidence={a.evidence} />
            </>
          )}
          {step.attempts.length > 1 && (
            <div className="attempts">
              <p className="attempts-title">Earlier attempts</p>
              <ol>
                {step.attempts.slice(0, -1).map((x) => (
                  <li key={x.id}>
                    Attempt {x.n}: {x.verdict ?? "(no result)"}
                    {x.rejectNote && <span className="reject-note"> Sent back: “{x.rejectNote}”</span>}
                  </li>
                ))}
              </ol>
            </div>
          )}
        </div>
      </details>
    </li>
  );
}

// ── shared pieces ────────────────────────────────────────────────────

function CheckBadge({ attempt }: { attempt: Attempt }) {
  const s = attempt.checkStatus ?? "none";
  const text = { pass: "Check passed", fail: "Check failed", error: "Check could not run", none: "No automatic check" }[s];
  return <span className={`check check-${s}`}>{text}</span>;
}

function ChangeSize({ attempt }: { attempt: Attempt }) {
  return (
    <span className="change-size">
      {attempt.filesChanged} {attempt.filesChanged === 1 ? "file" : "files"}, +{attempt.linesAdded ?? 0} −{attempt.linesRemoved ?? 0}
    </span>
  );
}

const calloutOrder = { BLOCKER: 0, CAUTION: 1, NOTE: 2 } as const;

function Callouts({ callouts }: { callouts: Callout[] }) {
  if (callouts.length === 0) return null;
  const sorted = [...callouts].sort((a, b) => calloutOrder[a.level] - calloutOrder[b.level]);
  return (
    <ul className="callouts">
      {sorted.map((c, i) => (
        <li key={i} className={`callout callout-${c.level.toLowerCase()}`}>
          <strong>{c.level}</strong> {c.text}
        </li>
      ))}
    </ul>
  );
}

/** Done criteria, each with the numbers of the evidence that supports it. */
function Criteria({ step, attempt }: { project: string; step: Step; attempt: Attempt }) {
  return (
    <ul className="criteria">
      {step.doneCriteria.map((c, i) => {
        const refs = attempt.evidence.filter((e) => e.criterionIndex === i);
        return (
          <li key={i}>
            {c}
            {refs.length > 0
              ? <span className="refs"> Evidence {refs.map((e) => (
                  <button key={e.id} type="button" className="link ev-ref" aria-label={`Show evidence ${e.seq}`} onClick={() => showEvidence(e.id)}>
                    {e.seq}
                  </button>
                )).reduce<ReactNode[]>((acc, x, j) => j ? [...acc, ", ", x] : [x], [])}</span>
              : <span className="refs none"> No evidence linked</span>}
          </li>
        );
      })}
    </ul>
  );
}

// Not an <a href="#…">: the app routes on the URL hash, so an anchor would navigate away.
function showEvidence(id: number) {
  const el = document.getElementById(`ev-${id}`);
  if (!el) return;
  el.scrollIntoView({ behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth", block: "center" });
  el.focus({ preventScroll: true });
}

export function EvidenceList({ project, evidence }: { project: string; evidence: Evidence[] }) {
  if (evidence.length === 0) return <p className="quiet">No evidence attached.</p>;
  return (
    <ol className="evidence-list">
      {evidence.map((e) => (
        <li key={e.id} id={`ev-${e.id}`} tabIndex={-1}>
          <EvidenceItem project={project} e={e} />
        </li>
      ))}
    </ol>
  );
}

function EvidenceItem({ project, e }: { project: string; e: Evidence }) {
  const url = api.artifactUrl(project, e.sha256);
  const label = <span className="ev-caption"><span className="ev-n">{e.seq}</span> {e.caption}</span>;
  if (e.kind === "image") {
    return (
      <figure>
        <a href={url} target="_blank" rel="noreferrer"><img src={url} alt={e.caption} loading="lazy" /></a>
        <figcaption>{label}</figcaption>
      </figure>
    );
  }
  if (e.kind === "video") {
    return (
      <figure>
        <video src={url} controls preload="metadata" />
        <figcaption>{label}</figcaption>
      </figure>
    );
  }
  return <TextEvidence url={url} label={label} />;
}

/** Diffs, logs and notes: fetched when opened, shown as plain text. */
function TextEvidence({ url, label }: { url: string; label: ReactNode }) {
  const [text, setText] = useState<string | null>(null);
  return (
    <details
      className="ev-text"
      onToggle={(ev) => {
        if ((ev.target as HTMLDetailsElement).open && text === null)
          fetch(url, { credentials: "same-origin" }).then((r) => r.text()).then(setText).catch(() => setText("(could not load)"));
      }}
    >
      <summary>{label}</summary>
      <pre className="agent-text">{text ?? "Loading…"}</pre>
    </details>
  );
}
