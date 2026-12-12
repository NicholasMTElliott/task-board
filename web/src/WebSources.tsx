import { useContext, useId } from "react";
import "./websources.css";
import { api, type WebCall, type WebRun, type WebTools } from "./api";
import { EvidenceViewerContext, type ViewItem } from "./Evidence";

// The web sources of a research card: what the run was allowed to start from, every call it made (allowed or denied, and why)
// and the text of each page it read. Everything here is text an agent chose or a stranger wrote, so it is shown as plain text:
// no live links, no copy button. Page text opens in the evidence viewer (a dialog that gives focus back).

const KIND: Record<string, string> = { web_fetch: "Fetch", web_search: "Search", echo: "Echo" };

/** What happened to one call, in words (never by colour alone). */
export function outcomeText(c: WebCall): string {
  if (c.verdict === "denied") return `Denied: ${c.reasonText ?? c.reason ?? "refused"}.`;
  if (c.reason) return `Not completed: ${c.reasonText ?? c.reason}.`;
  if (c.tool === "web_fetch") return `Fetched, status ${c.status}, ${c.bytes.toLocaleString()} characters.`;
  if (c.tool === "web_search") return `Searched, ${c.bytes.toLocaleString()} bytes of results.`;
  return "Allowed.";
}

export function webCounts(webTools: WebTools): { calls: number; denied: number } {
  const calls = webTools.runs.flatMap((r) => r.calls);
  return { calls: calls.length, denied: calls.filter((c) => c.verdict === "denied").length };
}

function CallRow({ project, cardId, call, seq }: { project: string; cardId: string; call: WebCall; seq: number }) {
  const open = useContext(EvidenceViewerContext);
  const readable = !!call.textSha && !!open;
  const item = (): ViewItem => ({
    elementId: `web-${call.callId}`,
    project,
    evidence: {
      id: -seq, seq, kind: "markdown", caption: `Page text: ${call.arg}`, criterionIndex: null,
      sha256: call.textSha!, contentType: "text/plain", bytes: call.bytes, source: "agent",
    },
    textUrl: api.webTextUrl(project, cardId, call.textSha!),
    outside: true,
    provenance: "Fetched by the research run. Text from outside; not checked.",
  });
  return (
    <li className={`web-call web-${call.verdict}`}>
      <span className="web-kind">{KIND[call.tool] ?? call.tool}</span>{" "}
      <span className="web-arg">{call.arg}</span>
      <span className="web-outcome">{outcomeText(call)}</span>
      {readable && (
        <button type="button" className="web-read" aria-haspopup="dialog" aria-label={`Read page text of ${call.arg}`}
          onClick={(e) => open!(item(), e.currentTarget)}>
          Read page text
        </button>
      )}
    </li>
  );
}

function Run({ project, cardId, run, index }: { project: string; cardId: string; run: WebRun; index: number }) {
  const id = useId();
  const denied = run.calls.filter((c) => c.verdict === "denied").length;
  return (
    <section className="web-run" aria-labelledby={`${id}-h`}>
      <h3 id={`${id}-h`}>
        {index === 0 ? "Latest run" : `Earlier run ${index}`} · <time dateTime={run.at}>{new Date(run.at).toLocaleString()}</time>
        <span className="web-run-count"> · {run.calls.length} call{run.calls.length === 1 ? "" : "s"}{denied > 0 ? `, ${denied} denied` : ""}</span>
      </h3>
      <p className="web-sub" id={`${id}-seeds`}>From your brief (the only URLs the run could start from)</p>
      {run.seeds === null
        ? <p className="web-none" aria-describedby={`${id}-seeds`}>Seeds not recorded.</p>
        : run.seeds.length === 0
          ? <p className="web-none">None.</p>
          : <ul className="web-seeds" aria-labelledby={`${id}-seeds`}>{run.seeds.map((s) => <li key={s}><span className="web-arg">{s}</span></li>)}</ul>}
      <p className="web-sub">Calls</p>
      {run.calls.length === 0 && <p className="web-none">No calls were made.</p>}
      <ol className="web-calls">
        {run.calls.map((c, i) => <CallRow key={c.callId} project={project} cardId={cardId} call={c} seq={i + 1} />)}
      </ol>
    </section>
  );
}

/**
 * The "Web sources" panel. `folded` wraps it in a closed disclosure (the phone Focus view and the desktop split keep the decision
 * first); the full card shows it open.
 */
export function WebSources({ project, cardId, webTools, folded = false }: { project: string; cardId: string; webTools: WebTools; folded?: boolean }) {
  const id = useId();
  const { calls, denied } = webCounts(webTools);
  const body = (
    <>
      <p className="web-outside"><span className="section-outside">From outside · not checked</span> Page text and queries are shown as plain text. Nothing here is a link.</p>
      {webTools.runs.map((run, i) => <Run key={run.runId} project={project} cardId={cardId} run={run} index={i} />)}
    </>
  );
  const summary = `Web sources (${calls} call${calls === 1 ? "" : "s"}${denied > 0 ? `, ${denied} denied` : ""})`;
  return folded
    ? (
      <details className="web-sources web-folded" data-testid="web-sources">
        <summary>{summary}</summary>
        {body}
      </details>
    )
    : (
      <section className="web-sources" aria-labelledby={`${id}-title`} data-testid="web-sources">
        <h2 id={`${id}-title`}>{summary}</h2>
        {body}
      </section>
    );
}
