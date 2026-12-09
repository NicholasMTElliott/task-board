import { createContext, useCallback, useContext, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode, type RefObject } from "react";
import "./decisionbar.css";
import { matchesFocusLayout } from "./viewport";

// The end of every decision: one group of actions, secondary first and the main action last, with a status line that
// says why they are off. Also the Composer, where the owner writes what to change beside the proof they are judging,
// and the gate that makes a phone owner look at the proof before the actions appear on a screen too small to show both.
// All agent text that reaches these components is plain text.

export const reducedMotion = () => matchMedia("(prefers-reduced-motion: reduce)").matches;
export const scrollBehavior = (): ScrollBehavior => (reducedMotion() ? "auto" : "smooth");

/** The words for a `blockReason`. "unconfirmed" is the open-question check that failed; any other reason is already a sentence. */
export const blockText = (reason: string) => (reason === "unconfirmed" ? "Can't send until this refreshes." : reason);

type BarCtx = { blockReason?: string; statusId?: string };
const BarContext = createContext<BarCtx>({});

/**
 * A decision button. While the decision is blocked it is aria-disabled with a click guard instead of `disabled`, so the
 * reason is announced and the button stays in the tab order; while a request is in flight it is really disabled.
 */
export function BarButton({ primary, busy, blockReason, describedBy, onClick, children, buttonRef }: {
  primary?: boolean; busy?: boolean; blockReason?: string; onClick: () => void; children: ReactNode;
  /** The id of the element that states `blockReason`, when the bar's own status line doesn't (a reason local to this button). */
  describedBy?: string;
  buttonRef?: RefObject<HTMLButtonElement | null>;
}) {
  const ctx = useContext(BarContext);
  const reason = blockReason ?? ctx.blockReason;
  const blocked = reason !== undefined;
  return (
    <button
      ref={buttonRef} type="button" className={primary ? "primary" : undefined} data-primary={primary ? "" : undefined}
      disabled={busy} aria-disabled={blocked || undefined} aria-describedby={blocked ? (blockReason !== undefined && describedBy ? describedBy : ctx.statusId) : undefined}
      onClick={() => { if (!blocked) onClick(); }}
    >
      {children}
    </button>
  );
}

/** Below this height (px) a sticky bar would leave no room to read: the bar scrolls with the page instead. */
const MIN_STICKY_HEIGHT = 480;
/** A bar taller than this share of the screen is not sticky either. */
const MAX_BAR_SHARE = 0.35;

export type BarGate = {
  /** The bar is pinned to the bottom of the screen. */
  sticky: boolean;
  /** "review": only Review proof shows, because the proof summary doesn't fit above the bar. */
  mode: "actions" | "review";
  summaryRef: RefObject<HTMLDivElement | null>;
  sentinelRef: RefObject<HTMLSpanElement | null>;
  onBarHeight: (px: number) => void;
  /** Review proof: reveal the actions (for good), scroll to the summary and put focus on the main action. */
  reviewProof: () => void;
  /** View proof: scroll to the summary and focus it. */
  focusSummary: () => void;
};

/**
 * Phone rule for the bar. It is pinned (sticky) unless the screen is short or the bar would take over a third of it. If, on
 * first render, the end of the proof summary lies below the bar's top edge, the bar offers only **Review proof**; the actions
 * appear once the owner has scrolled the summary's end clear of the bar (or taps Review proof). That is one-way: a poll or a
 * resize never hides the actions again.
 */
export function useBarGate(compact: boolean): BarGate {
  const [vh, setVh] = useState(() => innerHeight);
  useEffect(() => {
    const on = () => setVh(innerHeight);
    addEventListener("resize", on);
    return () => removeEventListener("resize", on);
  }, []);
  const [barH, setBarH] = useState(0);
  const sticky = compact && vh >= MIN_STICKY_HEIGHT && barH <= MAX_BAR_SHARE * vh;
  const [mode, setMode] = useState<"actions" | "review">("actions");
  const revealed = useRef(false);
  const focusPrimary = useRef(false);
  const summaryRef = useRef<HTMLDivElement>(null);
  const sentinelRef = useRef<HTMLSpanElement>(null);

  // First render: does the summary end above the bar?
  useLayoutEffect(() => {
    if (!sticky || revealed.current || barH === 0) return;
    const end = sentinelRef.current;
    if (!end) return;
    if (end.getBoundingClientRect().bottom > vh - barH) setMode("review");
    else revealed.current = true;
  }, [sticky, barH, vh]);

  // In review mode: reveal the actions once the sentinel is above the bar (or scrolled past).
  useEffect(() => {
    if (mode !== "review") return;
    const end = sentinelRef.current;
    if (!end) return;
    const io = new IntersectionObserver(([e]) => {
      if (e.isIntersecting || (e.rootBounds && e.boundingClientRect.bottom <= e.rootBounds.bottom)) {
        revealed.current = true;
        setMode("actions");
      }
    }, { rootMargin: `0px 0px -${Math.ceil(barH)}px 0px` });
    io.observe(end);
    return () => io.disconnect();
  }, [mode, barH]);

  useEffect(() => {
    if (mode === "actions" && focusPrimary.current) {
      focusPrimary.current = false;
      document.querySelector<HTMLElement>(".decision-bar [data-primary]")?.focus({ preventScroll: true });
    }
  }, [mode]);

  const focusSummary = useCallback(() => {
    const s = summaryRef.current;
    if (!s) return;
    s.scrollIntoView({ block: "start", behavior: scrollBehavior() });
    s.focus({ preventScroll: true });
  }, []);
  const reviewProof = useCallback(() => {
    revealed.current = true;
    focusPrimary.current = true;
    setMode("actions");
    summaryRef.current?.scrollIntoView({ block: "start", behavior: scrollBehavior() });
  }, []);
  const onBarHeight = useCallback((px: number) => setBarH((cur) => (Math.abs(cur - px) < 1 ? cur : px)), []);

  return { sticky, mode: sticky ? mode : "actions", summaryRef, sentinelRef, onBarHeight, reviewProof, focusSummary };
}

/** `--bar-h` while a pinned bar is on screen, so scroll padding (styles.css) keeps focused controls out from under it. */
function useBarHeight(ref: RefObject<HTMLElement | null>, active: boolean, onHeight?: (px: number) => void) {
  useLayoutEffect(() => {
    const el = ref.current;
    if (!el) return;
    const measure = () => {
      const h = Math.ceil(el.getBoundingClientRect().height);
      if (active) document.documentElement.style.setProperty("--bar-h", `${h}px`);
      onHeight?.(h);
    };
    measure();
    const ro = new ResizeObserver(measure);
    ro.observe(el);
    return () => {
      ro.disconnect();
      if (active) document.documentElement.style.removeProperty("--bar-h");
    };
  }, [ref, active, onHeight]);
}

/** True while a text field has focus (the soft keyboard is up): a pinned bar steps aside. */
function useTyping(enabled: boolean) {
  const [typing, setTyping] = useState(false);
  useEffect(() => {
    if (!enabled) { setTyping(false); return; }
    const isText = (t: EventTarget | null) =>
      t instanceof HTMLTextAreaElement || (t instanceof HTMLInputElement && ["text", "search", ""].includes(t.type) && t.getAttribute("type") !== "radio");
    const on = (e: FocusEvent) => setTyping(isText(e.target));
    const off = (e: FocusEvent) => setTyping(isText(e.relatedTarget));
    setTyping(isText(document.activeElement));
    document.addEventListener("focusin", on);
    document.addEventListener("focusout", off);
    return () => {
      document.removeEventListener("focusin", on);
      document.removeEventListener("focusout", off);
    };
  }, [enabled]);
  return typing;
}

export function DecisionBar({ children, blockReason, status, gate }: {
  /** The buttons: secondary first, the main action last. */
  children: ReactNode;
  /** Why the actions are off (see `blockText`); unset = not blocked. */
  blockReason?: string;
  /** Progress or a consequence shown above the buttons, e.g. "1 of 3 answered". */
  status?: ReactNode;
  /** Phone rules (pinned bar, Review proof). Without it the bar is an ordinary group of buttons. */
  gate?: BarGate;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const statusId = useId();
  const sticky = !!gate?.sticky;
  const review = sticky && gate!.mode === "review";
  // The bar steps aside for a soft keyboard, which only a phone-sized screen has; beside the inbox pane it stays visible.
  const [phone] = useState(matchesFocusLayout);
  const typing = useTyping(sticky && phone);
  useBarHeight(ref, sticky, review ? undefined : gate?.onBarHeight);
  const blocked = blockReason !== undefined;
  // While the soft keyboard is up the bar steps aside but keeps its space, so the page does not shift under a tap.
  const away = sticky && typing;
  return (
    <BarContext.Provider value={{ blockReason, statusId }}>
      <div ref={ref} className={`decision-bar${sticky ? " sticky" : ""}${away ? " away" : ""}`} role="group" aria-label="Decide"
        inert={away || undefined} aria-hidden={away || undefined}>
        {review
          ? <p id={statusId} className="bar-status">Read the summary above, then decide.</p>
          : (status || blocked) && (
            <p id={statusId} className="bar-status">
              {status}{status && blocked ? " " : ""}{blocked && <span className="bar-blocked">{blockText(blockReason)}</span>}
            </p>
          )}
        <div className="actions">
          {review ? <button type="button" className="primary" data-primary="" onClick={gate!.reviewProof}>Review proof</button> : children}
        </div>
      </div>
    </BarContext.Provider>
  );
}

// ── composer ─────────────────────────────────────────────────────────

/**
 * "Request changes" opens the note field (focused). The text is kept if the owner cancels and comes back. On a phone
 * (`compact`) a note restored from an earlier visit starts minimised, and View proof minimises the field while the owner looks.
 */
export function useComposer(hasDraft: boolean, compact = false, onViewProof?: () => void) {
  const [open, setOpen] = useState(hasDraft && !compact);
  const [kept, setKept] = useState(hasDraft && compact);
  const textRef = useRef<HTMLTextAreaElement>(null);
  const requestRef = useRef<HTMLButtonElement>(null);
  const continueRef = useRef<HTMLButtonElement>(null);
  const focusNext = useRef<"text" | "request" | "continue" | null>(null);
  useLayoutEffect(() => {
    if (focusNext.current === "text") textRef.current?.focus();
    else if (focusNext.current === "request") requestRef.current?.focus();
    else if (focusNext.current === "continue") continueRef.current?.focus();
    focusNext.current = null;
  }, [open, kept]);
  return {
    open, kept, compact, textRef, requestRef, continueRef,
    show: () => { focusNext.current = "text"; setOpen(true); setKept(false); },
    hide: () => { focusNext.current = "request"; setOpen(false); setKept(false); },
    /** View proof: close the field but keep its text, and look at the proof. */
    viewProof: () => { setOpen(false); setKept(true); setTimeout(() => onViewProof?.(), 0); },
  };
}
export type ComposerState = ReturnType<typeof useComposer>;

/**
 * The note field for a change request (or, for a failed attempt, the answer). On a phone it quotes the proof being judged
 * (plain text) and carries its own buttons, because the bar steps aside while the owner writes. `force` = no Cancel.
 */
export function Composer({ c, label, value, onChange, error, quote, sendLabel, busy, blockReason, onSend, force }: {
  c: ComposerState; label: string; value: string; onChange: (v: string) => void; error?: string;
  quote?: string; sendLabel?: string; busy?: boolean; blockReason?: string; onSend?: () => void; force?: boolean;
}) {
  const statusId = useId();
  if (c.kept && c.compact && !force) {
    return (
      <p className="composer-kept">
        Your note is kept · <button ref={c.continueRef} type="button" className="link" onClick={c.show}>Continue note</button>
      </p>
    );
  }
  if (!c.open) return null;
  const blocked = blockReason !== undefined;
  return (
    <div className="composer">
      {c.compact && quote && (
        <div className="composer-quote">
          <p className="composer-quote-title">You are changing</p>
          <pre className="agent-text">{quote}</pre>
        </div>
      )}
      <label className="note">
        {label}
        <textarea ref={c.textRef} value={value} onChange={(e) => onChange(e.target.value)} rows={c.compact ? 4 : 2} />
      </label>
      {error && <p className="error" role="alert">{error}</p>}
      {c.compact && onSend && (
        <BarContext.Provider value={{ blockReason, statusId }}>
          {blocked && <p id={statusId} className="bar-status"><span className="bar-blocked">{blockText(blockReason)}</span></p>}
          <div className="actions composer-actions">
            <button type="button" onClick={c.viewProof}>View proof</button>
            {!force && <BarButton busy={busy} onClick={c.hide}>Cancel</BarButton>}
            <BarButton primary busy={busy} onClick={onSend}>{sendLabel ?? "Send back with changes"}</BarButton>
          </div>
        </BarContext.Provider>
      )}
    </div>
  );
}

/** The Request changes button; on a desktop, once the note is open it becomes Cancel and Send back with changes. */
export function RequestChangesButtons({ c, busy, blockReason, onSend }: {
  c: ComposerState; busy: boolean; blockReason?: string; onSend: () => void;
}) {
  return c.open && !c.compact
    ? (
      <>
        <BarButton busy={busy} blockReason={blockReason} onClick={c.hide}>Cancel</BarButton>
        <BarButton busy={busy} blockReason={blockReason} onClick={onSend}>Send back with changes</BarButton>
      </>
    )
    : <BarButton buttonRef={c.requestRef} busy={busy} blockReason={blockReason} onClick={c.show}>Request changes</BarButton>;
}
