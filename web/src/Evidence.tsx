import { createContext, useState, type ReactNode } from "react";
import "./evidence.css";
import { api, type Evidence } from "./api";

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
 * What "Show evidence N" does with the id of an evidence element. Today it scrolls to the item and focuses it;
 * the evidence viewer replaces the provider on phones.
 */
export const EvidenceOpener = createContext<(elementId: string) => void>(showEvidence);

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
