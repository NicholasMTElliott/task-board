import { createContext, useContext, useEffect, useId, useLayoutEffect, useRef, useState, type ReactNode, type RefObject } from "react";
import "./decisionbar.css";

// The end of every decision: one group of actions, secondary first and the main action last, with a status line that
// says why they are off. Also the Composer, where the owner writes what to change beside the proof they are judging.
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
export function BarButton({ primary, busy, blockReason, onClick, children, buttonRef }: {
  primary?: boolean; busy?: boolean; blockReason?: string; onClick: () => void; children: ReactNode;
  buttonRef?: RefObject<HTMLButtonElement | null>;
}) {
  const ctx = useContext(BarContext);
  const reason = blockReason ?? ctx.blockReason;
  const blocked = reason !== undefined;
  return (
    <button
      ref={buttonRef} type="button" className={primary ? "primary" : undefined} data-primary={primary ? "" : undefined}
      disabled={busy} aria-disabled={blocked || undefined} aria-describedby={blocked ? ctx.statusId : undefined}
      onClick={() => { if (!blocked) onClick(); }}
    >
      {children}
    </button>
  );
}

/** `--bar-h` while the bar is on screen, so scroll padding (styles.css) keeps focused controls out from under it. */
function useBarHeight(ref: RefObject<HTMLElement | null>, active: boolean) {
  useEffect(() => {
    const el = ref.current;
    if (!active || !el) return;
    const set = () => document.documentElement.style.setProperty("--bar-h", `${Math.ceil(el.getBoundingClientRect().height)}px`);
    set();
    const ro = new ResizeObserver(set);
    ro.observe(el);
    return () => {
      ro.disconnect();
      document.documentElement.style.removeProperty("--bar-h");
    };
  }, [ref, active]);
}

export function DecisionBar({ children, blockReason, status }: {
  /** The buttons: secondary first, the main action last. */
  children: ReactNode;
  /** Why the actions are off (see `blockText`); unset = not blocked. */
  blockReason?: string;
  /** Progress or a consequence shown above the buttons, e.g. "1 of 3 answered". */
  status?: ReactNode;
}) {
  const ref = useRef<HTMLDivElement>(null);
  const statusId = useId();
  useBarHeight(ref, false);
  const blocked = blockReason !== undefined;
  return (
    <BarContext.Provider value={{ blockReason, statusId }}>
      <div ref={ref} className="decision-bar" role="group" aria-label="Decide">
        {(status || blocked) && (
          <p id={statusId} className="bar-status">
            {status}{status && blocked ? " " : ""}{blocked && <span className="bar-blocked">{blockText(blockReason)}</span>}
          </p>
        )}
        <div className="actions">{children}</div>
      </div>
    </BarContext.Provider>
  );
}

// ── composer ─────────────────────────────────────────────────────────

/**
 * "Request changes" opens the note field (focused). The text is kept if the owner cancels and comes back. `useLayoutEffect`
 * keeps focus changes in step with the render that caused them.
 */
export function useComposer(hasDraft: boolean) {
  const [open, setOpen] = useState(hasDraft);
  const textRef = useRef<HTMLTextAreaElement>(null);
  const requestRef = useRef<HTMLButtonElement>(null);
  const focusNext = useRef<"text" | "request" | null>(null);
  useLayoutEffect(() => {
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
export type ComposerState = ReturnType<typeof useComposer>;

/** The note field for a change request (or, for a failed attempt, the answer). Nothing renders while it is closed. */
export function Composer({ c, label, value, onChange, error }: {
  c: ComposerState; label: string; value: string; onChange: (v: string) => void; error?: string;
}) {
  if (!c.open) return null;
  return (
    <div className="composer">
      <label className="note">
        {label}
        <textarea ref={c.textRef} value={value} onChange={(e) => onChange(e.target.value)} rows={2} />
      </label>
      {error && <p className="error" role="alert">{error}</p>}
    </div>
  );
}

/** The Request changes button; once the note is open it becomes Send back with changes and Cancel. */
export function RequestChangesButtons({ c, busy, blockReason, onSend }: {
  c: ComposerState; busy: boolean; blockReason?: string; onSend: () => void;
}) {
  return c.open
    ? (
      <>
        <BarButton busy={busy} blockReason={blockReason} onClick={c.hide}>Cancel</BarButton>
        <BarButton busy={busy} blockReason={blockReason} onClick={onSend}>Send back with changes</BarButton>
      </>
    )
    : <BarButton buttonRef={c.requestRef} busy={busy} blockReason={blockReason} onClick={c.show}>Request changes</BarButton>;
}
