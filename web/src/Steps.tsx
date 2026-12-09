import { useContext, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode } from "react";
import "./steps.css";
import { api, type Attempt, type Callout, type Step, type StepsInfo } from "./api";
import { BarButton, Composer, DecisionBar, RequestChangesButtons, useBarGate, useComposer } from "./DecisionBar";
import { earlierNote, useNoteDraft } from "./drafts";
import { EvidenceList, EvidenceOpener, EvidenceViewerContext, showEvidence } from "./Evidence";
import { ClampedText, EarlierNote, ProofSummary } from "./ProofParts";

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

export function ContractDecision({ project, cardId, info, blockReason, compact = false, locked = false, onSubmit, onDone, onFailed, onModeChanged }: {
  project: string; cardId: string; info: StepsInfo; onSubmit: () => boolean; onDone: (receipt: string) => void;
  /** A decision for this card is being sent (maybe from the other layout): nothing here can be sent until it ends. */
  locked?: boolean;
  /** Phone Focus layout: ask, proof summary, folded detail, then the bar. */
  compact?: boolean;
  /** Why sending waits (e.g. open questions couldn't be checked); what is typed stays. Unset = not blocked. */
  blockReason?: string;
  /** The server refused or failed: re-read, so what is on screen is the current decision. */
  onFailed: (message: string) => void;
  onModeChanged: () => void;
}) {
  // The note belongs to this plan proposal: a replaced plan starts empty; the earlier text is offered, not applied.
  const planKind = `plan-${info.steps.map((s) => s.id).join("-")}`;
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, planKind);
  const earlier = note.trim() ? null : earlierNote(project, cardId, "plan-", planKind);
  const [sending, setBusy] = useState(false);
  const busy = sending || locked;
  const [err, setErr] = useState("");
  const { mode, setMode, err: modeErr } = useApprovalMode(project, cardId, info.approvalMode, onModeChanged);
  const stops = planStops(info.steps, mode);
  const gate = useBarGate(compact);
  const composer = useComposer(note.trim() !== "", compact, gate.focusSummary);

  const act = async (approve: boolean) => {
    if (!approve && !note.trim()) {
      setErr("Say what to change first.");
      return;
    }
    if (!onSubmit()) return;
    setBusy(true);
    setErr("");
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

  if (compact) {
    const quote = `${info.steps.length} ${info.steps.length === 1 ? "step" : "steps"}. ${stopSummary(stops, mode)}`;
    return (
      <section className="decide focus-decide" aria-label="Decision">
        <h2 className="ask">Approve this plan?</h2>
        <ProofSummary gate={gate}>
          <p className="plan-sum">
            {info.steps.length} {info.steps.length === 1 ? "step" : "steps"}, one commit each.{" "}
            <span className="stop-count">{stopSummary(stops, mode)}</span>{" "}
            Code review may add fix steps.
          </p>
          <ApprovalModeControl mode={mode} setMode={setMode} visibleLegend />
          {modeErr && <p className="error" role="alert">{modeErr}</p>}
        </ProofSummary>
        <details className="focus-extra">
          <summary>Planned stops ({stops.stops})</summary>
          {stops.stops === 0
            ? <p className="quiet">No planned stops: each step is accepted when its check passes.</p>
            : (
              <ul className="plain-list">
                {info.steps.map((s, i) => stops.reasons[i] && (
                  <li key={s.id}><span className="step-label">{s.label}</span> {s.title} <span className="tag tag-you">{stopTag[stops.reasons[i]!]}</span></li>
                ))}
              </ul>
            )}
        </details>
        <details className="focus-extra">
          <summary>All {info.steps.length} step titles</summary>
          <ol className="plain-list">
            {info.steps.map((s) => <li key={s.id}>{s.title}</li>)}
          </ol>
        </details>
        <details className="focus-extra">
          <summary>Criteria, checks and proof</summary>
          <PlanSteps steps={info.steps} stops={stops} />
        </details>
        {earlier && <EarlierNote text={earlier} onUse={() => { setNote(earlier); composer.show(); }} />}
        <Composer c={composer} label="What to change (needed to send it back)" value={note} onChange={setNote} error={err}
          quote={quote} busy={busy} blockReason={blockReason} onSend={() => act(false)} />
        {err && !composer.open && <p className="error" role="alert">{err}</p>}
        {!(composer.open) && (
          <DecisionBar blockReason={blockReason} gate={gate}>
            <RequestChangesButtons c={composer} busy={busy} onSend={() => act(false)} />
            <BarButton primary busy={busy} onClick={() => act(true)}>Approve plan</BarButton>
          </DecisionBar>
        )}
      </section>
    );
  }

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
      <PlanSteps steps={info.steps} stops={stops} />
      {earlier && <EarlierNote text={earlier} onUse={() => { setNote(earlier); composer.show(); }} />}
      <Composer c={composer} label="What to change (needed to send it back)" value={note} onChange={setNote} error={err} />
      {err && !composer.open && <p className="error" role="alert">{err}</p>}
      <DecisionBar blockReason={blockReason}>
        <RequestChangesButtons c={composer} busy={busy} onSend={() => act(false)} />
        <BarButton primary busy={busy} onClick={() => act(true)}>Approve plan</BarButton>
      </DecisionBar>
    </section>
  );
}

/** Every step of a proposed plan with its criteria, check and proof, and where it stops for the owner. */
function PlanSteps({ steps, stops }: { steps: Step[]; stops: PlanStops }) {
  return (
    <ol className="plan">
      {steps.map((s, i) => (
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
  );
}

// ── step decision ────────────────────────────────────────────────────

export function StepDecision({ project, cardId, step, attempt, heading, blockReason, compact = false, locked = false, onSubmit, onDone, onFailed }: {
  project: string; cardId: string; step: Step; attempt: Attempt; heading: string; onSubmit: () => boolean; onDone: (receipt: string) => void;
  /** A decision for this card is being sent (maybe from the other layout): nothing here can be sent until it ends. */
  locked?: boolean;
  /** Phone Focus layout: ask, proof summary, evidence strip, folded detail, then the bar. */
  compact?: boolean;
  /** Why sending waits (e.g. open questions couldn't be checked); what is typed stays. Unset = not blocked. */
  blockReason?: string;
  onFailed: (message: string) => void;
}) {
  const previous = step.attempts.find((a) => a.n === attempt.n - 1) ?? null;
  const previousLabel = previous ? heading.replace(/Attempt \d+$/, `Attempt ${previous.n}`) : "";
  // The note belongs to this attempt: a new attempt of the step (or another decision) starts empty; the earlier text stays in the tab.
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, `step-${step.id}-a${attempt.id}`);
  const [sending, setBusy] = useState(false);
  const busy = sending || locked;
  const [err, setErr] = useState("");
  const failed = attempt.status === "failed";
  const earlier = note.trim() ? null : earlierNote(project, cardId, "step-", `step-${step.id}-a${attempt.id}`);
  const gate = useBarGate(compact);
  const composer = useComposer(note.trim() !== "", compact, gate.focusSummary);
  const openEvidence = useContext(EvidenceOpener);
  const viewer = useContext(EvidenceViewerContext);
  const [extrasOpen, setExtrasOpen] = useState(false);

  const act = async (accept: boolean) => {
    if (!accept && !note.trim()) {
      setErr(failed ? "Tell the agent what to do differently." : "Say what to change first.");
      return;
    }
    if (!onSubmit()) return;
    setBusy(true);
    setErr("");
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

  if (compact) {
    const askText = failed ? `Step ${step.label} stopped. What should the agent do?` : `Accept step ${step.label}: ${step.title}?`;
    const shown = attempt.evidence.filter((e) => !e.duplicatesCheckOutput);
    const linked = (i: number) => shown.some((e) => e.criterionIndex === i);
    const unlinked = step.doneCriteria.filter((_, i) => !linked(i)).length;
    const quote = [`Step ${step.label}: ${step.title}`, ...step.doneCriteria.map((c) => `- ${c}`)].join("\n");
    // The evidence list sits in the folded section; opening an item there must show it first (the viewer, when it replaces the
    // default opener, needs no list on screen).
    // The strip knows its items, so the viewer opens from the item itself (the list behind the fold isn't mounted to be looked up).
    const open = (e: Attempt["evidence"][number], trigger: HTMLElement) => {
      const id = `ev-s-${e.id}`;
      if (viewer) viewer({ elementId: id, project, evidence: e, provenance: heading, criterion: e.criterionIndex !== null ? step.doneCriteria[e.criterionIndex] ?? null : null }, trigger);
      else if (openEvidence === showEvidence) {
        setExtrasOpen(true);
        setTimeout(() => openEvidence(id), 0);
      } else openEvidence(id);
    };
    const composing = failed || composer.open;
    return (
      <section className="decide focus-decide" aria-label="Decision">
        <p className="step-pos">{heading}</p>
        <h2 className="ask">{askText}</h2>
        <ProofSummary gate={gate}>
          {attempt.verdict && <ClampedText text={attempt.verdict} />}
          {attempt.ownerNote && <OwnerAsk text={attempt.ownerNote} max={3} inline />}
          <CheckRow attempt={attempt} />
          <FocusCallouts callouts={attempt.callouts} />
        </ProofSummary>
        <FocusNotes callouts={attempt.callouts} />
        <EvidenceStrip evidence={shown} attempt={attempt} onOpen={open} />
        <details className="focus-extra" open={extrasOpen} onToggle={(e) => setExtrasOpen((e.target as HTMLDetailsElement).open)}>
          <summary>
            {step.doneCriteria.length} {step.doneCriteria.length === 1 ? "criterion" : "criteria"}
            {unlinked > 0 ? `, ${unlinked} without linked evidence` : ""}
          </summary>
          <Criteria step={step} attempt={attempt} />
          {/* Mounted when opened, so the images behind a closed fold aren't fetched. */}
          {extrasOpen && <EvidenceList project={project} evidence={attempt.evidence} idPrefix="ev-s" labelled backToCriterion provenance={heading} criteria={step.doneCriteria} />}
        </details>
        {previous && (
          <LazyDisclosure className="compare focus-extra" summary={`Compare with previous attempt (${previous.n})`}>
            <AttemptProof project={project} attempt={previous} idPrefix="ev-s-cmp" provenance={previousLabel} criteria={step.doneCriteria} />
          </LazyDisclosure>
        )}
        {/* A failed attempt can only be answered: its field is always open, with the main action inside it. */}
        {earlier && <EarlierNote text={earlier} onUse={() => { setNote(earlier); composer.show(); }} />}
        <Composer c={failed ? { ...composer, open: true } : composer} force={failed}
          label={failed ? "Your answer for the agent" : "What to change (needed to send it back)"} value={note} onChange={setNote} error={err}
          quote={quote} sendLabel={failed ? "Retry with this answer" : undefined} busy={busy} blockReason={blockReason} onSend={() => act(false)} />
        {err && !composing && <p className="error" role="alert">{err}</p>}
        {!composing && (
          <DecisionBar blockReason={blockReason} gate={gate}>
            <RequestChangesButtons c={composer} busy={busy} onSend={() => act(false)} />
            <BarButton primary busy={busy} onClick={() => act(true)}>Accept step {step.label}</BarButton>
          </DecisionBar>
        )}
      </section>
    );
  }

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
      <EvidenceList project={project} evidence={attempt.evidence} idPrefix="ev-s" labelled backToCriterion provenance={heading} criteria={step.doneCriteria} />
      {previous && (
        <LazyDisclosure className="compare" summary={`Compare with previous attempt (${previous.n})`}>
          <AttemptProof project={project} attempt={previous} idPrefix="ev-s-cmp" provenance={previousLabel} criteria={step.doneCriteria} />
        </LazyDisclosure>
      )}
      {/* A failed attempt can only be answered, so its box is always there; otherwise it opens on "Request changes". */}
      {earlier && <EarlierNote text={earlier} onUse={() => { setNote(earlier); composer.show(); }} />}
      <Composer c={failed ? { ...composer, open: true } : composer}
        label={failed ? "Your answer for the agent" : "What to change (needed to send it back)"} value={note} onChange={setNote} error={err} />
      {err && !composer.open && !failed && <p className="error" role="alert">{err}</p>}
      <DecisionBar blockReason={blockReason}>
        {failed
          ? <BarButton primary busy={busy} onClick={() => act(false)}>Retry with this answer</BarButton>
          : (
            <>
              <RequestChangesButtons c={composer} busy={busy} onSend={() => act(false)} />
              <BarButton primary busy={busy} onClick={() => act(true)}>Accept step {step.label}</BarButton>
            </>
          )}
      </DecisionBar>
    </section>
  );
}

// ── timeline ─────────────────────────────────────────────────────────

export function StepTimeline({ project, cardId, info, onChanged, decidingStepId, working, finished = false }: {
  project: string; cardId: string; info: StepsInfo; onChanged: () => void; decidingStepId?: number;
  /** The card is Done: how steps were checked is history, shown as text instead of a control. */
  finished?: boolean;
  /** The card has a live worker claim. A running step without one means the worker stopped. */
  working: boolean;
}) {
  const current = currentStep(info.steps);
  const { mode, setMode, err } = useApprovalMode(project, cardId, info.approvalMode, onChanged);

  return (
    <section aria-labelledby="steps-h">
      <div className="steps-head">
        <h2 id="steps-h">Plan: {planPosition(info.steps)}</h2>
        {finished
          ? <p className="mode-text quiet">{mode === "every_step" ? "Every step was checked by you." : "Steps were checked at planned stops only."}</p>
          : <ApprovalModeControl mode={mode} setMode={setMode} visibleLegend={false} />}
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
          {stopped && <p className="retry-note">Will retry automatically.</p>}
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
              <EvidenceList project={project} evidence={a.evidence} idPrefix="ev-s" labelled backToCriterion
                provenance={`Step ${step.label} · Attempt ${a.n}`} criteria={step.doneCriteria} />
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
                      <AttemptProof project={project} attempt={x} idPrefix="ev-s-tl" lead={false}
                        provenance={`Step ${step.label} · Attempt ${x.n}`} criteria={step.doneCriteria} />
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

/** Phone check row: the result and the size of the change on one line; with output, the row itself opens it ("View output"). */
function CheckRow({ attempt }: { attempt: Attempt }) {
  // The size of the change is on the server diff button below, so the row stays on one line.
  const line = <CheckBadge attempt={attempt} withExit />;
  if (!attempt.checkOutput?.trim()) return <p className="check-line">{line}</p>;
  return (
    <details className="server-check check-row">
      <summary className="check-line">{line} <span className="more-link">View output</span></summary>
      <p className="quiet"><span className="src src-server">From the server</span></p>
      <pre className="agent-text">{attempt.checkOutput}</pre>
    </details>
  );
}

/** The owner's own change request that started this attempt; long ones collapse after 6 lines. Plain text. */
function OwnerAsk({ text, max = 6, inline = false }: { text: string; max?: number; inline?: boolean }) {
  const lines = text.split("\n");
  const rest = lines.slice(max).join("\n");
  return (
    <div className="you-asked">
      {inline
        ? <p className="agent-text you-asked-inline"><strong className="you-asked-title">You asked:</strong> {lines.slice(0, max).join("\n")}</p>
        : (
          <>
            <p className="you-asked-title">You asked:</p>
            <pre className="agent-text">{lines.slice(0, max).join("\n")}</pre>
          </>
        )}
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
function AttemptProof({ project, attempt, idPrefix, lead = true, provenance, criteria }: {
  project: string; attempt: Attempt; idPrefix: string; lead?: boolean;
  /** Which step and attempt this is ("Step 2 of 3 · Attempt 1"); the viewer shows it, never the current attempt's label. */
  provenance: string; criteria?: string[];
}) {
  return (
    <div className="attempt-proof">
      {lead && attempt.verdict && <p className="step-verdict">{attempt.verdict}</p>}
      {lead && attempt.rejectNote && <p className="reject-note">Sent back: “{attempt.rejectNote}”</p>}
      <p className="check-line"><CheckBadge attempt={attempt} withExit /></p>
      <ServerCheck attempt={attempt} />
      <EvidenceList project={project} evidence={attempt.evidence} idPrefix={idPrefix} labelled provenance={provenance} criteria={criteria} />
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

/** One callout's text; a long blocker is capped at six lines with Show all, never hidden. */
function CalloutText({ level, text }: { level: string; text: string }) {
  const [all, setAll] = useState(false);
  const [clipped, setClipped] = useState(false);
  const ref = useRef<HTMLSpanElement>(null);
  // Real overflow, not a character count: bigger text (200% zoom) or a narrow screen wraps a short blocker past six lines.
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el || all) return;
    const measure = () => setClipped(el.scrollHeight > el.clientHeight + 1);
    measure();
    const ro = new ResizeObserver(measure);
    ro.observe(el);
    return () => ro.disconnect();
  }, [all, text]);
  const long = clipped || all;
  return (
    <>
      <span ref={ref} className={all ? undefined : "clamp-6"}><strong>{level}</strong> {text}</span>
      {long && <button type="button" className="link show-all" aria-expanded={all} onClick={() => setAll(!all)}>{all ? "Show less" : "Show all"}</button>}
    </>
  );
}

/** Phone callouts that decide: blockers and cautions, always visible (never inside a disclosure). Plain text. */
function FocusCallouts({ callouts }: { callouts: Callout[] }) {
  const shown = callouts.filter((c) => c.level !== "NOTE").sort((a, b) => calloutOrder[a.level] - calloutOrder[b.level]);
  if (shown.length === 0) return null;
  return (
    <ul className="callouts">
      {shown.map((c, i) => (
        <li key={i} className={`callout callout-${c.level.toLowerCase()}`}>
          <CalloutText level={c.level} text={c.text} />
        </li>
      ))}
    </ul>
  );
}

/** Notes are folded, below the proof summary. */
function FocusNotes({ callouts }: { callouts: Callout[] }) {
  const notes = callouts.filter((c) => c.level === "NOTE");
  if (notes.length === 0) return null;
  return (
    <details className="notes-fold">
      <summary>{notes.length === 1 ? "1 note" : `${notes.length} notes`}</summary>
      <ul className="callouts">
        {notes.map((c, i) => <li key={i} className="callout callout-note"><strong>NOTE</strong> {c.text}</li>)}
      </ul>
    </details>
  );
}

const evidenceWord: Record<string, string> = { image: "image", video: "video", diff: "diff", log: "log", markdown: "note" };

/** The evidence as a few big buttons: "Agent image: Home with progress", "Server diff: 2 files, +10 −3". */
function EvidenceStrip({ evidence, attempt, onOpen }: { evidence: Attempt["evidence"]; attempt: Attempt; onOpen: (e: Attempt["evidence"][number], trigger: HTMLElement) => void }) {
  if (evidence.length === 0) return <p className="quiet no-evidence">No evidence attached.</p>;
  return (
    <ul className="ev-strip" aria-label="Evidence">
      {evidence.map((e) => {
        const who = e.source === "server" ? "Server" : "Agent";
        const label = e.kind === "diff" && e.source === "server" && attempt.filesChanged !== null
          ? `${attempt.filesChanged} ${attempt.filesChanged === 1 ? "file" : "files"}, +${attempt.linesAdded ?? 0} −${attempt.linesRemoved ?? 0}`
          : e.caption;
        return (
          <li key={e.id}>
            <button type="button" className="strip-item" onClick={(ev) => onOpen(e, ev.currentTarget)}>
              <span>{who} {evidenceWord[e.kind] ?? e.kind}: {label}</span>
              <span aria-hidden="true">›</span>
            </button>
          </li>
        );
      })}
    </ul>
  );
}

/** Done criteria, each with the numbers of the evidence that supports it. */
function Criteria({ step, attempt }: { step: Step; attempt: Attempt }) {
  const openEvidence = useContext(EvidenceOpener);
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
                  <button key={e.id} id={`ref-${e.id}`} type="button" className="link ev-ref" aria-label={`Show evidence ${e.seq}`} onClick={() => openEvidence(`ev-s-${e.id}`)}>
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

