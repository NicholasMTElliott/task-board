import { useCallback, useEffect, useRef, useState, type ReactNode } from "react";
import "./evidence-viewer.css";
import { api } from "./api";
import { matchesFocusLayout } from "./viewport";
import { EvidenceOpener, EvidenceViewerContext, describeEvidence, lookupEvidence, showEvidence, type ViewItem } from "./Evidence";

// Full-screen evidence viewer. Evidence opens in a <dialog> on the same card, with where it came from, instead of a
// new tab. Close, Escape and the Back button all close it and put focus and scroll back where they were: opening
// pushes one history entry (same URL, state {viewer:true}); a `close` event pops it, a `popstate` closes the dialog.
// Everything shown is plain text or a file served by the artifact endpoint (images/video inline, the rest text/plain).

const MAX_CHARS = 300_000;
const phone = matchesFocusLayout;

/** `hash` = the route it opened on; `vid` = its history entry, so Forward can tell its own entry from a stale one. */
type Open = { item: ViewItem; trigger: HTMLElement | null; scrollY: number; context: string | null; criterion: string | null; hash: string; vid: number };

export function EvidenceViewerProvider({ children }: { children: ReactNode }) {
  const [view, setView] = useState<Open | null>(null);
  const viewRef = useRef<Open | null>(null);
  viewRef.current = view;
  // Focus and scroll go back only once the dialog is gone from the page (a modal dialog keeps everything behind it inert).
  const pending = useRef<Open | null>(null);
  const lastClosed = useRef<Open | null>(null);
  const seq = useRef(0);
  useEffect(() => {
    if (!view && pending.current) {
      restore(pending.current);
      pending.current = null;
    }
  }, [view]);

  const open = useCallback((item: ViewItem, trigger: HTMLElement | null) => {
    if (viewRef.current) return;
    const { context, criterion } = describeEvidence(item);
    const vid = ++seq.current;
    history.pushState({ viewer: true, vid }, "");
    lastClosed.current = null;
    setView({
      item, trigger: trigger ?? (document.activeElement instanceof HTMLElement ? document.activeElement : null),
      scrollY: scrollY, context, criterion, hash: location.hash, vid,
    });
  }, []);

  // "Show evidence N": the viewer on phones, the scroll-and-focus on a wide screen where the list is already inline.
  const opener = useCallback((elementId: string) => {
    const item = lookupEvidence(elementId);
    if (item && phone()) open(item, null);
    else showEvidence(elementId);
  }, [open]);

  // Back (or Android Back) closes the viewer. Idempotent: a second popstate with nothing open does nothing.
  // Forward into the entry of a viewer that was closed reopens that viewer; a viewer entry that is no longer ours (another
  // page, or another viewer since) is stepped back over, so Back never lands on a blank stop.
  useEffect(() => {
    const onPop = () => {
      const v = viewRef.current;
      if (v) {
        pending.current = v;
        lastClosed.current = v;
        setView(null);
        return;
      }
      const state = history.state as { viewer?: boolean; vid?: number } | null;
      if (!state?.viewer) return;
      const last = lastClosed.current;
      if (last && last.vid === state.vid && last.hash === location.hash) setView(last);
      else history.back();
    };
    addEventListener("popstate", onPop);
    return () => {
      removeEventListener("popstate", onPop);
      if (history.state?.viewer) history.back(); // unmounted while open: drop its entry
    };
  }, []);

  const closed = useCallback(() => {
    // Close button or Escape: the entry is still ours, so go back through it; popstate then removes the dialog.
    if (history.state?.viewer) history.back();
    else if (viewRef.current) {
      pending.current = viewRef.current;
      lastClosed.current = viewRef.current;
      setView(null);
    }
  }, []);

  return (
    <EvidenceOpener.Provider value={opener}>
      <EvidenceViewerContext.Provider value={open}>
        {children}
        {view && <Viewer view={view} onClosed={closed} />}
      </EvidenceViewerContext.Provider>
    </EvidenceOpener.Provider>
  );
}

/** Focus and scroll go back only on the route the viewer opened on (a Back past it lands somewhere else). */
function restore(v: Open) {
  if (v.hash !== location.hash) return;
  if (v.trigger && v.trigger.isConnected) v.trigger.focus({ preventScroll: true });
  if (Math.abs(scrollY - v.scrollY) > 1) scrollTo(0, v.scrollY);
}

function Viewer({ view, onClosed }: { view: Open; onClosed: () => void }) {
  const { item, context, criterion } = view;
  const e = item.evidence;
  const url = api.artifactUrl(item.project, e.sha256);
  const dialog = useRef<HTMLDialogElement>(null);
  const [actual, setActual] = useState(false);
  const [wrap, setWrap] = useState(phone);
  const [text, setText] = useState<string | null>(null);
  const isText = e.kind !== "image" && e.kind !== "video";

  useEffect(() => {
    const d = dialog.current;
    if (d && !d.open) d.showModal();
  }, []);

  useEffect(() => {
    if (!isText) return;
    let live = true;
    fetch(url, { credentials: "same-origin" })
      .then((r) => r.text())
      .then((t) => live && setText(t.length > MAX_CHARS ? t.slice(0, MAX_CHARS) + "\n… (cut here; open the original for the rest)" : t))
      .catch(() => live && setText("(could not load)"));
    return () => { live = false; };
  }, [isText, url]);

  const fromServer = e.source === "server";
  return (
    <dialog ref={dialog} className="ev-viewer" aria-labelledby="ev-viewer-title" onClose={onClosed}>
      <div className="ev-viewer-bar">
        <button type="button" className="primary" autoFocus onClick={() => dialog.current?.close()}>Close</button>
        <h2 id="ev-viewer-title"><span className="ev-n">{e.seq}</span> {e.caption}</h2>
      </div>
      <p className="ev-prov">
        <span className={`src src-${fromServer ? "server" : "agent"}`}>{fromServer ? "From the server" : "Attached by the agent"}</span>
        {context && <span className="ev-context">{context}</span>}
      </p>
      {criterion && <p className="ev-criterion"><strong>Criterion:</strong> {criterion}</p>}
      <div className={e.kind === "image" ? (actual ? "ev-body ev-actual" : "ev-body ev-fit") : "ev-body"} tabIndex={-1}>
        {e.kind === "image" && <img src={url} alt={e.caption} />}
        {e.kind === "video" && <video src={url} controls preload="metadata" />}
        {isText && <pre className={wrap ? "agent-text ev-wrap" : "agent-text ev-nowrap"}>{text ?? "Loading…"}</pre>}
      </div>
      <div className="ev-viewer-actions">
        {e.kind === "image" && (
          <button type="button" aria-pressed={actual} onClick={() => setActual((a) => !a)}>{actual ? "Fit to width" : "Actual size"}</button>
        )}
        {isText && (
          <label className="ev-wrap-toggle">
            <input type="checkbox" checked={wrap} onChange={(ev) => setWrap(ev.target.checked)} /> Wrap lines
          </label>
        )}
        <a className="ev-original" href={url} target="_blank" rel="noreferrer">Open original</a>
      </div>
    </dialog>
  );
}
