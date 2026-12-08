import { useEffect, useId, useRef, useState, type ReactNode } from "react";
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
  return i < 0 ? (steps.length === 1 ? "1 step accepted" : `All ${steps.length} steps accepted`) : `Step ${i + 1} of ${steps.length}`;
}

/** "Step 2 of 3 · Attempt 2", or "Fix F-1 (code review round 1) · Attempt 1" for a fix step. */
export function stepHeading(steps: Step[], step: Step, attempt: Attempt): string {
  const where = step.kind === "fix"
    ? `Fix ${step.label}${step.reworkRound ? ` (code review round ${step.reworkRound})` : ""}`
    : `Step ${steps.findIndex((s) => s.id === step.id) + 1} of ${steps.length}`;
  return `${where} · Attempt ${attempt.n}`;
}

export const currentStep = (steps: Step[]) => steps.find((s) => s.status !== "accepted") ?? null;
export const lastAttempt = (step: Step | null) => step?.attempts.at(-1) ?? null;

export type StopReason = "marked" | "no-check" | "every";
/** `reasons[i]` = why step i stops for the owner, or null if it is accepted when its check passes. */
export type PlanStops = { total: number; stops: number; marked: number; noCheck: number; reasons: (StopReason | null)[] };

/**
 * How many steps will stop for the owner. Mirrors the worker (StepLoopRunner): a step is accepted automatically
 * only in checkpoints mode, when it is not marked for the owner and its check passes; a step with no check
 * never passes one. A whitespace-only check counts as none; a marked step with no check counts once, as marked.
 * (A failed check or a BLOCKER stops any step too, but that is only known after it runs.)
 */
export function planStops(steps: Pick<Step, "needsOwner" | "checkCommand">[], mode: StepsInfo["approvalMode"]): PlanStops {
  const reasons = steps.map<StopReason | null>((s) =>
    mode === "every_step" ? "every" : s.needsOwner ? "marked" : !s.checkCommand?.trim() ? "no-check" : null);
  return {
    total: steps.length,
    stops: reasons.filter((r) => r !== null).length,
    marked: reasons.filter((r) => r === "marked").length,
    noCheck: reasons.filter((r) => r === "no-check").length,
    reasons,
  };
}

function stopSummary(p: PlanStops, mode: StepsInfo["approvalMode"]): string {
  if (mode === "every_step") return p.total === 1 ? "You review the one step." : `You review all ${p.total} steps, one at a time.`;
  if (p.stops === 0) {
    return "No planned stops: each step is accepted when the server check passes. A failed check or a BLOCKER still stops for you.";
  }
  const parts = [p.marked > 0 && `${p.marked} marked by the plan`, p.noCheck > 0 && `${p.noCheck} with no automatic check`].filter(Boolean);
  return `You review ${p.stops} of ${p.total} ${p.total === 1 ? "step" : "steps"}: ${parts.join(", ")}. `
    + "The rest are accepted when the server check passes. A failed check or a BLOCKER also stops for you.";
}

const stopTag: Record<StopReason, string> = {
  marked: "Stops for you: marked",
  "no-check": "Stops for you: no automatic check",
  every: "Stops for you: every step",
};

/** The approval mode, shown at once and reverted (with an alert) if the server refuses. */
function useApprovalMode(project: string, cardId: string, saved: StepsInfo["approvalMode"], onChanged: () => void) {
  const [mode, setShown] = useState(saved);
  const [err, setErr] = useState("");
  useEffect(() => setShown(saved), [saved]);
  const setMode = async (next: StepsInfo["approvalMode"]) => {
    const prev = mode;
    setShown(next);
    try {
      setErr("");
      await api.setApprovalMode(project, cardId, next);
      onChanged();
    } catch (x) {
      setShown(prev);
      setErr(`Could not change when you check steps: ${(x as Error).message}`);
    }
  };
  return { mode, setMode, err };
}

function ApprovalModeControl({ mode, setMode, visibleLegend }: {
  mode: StepsInfo["approvalMode"]; setMode: (m: StepsInfo["approvalMode"]) => void; visibleLegend: boolean;
}) {
  const name = useId();
  return (
    <fieldset className="mode">
      <legend className={visibleLegend ? undefined : "visually-hidden"}>When do you check steps?</legend>
      <label>
        <input type="radio" name={name} checked={mode === "checkpoints"} onChange={() => setMode("checkpoints")} />
        Only planned stops
      </label>
      <label>
        <input type="radio" name={name} checked={mode === "every_step"} onChange={() => setMode("every_step")} />
        Every step
      </label>
    </fieldset>
  );
}

// ── plan (contract) decision ─────────────────────────────────────────

export function ContractDecision({ project, cardId, info, blocked = false, onSubmit, onDone, onFailed, onModeChanged }: {
  project: string; cardId: string; info: StepsInfo; onSubmit: () => void; onDone: (receipt: string) => void;
  /** Sending waits (open questions couldn't be checked); what is typed stays. */
  blocked?: boolean;
  /** The server refused or failed: re-read, so what is on screen is the current decision. */
  onFailed: (message: string) => void;
  onModeChanged: () => void;
}) {
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, "plan");
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState("");
  const { mode, setMode, err: modeErr } = useApprovalMode(project, cardId, info.approvalMode, onModeChanged);
  const stops = planStops(info.steps, mode);
  const reveal = useReveal(note.trim() !== "");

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
      <ApprovalModeControl mode={mode} setMode={setMode} visibleLegend />
      {modeErr && <p className="error" role="alert">{modeErr}</p>}
      <p className="plan-sum">
        {info.steps.length} {info.steps.length === 1 ? "step" : "steps"}, one commit each.{" "}
        <span className="stop-count">{stopSummary(stops, mode)}</span>{" "}
        Code review may add fix steps.
      </p>
      <ol className="plan">
        {info.steps.map((s, i) => (
          <li key={s.id}>
            <p className="plan-title">
              {s.title} {stops.reasons[i] && <span className="tag tag-you">{stopTag[stops.reasons[i]!]}</span>}
            </p>
            <ul className="criteria">
              {s.doneCriteria.map((c, i) => <li key={i}>{c}</li>)}
            </ul>
            <p className="plan-meta">{s.checkCommand ? <>Check: <code>{s.checkCommand}</code></> : "No automatic check"}</p>
            {s.proof && <p className="plan-meta">Proof: {s.proof}</p>}
          </li>
        ))}
      </ol>
      {reveal.open && (
        <label className="note">
          What to change (needed to send it back)
          <textarea ref={reveal.textRef} value={note} onChange={(e) => setNote(e.target.value)} rows={2} />
        </label>
      )}
      {err && <p className="error" role="alert">{err}</p>}
      <div className="actions">
        <button className="primary" disabled={busy || blocked} onClick={() => act(true)}>Approve plan</button>
        <RequestChangesButtons reveal={reveal} busy={busy || blocked} onSend={() => act(false)} />
      </div>
    </section>
  );
}

/** "Request changes" reveals the note box (focused); the text is kept if the owner cancels and comes back. */
function useReveal(startOpen: boolean) {
  const [open, setOpen] = useState(startOpen);
  const textRef = useRef<HTMLTextAreaElement>(null);
  const requestRef = useRef<HTMLButtonElement>(null);
  const focusNext = useRef<"text" | "request" | null>(null);
  useEffect(() => {
    if (focusNext.current === "text") textRef.current?.focus();
    else if (focusNext.current === "request") requestRef.current?.focus();
    focusNext.current = null;
  }, [open]);
  return {
    open, textRef, requestRef,
    show: () => { focusNext.current = "text"; setOpen(true); },
    hide: () => { focusNext.current = "request"; setOpen(false); },
  };
}

function RequestChangesButtons({ reveal, busy, onSend }: { reveal: ReturnType<typeof useReveal>; busy: boolean; onSend: () => void }) {
  return reveal.open
    ? (
      <>
        <button disabled={busy} onClick={onSend}>Send back with changes</button>
        <button type="button" disabled={busy} onClick={reveal.hide}>Cancel</button>
      </>
    )
    : <button ref={reveal.requestRef} type="button" disabled={busy} onClick={reveal.show}>Request changes</button>;
}

// ── step decision ────────────────────────────────────────────────────

export function StepDecision({ project, cardId, step, attempt, heading, blocked = false, onSubmit, onDone, onFailed }: {
  project: string; cardId: string; step: Step; attempt: Attempt; heading: string; onSubmit: () => void; onDone: (receipt: string) => void;
  /** Sending waits (open questions couldn't be checked); what is typed stays. */
  blocked?: boolean;
  onFailed: (message: string) => void;
}) {
  const previous = step.attempts.find((a) => a.n === attempt.n - 1) ?? null;
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, `step-${step.id}`);
  const [busy, setBusy] = useState(false);
  const [err, setErr] = useState("");
  const failed = attempt.status === "failed";
  const reveal = useReveal(note.trim() !== "");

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
      <p className="step-pos">{heading}</p>
      {attempt.ownerNote && <OwnerAsk text={attempt.ownerNote} />}
      {attempt.verdict && <p className="verdict">{attempt.verdict}</p>}
      <p className="ask">
        {failed ? `Step ${step.label} stopped. What should the agent do?` : `Accept step ${step.label}: ${step.title}?`}
      </p>
      <p className="check-line">
        <CheckBadge attempt={attempt} withExit /> {attempt.filesChanged !== null && <ChangeSize attempt={attempt} />}
      </p>
      <ServerCheck attempt={attempt} />
      <Callouts callouts={attempt.callouts} />
      <Criteria step={step} attempt={attempt} />
      <EvidenceList project={project} evidence={attempt.evidence} idPrefix="ev-s" labelled backToCriterion />
      {previous && (
        <LazyDisclosure className="compare" summary={`Compare with previous attempt (${previous.n})`}>
          <AttemptProof project={project} attempt={previous} idPrefix="ev-s-cmp" />
        </LazyDisclosure>
      )}
      {/* A failed attempt can only be answered, so its box is always there; otherwise it opens on "Request changes". */}
      {(failed || reveal.open) && (
        <label className="note">
          {failed ? "Your answer for the agent" : "What to change (needed to send it back)"}
          <textarea ref={reveal.textRef} value={note} onChange={(e) => setNote(e.target.value)} rows={2} />
        </label>
      )}
      {err && <p className="error" role="alert">{err}</p>}
      <div className="actions">
        {!failed && <button className="primary" disabled={busy || blocked} onClick={() => act(true)}>Accept step {step.label}</button>}
        {failed
          ? <button className="primary" disabled={busy || blocked} onClick={() => act(false)}>Retry with this answer</button>
          : <RequestChangesButtons reveal={reveal} busy={busy || blocked} onSend={() => act(false)} />}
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
  const { mode, setMode, err } = useApprovalMode(project, cardId, info.approvalMode, onChanged);

  return (
    <section aria-labelledby="steps-h">
      <div className="steps-head">
        <h2 id="steps-h">Plan: {planPosition(info.steps)}</h2>
        <ApprovalModeControl mode={mode} setMode={setMode} visibleLegend={false} />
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
          <span className="step-status">
            <span className={`chip chip-${stopped ? "stopped" : step.status}`}>{status}</span>
            {a && a.checkStatus && a.checkStatus !== "none" && <CheckBadge attempt={a} />}
          </span>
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
              <ServerCheck attempt={a} />
              <Callouts callouts={a.callouts} />
              <Criteria step={step} attempt={a} />
              <EvidenceList project={project} evidence={a.evidence} idPrefix="ev-s" labelled backToCriterion />
            </>
          )}
          {step.attempts.length > 1 && (
            <div className="attempts">
              <p className="attempts-title">Earlier attempts</p>
              <ol>
                {step.attempts.slice(0, -1).map((x) => (
                  <li key={x.id}>
                    <LazyDisclosure
                      summary={<>Attempt {x.n}: {x.verdict ?? "(no result)"}
                        {x.rejectNote && <span className="reject-note"> Sent back: “{x.rejectNote}”</span>}</>}>
                      <AttemptProof project={project} attempt={x} idPrefix="ev-s-tl" lead={false} />
                    </LazyDisclosure>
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

function CheckBadge({ attempt, withExit = false }: { attempt: Attempt; withExit?: boolean }) {
  const s = attempt.checkStatus ?? "none";
  const text = { pass: "Check passed", fail: "Check failed", error: "Check could not run", none: "No automatic check" }[s];
  const exit = withExit && s !== "none" && attempt.checkExitCode !== null ? ` · exit ${attempt.checkExitCode}` : "";
  return <span className={`check check-${s}`}>{text}{exit}</span>;
}

/** The server's own check output, read from the database column (never from an evidence caption), as plain text. */
function ServerCheck({ attempt }: { attempt: Attempt }) {
  if (!attempt.checkOutput?.trim()) return null;
  return (
    <details className="server-check">
      <summary>Server check output <span className="src src-server">From the server</span></summary>
      <pre className="agent-text">{attempt.checkOutput}</pre>
    </details>
  );
}

/** The owner's own change request that started this attempt; long ones collapse after 6 lines. Plain text. */
function OwnerAsk({ text }: { text: string }) {
  const lines = text.split("\n");
  const rest = lines.slice(6).join("\n");
  return (
    <div className="you-asked">
      <p className="you-asked-title">You asked:</p>
      <pre className="agent-text">{lines.slice(0, 6).join("\n")}</pre>
      {rest.trim() && (
        <details>
          <summary>Show the rest of your request</summary>
          <pre className="agent-text">{rest}</pre>
        </details>
      )}
    </div>
  );
}

/** Content is built only once opened, so evidence images of a past attempt are not fetched until then. */
function LazyDisclosure({ summary, className, children }: { summary: ReactNode; className?: string; children: ReactNode }) {
  const [open, setOpen] = useState(false);
  return (
    <details className={className} onToggle={(e) => setOpen((e.target as HTMLDetailsElement).open)}>
      <summary>{summary}</summary>
      {open && children}
    </details>
  );
}

/** What one earlier attempt showed: what the agent said, how the check went, and its evidence. */
function AttemptProof({ project, attempt, idPrefix, lead = true }: { project: string; attempt: Attempt; idPrefix: string; lead?: boolean }) {
  return (
    <div className="attempt-proof">
      {lead && attempt.verdict && <p className="step-verdict">{attempt.verdict}</p>}
      {lead && attempt.rejectNote && <p className="reject-note">Sent back: “{attempt.rejectNote}”</p>}
      <p className="check-line"><CheckBadge attempt={attempt} withExit /></p>
      <ServerCheck attempt={attempt} />
      <EvidenceList project={project} evidence={attempt.evidence} idPrefix={idPrefix} labelled />
    </div>
  );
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
function Criteria({ step, attempt }: { step: Step; attempt: Attempt }) {
  return (
    <ul className="criteria">
      {step.doneCriteria.map((c, i) => {
        // A log that only repeats the server check output is not listed, so it is not linked either.
        const refs = attempt.evidence.filter((e) => e.criterionIndex === i && !e.duplicatesCheckOutput);
        return (
          <li key={i}>
            {c}
            {refs.length > 0
              ? <span className="refs"> Evidence {refs.map((e) => (
                  <button key={e.id} id={`ref-${e.id}`} type="button" className="link ev-ref" aria-label={`Show evidence ${e.seq}`} onClick={() => showEvidence(`ev-s-${e.id}`)}>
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
function showEvidence(elementId: string) {
  const el = document.getElementById(elementId);
  if (!el) return;
  el.scrollIntoView({ behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth", block: "center" });
  el.focus({ preventScroll: true });
}

function backToCriterion(evidenceId: number) {
  const el = document.getElementById(`ref-${evidenceId}`);
  if (!el) return;
  el.scrollIntoView({ behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth", block: "center" });
  el.focus({ preventScroll: true });
}

/**
 * `idPrefix` keeps element ids unique where the same attempt's evidence can appear twice on a page
 * (ev-s = the decision, ev-s-cmp = Compare, ev-s-tl = timeline, ev-q = a question). `labelled` shows where each item
 * came from: the server (a diff) or the agent. Logs that only repeat the server check output are left out.
 */
export function EvidenceList({ project, evidence, idPrefix, labelled = false, backToCriterion: backable = false }: {
  project: string; evidence: Evidence[]; idPrefix: string; labelled?: boolean; backToCriterion?: boolean;
}) {
  const shown = evidence.filter((e) => !e.duplicatesCheckOutput);
  if (shown.length === 0) return <p className="quiet">No evidence attached.</p>;
  return (
    <ol className="evidence-list">
      {shown.map((e) => (
        <li key={e.id} id={`${idPrefix}-${e.id}`} tabIndex={-1}>
          {labelled && (
            <span className={`src src-${e.source === "server" ? "server" : "agent"}`}>
              {e.source === "server" ? "From the server" : "Attached by the agent"}
            </span>
          )}
          <EvidenceItem project={project} e={e} />
          {backable && e.criterionIndex !== null && (
            <button type="button" className="link back-to-criterion" onClick={() => backToCriterion(e.id)}>Back to criterion</button>
          )}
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
