import { createContext, useContext, useEffect, useState, type ReactNode } from "react";
import "./evidence.css";
import { api, type Evidence } from "./api";
import { matchesFocusLayout } from "./viewport";

// Evidence lists (images, video, diffs, logs) for steps and questions. Agent text is untrusted:
// everything renders as plain text; files come from the artifact endpoint, which serves only
// images/videos inline and everything else as text/plain.

const reducedMotion = () => matchMedia("(prefers-reduced-motion: reduce)").matches;

// Not an <a href="#…">: the app routes on the URL hash, so an anchor would navigate away.
export function showEvidence(elementId: string) {
  const el = document.getElementById(elementId);
  if (!el) return;
  el.scrollIntoView({ behavior: reducedMotion() ? "auto" : "smooth", block: "center" });
  el.focus({ preventScroll: true });
}

function backToCriterion(evidenceId: number) {
  const el = document.getElementById(`ref-${evidenceId}`);
  if (!el) return;
  el.scrollIntoView({ behavior: reducedMotion() ? "auto" : "smooth", block: "center" });
  el.focus({ preventScroll: true });
}

/**
 * What "Show evidence N" does with the id of an evidence element. The default scrolls to the item and focuses it;
 * `EvidenceViewerProvider` (EvidenceViewer.tsx) replaces it on phones with the full-screen viewer.
 */
export const EvidenceOpener = createContext<(elementId: string) => void>(showEvidence);

/** One evidence item as the viewer needs it. `provenance` is optional text such as "Step 2 of 3 · Attempt 2"; without it the viewer reads the page. */
export type ViewItem = {
  elementId: string; project: string; evidence: Evidence; provenance?: string; criterion?: string | null;
  /** Where the text is fetched from instead of the artifact endpoint (a fetched web page). */
  textUrl?: string;
  /** Text from outside (a web page): the viewer says so instead of "From the server" / "Attached by the agent". */
  outside?: boolean;
};

/** Opens the full-screen viewer. null (no provider) = images open in a new tab as before. `trigger` gets focus back on close. */
export const EvidenceViewerContext = createContext<((item: ViewItem, trigger: HTMLElement | null) => void) | null>(null);

// Items on the page by element id, so "Show evidence N" (which only knows an id) can open the viewer.
const registry = new Map<string, ViewItem>();
export const lookupEvidence = (elementId: string) => registry.get(elementId);

/**
 * Where an item came from and the criterion it backs, as the caller stated them (`provenance`, `criterion`). A caller that
 * didn't says nothing: guessing from the page would label an earlier attempt's image with the current attempt.
 */
export function describeEvidence(item: ViewItem): { context: string | null; criterion: string | null } {
  return { context: item.provenance ?? null, criterion: item.criterion ?? null };
}

/**
 * `idPrefix` keeps element ids unique where the same attempt's evidence can appear twice on a page
 * (ev-s = the decision, ev-s-cmp = Compare, ev-s-tl = timeline, ev-q = a question). `labelled` shows where each item
 * came from: the server (a diff) or the agent. Logs that only repeat the server check output are left out.
 */
export function EvidenceList({ project, evidence, idPrefix, labelled = false, backToCriterion: backable = false, provenance, criteria }: {
  project: string; evidence: Evidence[]; idPrefix: string; labelled?: boolean; backToCriterion?: boolean;
  /** Shown in the viewer as where this evidence came from ("Step 2 of 3 · Attempt 2", "Question: Database"). */
  provenance?: string;
  /** The done-criteria these items back, by `criterionIndex`; the viewer shows the one an item supports. */
  criteria?: string[];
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
          <EvidenceItem project={project} e={e} elementId={`${idPrefix}-${e.id}`} provenance={provenance}
            criterion={e.criterionIndex !== null ? criteria?.[e.criterionIndex] ?? null : null} />
          {backable && e.criterionIndex !== null && (
            <button type="button" className="link back-to-criterion" onClick={() => backToCriterion(e.id)}>Back to criterion</button>
          )}
        </li>
      ))}
    </ol>
  );
}

function EvidenceItem({ project, e, elementId, provenance, criterion }: {
  project: string; e: Evidence; elementId: string; provenance?: string; criterion?: string | null;
}) {
  const url = api.artifactUrl(project, e.sha256);
  const open = useContext(EvidenceViewerContext);
  useEffect(() => {
    registry.set(elementId, { elementId, project, evidence: e, provenance, criterion });
    return () => { if (registry.get(elementId)?.evidence === e) registry.delete(elementId); };
  }, [elementId, project, e, provenance, criterion]);
  const label = <span className="ev-caption"><span className="ev-n">{e.seq}</span> {e.caption}</span>;
  if (e.kind === "image") {
    return (
      <figure>
        <a
          href={url} target="_blank" rel="noreferrer"
          onClick={(ev) => {
            if (!open) return; // no viewer: the browser opens the file in a new tab
            ev.preventDefault();
            open({ elementId, project, evidence: e, provenance, criterion }, ev.currentTarget);
          }}
        ><img src={url} alt={e.caption} loading="lazy" /></a>
        <figcaption>{label}</figcaption>
      </figure>
    );
  }
  if (e.kind === "video" && !(open && matchesFocusLayout())) {
    return (
      <figure>
        <video src={url} controls preload="metadata" />
        <figcaption>{label}</figcaption>
      </figure>
    );
  }
  // On a phone (the Focus policy) videos, diffs, logs and notes open in the viewer like images; wide screens keep them inline.
  if (open && matchesFocusLayout()) {
    return (
      <button type="button" className="ev-text-open" onClick={(ev) => open({ elementId, project, evidence: e, provenance, criterion }, ev.currentTarget)}>
        {label}
      </button>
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
