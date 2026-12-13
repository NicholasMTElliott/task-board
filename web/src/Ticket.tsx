import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import "./ticket.css";
import { api, type Blocker, type CardSummary, type Column, type DependencyGate } from "./api";
import { earlierNote, useNoteDraft, useQuestionDrafts } from "./drafts";
import { GenericDecision } from "./GenericDecision";
import { QuestionsDecision } from "./Questions";
import { QuotaDecision } from "./Quota";
import { ResourceWaitNote, WaitNote } from "./WaitNote";
import { dataOf, useResource, type Res } from "./resource";
import { DirtyEditNotice, Sections, useDirtySections } from "./Sections";
import { WebSources } from "./WebSources";
import { ContractDecision, StepDecision, StepTimeline, currentStep, lastAttempt, stepHeading } from "./Steps";
import { FocusHeader, NeedsAgain, NoLongerNeeds, Receipt, focusLostWithTicket } from "./Focus";
import { useFocusLayout, useSplitLayout, type TicketLayout } from "./viewport";
import { pollMs, useLive } from "./live";
import { useMinuteClock } from "./useMinuteClock";
import { serverNow } from "./serverTime";
import { actionsFor, askFor, clock, failedStage, kindOf, laneOf, laneText, outcomeLine, receiptFor, retryStages, splitVerdict, toChunk, waitTag, whereLine, workingTag, type Chunk } from "./board";

type Props = {
  project: string; cardId: string; columns: Column[]; user: string;
  /** The owner's queue in Home's order; "Review next" is its first card that isn't this one. */
  queue: CardSummary[];
  /** The project's card list when it belongs to this project (undefined while it loads); children look their status up here. */
  cards?: CardSummary[];
  /** The owner got here by navigating inside the app: move focus to the heading once the card has loaded. */
  focusHeading: boolean;
  /** "full" = the Full card view (`#/p/{p}/c/{id}/full`); unset = the card's own page, which is Focus on a phone for a decision. */
  view?: "full";
  onChanged: () => void;
  /** The send lock was taken ("start") or the send ended without a recorded decision ("failed"); a recorded one calls `onChanged`. */
  onSend?: (phase: "start" | "failed") => void;
  /** Told once the card and workflow have loaded, and again if `view` changes: "split" when this opening latched Focus on a wide screen (the app shows the inbox pane), else "page". */
  onLayout?: (layout: TicketLayout) => void;
};

export function Ticket({ project, cardId, columns, user, queue, cards, focusHeading, view, onChanged, onSend, onLayout }: Props) {
  const headingRef = useRef<HTMLHeadingElement>(null);
  const missingRef = useRef<HTMLAnchorElement>(null);
  // The stage chosen for a retry belongs to the failure it was chosen for (the column entry): a card that fails again starts unchosen.
  const [retryTo, setRetryTo] = useState<{ entry: string; stage: string } | null>(null);
  const nextRef = useRef<HTMLAnchorElement>(null);
  const headingFocused = useRef(false);
  // Focus layout (phone, a card that is a decision): decided once, when the card and the workflow have loaded.
  const phone = useFocusLayout();
  // A wide screen gets the same Focus tree beside the inbox pane (the split).
  const wide = useSplitLayout();
  const focusScreen = phone || wide;
  const focusLatch = useRef<boolean | null>(null);
  const now = useMinuteClock();
  const { status: liveStatus, subscribe } = useLive();
  // Moving between Focus and the Full card puts focus on the new page's heading.
  const shownView = useRef(view);
  useEffect(() => {
    if (shownView.current === view) return;
    shownView.current = view;
    headingRef.current?.focus();
  }, [view]);
  const [actionErr, setActionErr] = useState("");
  const [receipt, setReceipt] = useState("");
  const [busy, setBusy] = useState(false);
  // Bumped when the owner submits a decision: responses to requests made before it are dropped.
  const epoch = useRef(0);
  // The note belongs to the decision it was written for (this column, entered at this time): when a poll shows another
  // decision the field starts empty; the earlier text stays in the tab under its own key.
  // A server refusal (the card or plan changed under the owner) stays visible even if its form is replaced.
  const [refusal, setRefusal] = useState("");
  // One decision is sent at a time, whichever layout or form it came from: the lock is taken synchronously (a second tap, or
  // a form that remounted after Details / Full card, can't send again) and given back when the send ends either way.
  const lock = useRef(false);
  const [locked, setLocked] = useState(false);
  const unlock = useCallback(() => { lock.current = false; setLocked(false); }, []);
  const onSendRef = useRef(onSend);
  onSendRef.current = onSend;
  const submitted = useCallback((): boolean => {
    if (lock.current) return false;
    lock.current = true;
    setLocked(true);
    epoch.current++;
    setRefusal("");
    onSendRef.current?.("start"); // the app holds back announcing this card until the outcome is known
    return true;
  }, []);
  // After a decision the old form must not come back until a re-read has succeeded (a failed re-read keeps it hidden).
  const [settling, setSettling] = useState(false);
  // The settle read is on its way. Distinct from `settling`: after a failed settle read the form stays hidden, but nothing is
  // in flight, so later reads (poll, live, lease, retry) may run and recover.
  const settleFlight = useRef(false);
  const [settleBusy, setSettleBusy] = useState(false);
  // A background read (the poll) came due while a decision was being sent or its settle read was in flight: it runs once that ends.
  const deferred = useRef(false);
  const [settleFailed, setSettleFailed] = useState(false);
  const [retryTick, setRetryTick] = useState(0);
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
  // Section editors with unsaved text (a draft restored after a reload counts). Approving, planning and step decisions wait on it.
  const dirty = useDirtySections(project, cardId, detail?.sections);
  const entryKey = detail ? `${detail.card.column}-${detail.card.waitingSince ?? ""}` : "";
  const [note, setNote, clearNote] = useNoteDraft(project, cardId, entryKey ? `generic-${entryKey}` : "generic");

  // The server said there is no such card (not a network failure): that screen shows even when an older read is on hand.
  const missing = cardRes.res.status === "failed" && cardRes.res.code === 404;
  // Focus goes to "Back to inbox" when the card was never there; when it vanished while the owner had it open, only if that
  // update removed the control they were in (otherwise focus stays where it is).
  const everLoaded = useRef(false);
  if (detail) everLoaded.current = true;
  useEffect(() => {
    if (missing && (!everLoaded.current || focusLostWithTicket())) missingRef.current?.focus();
  }, [missing]);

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

  // Background reads (poll, live updates, lease timer) never run while a decision is being sent or its settle read is in
  // flight: they would race the send (showing "no longer needs you" before the receipt) or the settle read (a "couldn't
  // refresh" that isn't one). One read runs when both have ended. A settle read that FAILED is no longer in flight: later
  // reads run, and the first one that succeeds shows the form again.
  const background = useCallback(() => {
    if (lock.current || settleFlight.current) { deferred.current = true; return; }
    load();
  }, [load]);
  useEffect(() => {
    if (!locked && !settleBusy && deferred.current) { deferred.current = false; load(); }
  }, [locked, settleBusy, load]);
  // Everything scheduled (poll, stream, lease) goes through `backgroundVisible`: while the tab is hidden it only notes that a
  // read was missed, and one read runs when the tab shows again.
  const missed = useRef(false);
  const backgroundVisible = useCallback(() => {
    if (document.visibilityState !== "visible") { missed.current = true; return; }
    background();
  }, [background]);
  // After a failed settle read the form stays hidden; keep trying every few seconds without the owner pressing Try again.
  useEffect(() => {
    if (!settling || !settleFailed || settleBusy) return;
    const t = setTimeout(() => { backgroundVisible(); setRetryTick((n) => n + 1); }, 3_000);
    return () => clearTimeout(t);
  }, [settling, settleFailed, settleBusy, retryTick, backgroundVisible]);

  // A refused, failed or unconfirmed send keeps every decision locked until the card has been read again, so what is shown
  // is what the server holds before anything else can be sent (a failed re-read unlocks too: the banner says what happened).
  const refused = (message: string) => { setRefusal(message); onSendRef.current?.("failed"); load().finally(unlock); };

  // The heading isn't rendered while the card loads (and, on a phone, while the workflow loads: the layout waits for it),
  // so focus is only recorded as done once the heading node exists.
  const loaded = detail !== undefined;
  const layoutKnown = !focusScreen || columns.length > 0;
  useEffect(() => {
    if (focusHeading && loaded && layoutKnown && !headingFocused.current && headingRef.current) {
      headingFocused.current = true;
      headingRef.current.focus();
    }
  }, [focusHeading, loaded, layoutKnown]);

  // A decision was recorded: keep the receipt and put focus on what to do next.
  useEffect(() => {
    if (decisionCount > 0) nextRef.current?.focus();
  }, [decisionCount]);

  useEffect(() => { load(); }, [load]);
  useEffect(() => {
    const t = setInterval(backgroundVisible, pollMs(liveStatus));
    return () => clearInterval(t);
  }, [backgroundVisible, liveStatus]);

  // The stream says this card (or one it shows: a blocker, a child, the parent) changed: read again soon. The first change
  // sets the deadline (250 ms, at most one read a second) and later ones fold into that read, so a steady trickle of changes
  // can't push the read back forever. `background` waits out a send or its settle read.
  const lastLive = useRef(0);
  const soonTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const loadSoon = useCallback(() => {
    if (soonTimer.current !== undefined) return;
    soonTimer.current = setTimeout(() => {
      soonTimer.current = undefined;
      lastLive.current = Date.now();
      backgroundVisible();
    }, Math.max(250, 1000 - (Date.now() - lastLive.current)));
  }, [backgroundVisible]);
  // The tab shows again after a read was missed while it was hidden: one read.
  useEffect(() => {
    const onShow = () => {
      if (document.visibilityState === "visible" && missed.current) { missed.current = false; loadSoon(); }
    };
    document.addEventListener("visibilitychange", onShow);
    return () => document.removeEventListener("visibilitychange", onShow);
  }, [loadSoon]);
  const detailRef = useRef(detail);
  detailRef.current = detail;
  const columnsRef = useRef(columns);
  columnsRef.current = columns;
  // The next time a waiting card's quota may be tried: read again just after (never sooner than 5 s from now).
  const nextTry = detail?.card.wait?.reason === "quota" ? detail.card.wait.nextTryAt : null;
  useEffect(() => {
    if (!nextTry) return;
    const t = setTimeout(backgroundVisible, Math.max(5_000, Date.parse(nextTry) + 2_000 - serverNow()));
    return () => clearTimeout(t);
  }, [nextTry, backgroundVisible]);
  useEffect(() => {
    const off = subscribe((e) => {
      if (e.type === "reset") return loadSoon();
      if (e.list.includes(cardId) || e.detail.includes(cardId)) return loadSoon();
      const d = detailRef.current;
      if (!d) return;
      // A quota change (P4-3) matters to a card that waits for one, or sits in a column where an agent picks cards up.
      // A worker change (P4-2) matters the same way: a card may start or stop waiting for a worker.
      if ((e.quota || e.workers) && (d.card.wait || columnsRef.current.some((c) => c.name === d.card.column
        && (c.gateType === "agent_run" || c.gateType === "step_loop" || c.gateType === "system_merge")))) return loadSoon();
      const shown = new Set<string>([...d.blockedBy.map((b) => b.id), ...d.children.map((c) => c.id), ...(d.parent ? [d.parent.id] : [])]);
      if (e.list.some((id) => shown.has(id))) loadSoon();
    });
    return () => { off(); clearTimeout(soonTimer.current); soonTimer.current = undefined; };
  }, [subscribe, cardId, loadSoon]);

  // A lease that runs out changes nothing in the database, so nothing notifies: read again just after it ends
  // (never sooner than 5 s from now; once per distinct end time).
  const leaseUntil = detail?.card.working?.until;
  useEffect(() => {
    if (!leaseUntil) return;
    const t = setTimeout(backgroundVisible, Math.max(5_000, Date.parse(leaseUntil) + 2_000 - serverNow()));
    return () => clearTimeout(t);
  }, [leaseUntil, backgroundVisible]);

  // Tell the app which page this opening latched (the inbox pane shows only for "split"), once it is known. A card that
  // isn't there never latches Focus.
  const latchedSplit = useRef(false);
  useEffect(() => {
    if (missing) { onLayout?.("page"); return; }
    if (!loaded || !layoutKnown) return;
    onLayout?.(focusLatch.current === true && latchedSplit.current && view !== "full" ? "split" : "page");
  }, [missing, loaded, layoutKnown, view, onLayout]);

  if (missing) {
    return (
      <section className="ticket missing-card" aria-label="Card not found">
        <h1 className="missing-title">Card #{cardId} isn't on this board.</h1>
        <p className="quiet">It may have been deleted, or the link may be for another project.</p>
        <p className="actions">
          <a ref={missingRef} className="button primary" href={`#/p/${project}`}>Back to inbox</a>
        </p>
      </section>
    );
  }
  if (!detail) {
    return cardRes.res.status === "failed"
      ? (
        <section className="ticket load-failed" aria-label="Card could not load">
          <p className="error" role="alert">{cardRes.res.error}</p>
          <p className="actions">
            <a className="button" href={`#/p/${project}`}>Back to inbox</a>
            <button className="primary" onClick={() => load()}>Try again</button>
          </p>
        </section>
      )
      : <p className="quiet">Loading…</p>;
  }
  // The layout is chosen from the workflow too (lanes come from its columns), so a phone waits for both.
  if (focusScreen && focusLatch.current === null && columns.length === 0) return <p className="quiet">Loading…</p>;
  const loadErr = cardRes.res.status === "failed" ? cardRes.res.error : "";

  const card = detail.card;
  const next = queue.find((c) => c.id !== card.id);
  const queueIndex = queue.findIndex((c) => c.id === card.id);
  const lane = laneOf(card, columns);
  if (focusLatch.current === null) {
    focusLatch.current = focusScreen && (lane === "you" || lane === "backlog") && !card.working;
    latchedSplit.current = focusLatch.current && !phone;
  }
  const focus = focusLatch.current === true && view !== "full";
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
    unlock();
    setReceipt(text);
    setDecisionCount((n) => n + 1);
    setSettling(true);
    setSettleFailed(false);
    settleFlight.current = true;
    setSettleBusy(true);
    load().then((ok) => { if (!ok) setSettleFailed(true); }).finally(() => { settleFlight.current = false; setSettleBusy(false); });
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
  // A real decision for the owner (not a loading, failure or "nothing waiting" notice), and what it asks, for "needs you again".
  let againAsk = "";
  // The last answer was "no open questions" but the latest read failed: that may be out of date, so nothing can be sent yet.
  const decidable = lane === "you" || lane === "backlog";
  const unconfirmed = !settling && decidable && questions !== undefined && questions.length === 0 && questionsRes.res.status === "failed";
  const blockReason = unconfirmed ? "unconfirmed" : dirty.reason;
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
      againAsk = "The agent has questions.";
      decision = (
        <>
          {questionsRes.res.status === "failed" && <RefreshBanner what="answers" onRetry={retry} />}
          <QuestionsDecision project={project} cardId={cardId} questions={questions} drafts={drafts} compact={focus} locked={locked} onSubmit={submitted} onDone={decided} onFailed={refused} />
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
          againAsk = "Approve this plan?";
          decision = <>{banner}<ContractDecision key={`plan-${steps.steps.map((s) => s.id).join("-")}`} project={project} cardId={cardId} info={steps} blockReason={blockReason} compact={focus} locked={locked} onSubmit={submitted} onDone={decided} onFailed={refused} onModeChanged={reloadSteps} /></>;
        } else if (stepDecision) {
          stepShown = true;
          againAsk = `Check step ${stepNow!.label}.`;
          decision = (
            <>
              {banner}
              <StepDecision key={`${stepNow!.id}-${attemptNow!.id}`} project={project} cardId={cardId} step={stepNow!} attempt={attemptNow!}
                heading={stepHeading(steps.steps, stepNow!, attemptNow!)} blockReason={blockReason} compact={focus} locked={locked}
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
    } else if (card.wait?.reason === "quota" && lane === "you") {
      // A quota question (P4-3): wait, or run once on the alternative. Replaces the generic note-and-move form.
      againAsk = ask;
      decision = (
        <>
          {unconfirmed && <UnconfirmedBanner onRetry={retry} />}
          <QuotaDecision project={project} cardId={cardId} wait={card.wait} ask={ask} compact={focus} locked={locked}
            blockReason={blockReason} onSubmit={submitted} onDone={decided} onFailed={refused} />
        </>
      );
    } else if (ask) {
      generic = true;
      againAsk = ask;
      // The note stays on screen; only sending waits for a confirmed read.
      if (unconfirmed) decision = <UnconfirmedBanner onRetry={retry} />;
    }
    // A card that waits for quota without being asked (policy wait, or no alternative): the status, and what can be done.
    if (!decision && card.wait?.reason === "capability" && lane === "queued") {
      // No running worker can run this card (P4-2): say which worker it needs. Nothing for the owner to decide.
      decision = <WaitNote wait={card.wait} project={project} />;
    }
    if (!decision && card.wait?.reason === "resource" && lane === "queued") {
      // A full slot or a GPU in use outside the board (P4-4). Nothing for the owner to decide.
      decision = <ResourceWaitNote wait={card.wait} project={project} />;
    }
    if (!decision && card.wait?.reason === "quota" && lane === "queued") {
      decision = (
        <QuotaDecision project={project} cardId={cardId} wait={card.wait} ask="" compact={focus} locked={locked}
          onSubmit={submitted} onDone={decided} onFailed={refused} />
      );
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
    if (!submitted()) return;
    setBusy(true);
    setActionErr("");
    try {
      // The note and the move are one request: either both happen or neither, and it is refused
      // if the card left the column the owner was looking at.
      const posted = note.trim().length > 0;
      await api.decide(project, cardId, card.column, to, note.trim(), card.waitingSince);
      clearNote();
      decided(receiptFor(to, posted, card.column));
    } catch (x) {
      setActionErr((x as Error).message);
      refused((x as Error).message); // a refusal means the card changed: show what it is waiting on now
    } finally {
      setBusy(false);
    }
  };

  // Manual "Move to…" only moves; it never posts the decision note.
  const manualMove = async (to: string) => {
    if (!submitted()) return;
    setBusy(true);
    setActionErr("");
    try {
      await api.move(project, cardId, to);
      decided(receiptFor(to, false));
    } catch (x) {
      onSendRef.current?.("failed");
      unlock();
      setActionErr((x as Error).message);
    } finally {
      setBusy(false);
    }
  };

  const designText = detail.sections?.find((s) => s.key === "design")?.content;
  // Sections the workflow says the owner reads in this column (an untrusted step's output waiting for review), e.g. "Read research".
  const reviewKeys = columns.find((c) => c.name === card.column)?.reviewSections ?? [];
  const readMore = [
    ...(card.column === "Designed" && designText ? [{ label: "Read design", text: designText }] : []),
    ...(detail.sections ?? []).filter((s) => reviewKeys.includes(s.key))
      .map((s) => ({ label: `Read ${s.title.toLowerCase()}`, text: `From outside · not checked\n\n${s.content}` })),
  ];
  // An Error card is retried from a stage: the one the failed run was in when it is a real column, else the owner picks.
  const stages = retryStages(columns);
  const retryPlan = card.column === "Error"
    ? {
      stages,
      value: retryTo?.entry === entryKey ? retryTo.stage : failedStage(headline, stages),
      onChange: (stage: string) => setRetryTo({ entry: entryKey, stage }),
    }
    : undefined;
  const genericKind = `generic-${entryKey}`;
  const earlierGeneric = note.trim() ? null : earlierNote(project, cardId, "generic-", genericKind);
  const genericNode = showDecide && (
    // Keyed by the decision it is for, so a revealed bar or an open note never carries over to the next decision.
    <GenericDecision key={`${card.column}-${card.waitingSince ?? ""}`} verdict={verdict} headline={headline} gateChunks={gateChunks} missingProof={missingProof} hasHistory={chunks.length > 0}
      ask={ask} answering={answering} note={note} onNote={setNote} actionErr={actionErr} busy={busy || locked} blockReason={blockReason}
      actions={actionsFor(card, columns)} onMove={move} compact={focus} readMore={readMore} retry={retryPlan}
      earlier={earlierGeneric ?? undefined}
      brief={focus && card.column === "Backlog" && detail.body ? detail.body : undefined} />
  );
  const dismissReceipt = () => { setReceipt(""); headingRef.current?.focus(); };
  // The card needs the owner again after their decision: the receipt stays, and no bar shows until they continue. Same on the
  // Full card at every width, so a live bar never sits under a receipt.
  const again = !!receipt && !settling && againAsk !== "";
  const fullHref = `#/p/${project}/c/${cardId}/full`;
  // Web sources of a research run: on the full card whenever there are any; in Focus and the split only while the card waits for
  // the research review (folded, so the decision stays first).
  const webTools = detail.webTools && detail.webTools.runs.length > 0 ? detail.webTools : null;

  if (focus) {
    // The card moved on behind the owner's back (an agent took it, or another tab moved it); never after the owner's own decision.
    const gone = decisionCount === 0 && !settling && lane !== "you" && lane !== "backlog";
    return (
      <article className="ticket ticket-focus">
        <FocusHeader project={project} card={card} headingRef={headingRef} split={latchedSplit.current}
          position={queueIndex >= 0 ? { index: queueIndex + 1, total: queue.length } : undefined} />

        {loadErr && <p className="banner error" role="alert">Can't refresh: {loadErr}. Showing the last loaded version.</p>}
        {actionErr && !showDecide && <p className="error" role="alert">{actionErr}</p>}
        {refusal && !(showDecide && actionErr === refusal) && (
          <p className="banner error refusal" aria-live="polite">
            {refusal} <button className="link" onClick={() => setRefusal("")}>Dismiss</button>
          </p>
        )}

        {receipt && <Receipt text={receipt} project={project} cardId={cardId} next={next} nextRef={nextRef} compact onDismiss={dismissReceipt} />}
        {again && <NeedsAgain ask={againAsk} onContinue={dismissReceipt} />}
        {gone && <NoLongerNeeds project={project} card={card} next={next} />}

        {!again && !gone && (
          <>
            {dependencyNote}
            {(stepShown || planDecision || showDecide) && !settling && <DirtyEditNotice reason={dirty.reason} onGo={dirty.goToEdit} href={fullHref} />}
            {decision}
            {genericNode}
            {webTools && card.column === "Research Review" && <WebSources project={project} cardId={cardId} webTools={webTools} folded />}
          </>
        )}
      </article>
    );
  }

  return (
    <article className="ticket">
      <nav className="crumbs" aria-label="Breadcrumb">
        <a href={`#/p/${project}`}>Board</a>
        {detail.parent && (
          <a href={`#/p/${project}/c/${detail.parent.id}`}>#{detail.parent.id} {detail.parent.title}</a>
        )}
        {focusLatch.current === true && <a href={`#/p/${project}/c/${cardId}`}>Back to decision</a>}
      </nav>

      <header className="ticket-head">
        <span className={`tag tag-${lane}`}>{lane === "agents" ? workingTag(card, now) : card.wait && lane === "queued" ? waitTag(card.wait) : laneText[lane]}</span>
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

      {receipt && <Receipt text={receipt} project={project} cardId={cardId} next={next} nextRef={nextRef} compact={false} onDismiss={dismissReceipt} />}

      {done && <p className="outcome">{done}</p>}

      {/* One note, directly above whichever decision is shown, or under the header when there is none. */}
      {!decision && !showDecide && dependencyNote}

      <Sections project={project} cardId={cardId} sections={detail.sections ?? []} column={card.column} reviewKeys={reviewKeys}
        working={!!card.working} user={user} reload={reloadCard} onDirtyChange={dirty.onDirtyChange} memory={dirty.memory} />

      {webTools && <WebSources project={project} cardId={cardId} webTools={webTools} />}

      {(decision || showDecide) && dependencyNote}

      {again && <NeedsAgain ask={againAsk} onContinue={dismissReceipt} />}

      {!again && (stepShown || planDecision || showDecide) && !settling && <DirtyEditNotice reason={dirty.reason} onGo={dirty.goToEdit} />}

      {!again && decision}

      {!again && genericNode}

      {detail.children.length > 0 && (
        <section aria-labelledby="children-h">
          <h2 id="children-h">{kindOf(card) === "Epic" ? "Stories" : "Tasks"}</h2>
          <ul className="run-list">
            {detail.children.map((c) => {
              // Status comes from the project's card list; a child it doesn't list shows no tag rather than a guess.
              const known = cards?.find((x) => x.id === c.id);
              const childLane = known ? laneOf(known, columns) : null;
              return (
                <li key={c.id}>
                  <a className="row" href={`#/p/${project}/c/${c.id}`}>
                    <span className="row-title"><span className="ref">#{c.id}</span> {c.title}</span>
                    {known && childLane && (
                      <span className="row-meta">
                        <span className={`tag tag-${childLane}`}>{childLane === "agents" ? workingTag(known, now) : known.wait && childLane === "queued" ? waitTag(known.wait) : laneText[childLane]}</span>
                        <span className="row-kind">in {known.column}</span>
                      </span>
                    )}
                  </a>
                </li>
              );
            })}
          </ul>
        </section>
      )}

      {steps && steps.steps.length > 0 && !planDecision && (
        <StepTimeline project={project} cardId={cardId} info={steps} onChanged={reloadSteps} working={!!card.working}
          decidingStepId={stepShown && !again ? stepNow!.id : undefined} finished={lane === "done"} />
      )}

      <History chunks={chunks} collapsed={lane === "done" || phone} />

      <section aria-labelledby="comment-h">
        <h2 id="comment-h" className="visually-hidden">Comment</h2>
        <CommentBox project={project} cardId={cardId} onPosted={load} folded={phone} />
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
          {chunk.untrusted && <> · <span className="section-outside">From outside · not checked</span></>}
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

function CommentBox({ project, cardId, onPosted, folded = false }: { project: string; cardId: string; onPosted: () => void; folded?: boolean }) {
  const [text, setText] = useState("");
  const [err, setErr] = useState("");
  const form = (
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
        {folded ? "Comment" : "Add a comment"}
        <textarea value={text} onChange={(e) => setText(e.target.value)} rows={folded ? 4 : 2} />
      </label>
      {err && <p className="error">{err}</p>}
      <button disabled={!text.trim()}>Post comment</button>
    </form>
  );
  // On a phone the field stays out of the way until asked for; text typed before folding it again is kept (the form stays mounted).
  return folded ? <details className="add-comment"><summary>Add a comment</summary>{form}</details> : form;
}
