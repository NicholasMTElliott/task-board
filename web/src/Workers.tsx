import { useEffect, useRef } from "react";
import "./workers.css";
import type { Worker } from "./api";
import { elapsed, stageName } from "./board";
import { retryText, type WorkerStatus, type WorkersRes } from "./workersResource";
import { useMinuteClock } from "./useMinuteClock";

const WORD: Record<WorkerStatus, string> = {
  running: "Running",
  stopping: "Finishing its card, then stopping",
  lost: "Not responding",
  stopped: "Stopped",
};
// A shape beside the word, so the state is never colour alone. The word carries the meaning; the shape is decoration.
const SHAPE: Record<WorkerStatus, string> = { running: "●", stopping: "◐", lost: "▲", stopped: "■" };

/**
 * The Workers screen: every worker process of the project, what it is doing, and when it last reported. Display only: a
 * worker that stopped reporting is not yet "taken over"; its card is retried when the 2-minute lease ends.
 * Names, hosts, versions and card titles are text from the database and are shown as plain text.
 */
export function Workers({ project, res, focusHeading }: { project: string; res: WorkersRes; focusHeading: boolean }) {
  const now = useMinuteClock();
  const h1 = useRef<HTMLHeadingElement>(null);
  useEffect(() => { if (focusHeading) h1.current?.focus(); }, [focusHeading]);

  const { info, fetchedAt } = res;
  const lostAfter = info?.lostAfterSeconds ?? 45;
  // The server's status: the page never decides "not responding" itself (heartbeats are silent); it asks again instead.
  const rows = (info?.workers ?? []).map((w) => ({ w, status: w.status as WorkerStatus }));
  const active = rows.filter((r) => r.status !== "stopped");
  const stopped = rows.filter((r) => r.status === "stopped");
  const running = active.filter((r) => r.status === "running").length;

  return (
    <section className="workers-page" aria-labelledby="workers-h1">
      <p className="crumbs"><a href={`#/p/${encodeURIComponent(project)}`}>Back to inbox</a></p>
      <h1 id="workers-h1" ref={h1} tabIndex={-1}>Workers</h1>
      <p className="quiet workers-note">
        Not responding means no report for {lostAfter} seconds. A card a worker held is retried by another worker when its
        2-minute lease ends.
      </p>

      {res.failed && (
        <p className="banner error" role="alert" data-testid="workers-failed">
          Couldn't refresh the workers. {info ? "What is shown may be out of date. " : ""}
          <button onClick={res.reload}>Try again</button>
        </p>
      )}

      {!res.loaded && !res.failed && <p className="quiet">Loading…</p>}

      {res.loaded && active.length === 0 && (
        <p className="empty" data-testid="workers-empty">
          No worker is running. Cards that need an agent will wait. Start one with <code>pwsh scripts/start.ps1 -Workspace &lt;repo&gt; -WorkerOnly</code>.
        </p>
      )}

      {active.length > 0 && (
        <>
          <p className="visually-hidden" data-testid="workers-count">{running} running</p>
          <ul className="worker-list" data-testid="worker-list">
            {active.map(({ w, status }) => <WorkerRow key={w.id} project={project} w={w} status={status} now={now} fetchedAt={fetchedAt} />)}
          </ul>
        </>
      )}

      {stopped.length > 0 && (
        <details className="stopped-workers" data-testid="stopped-workers">
          <summary>Stopped workers ({stopped.length})</summary>
          <ul className="worker-list">
            {stopped.map(({ w, status }) => <WorkerRow key={w.id} project={project} w={w} status={status} now={now} fetchedAt={fetchedAt} />)}
          </ul>
        </details>
      )}
    </section>
  );
}

/**
 * What a worker can run (P4-2): OS, memory, GPU, then the harnesses and tags it advertises. All plain text; a tag is the owner's
 * word. Folded to two lines with a disclosure when it is long, so a phone row stays short. An older build that has not reported it
 * says so, and never causes a "waiting for a worker" on a card.
 */
function CanRun({ can, now }: { can: Worker["can"]; now: number }) {
  if (!can || !can.known) {
    return <p className="worker-can quiet" data-testid="worker-can">Can run: capabilities unknown (this worker has not reported them).</p>;
  }
  const machine = can.os === "stub" ? "Stub executor (runs no real work, so it meets no explicit requirement)" : [
    can.os, `${can.ramGb} GB memory`, `${can.cpu} CPU cores`,
    can.gpuName ? `GPU ${can.gpuName}${can.vramGb ? ` (${can.vramGb} GB)` : ""}` : "no GPU",
  ].filter(Boolean).join(" · ");
  const flags = can.flags.length > 0 ? can.flags.join(", ") : "nothing advertised";
  const long = machine.length + flags.length > 90;
  const at = can.at ? Date.parse(can.at) : NaN;
  const flagsLine = <span className="worker-can-flags" data-testid="worker-can-flags">{flags}</span>;
  return (
    <div className="worker-can" data-testid="worker-can">
      <p className="worker-can-label">Can run{!Number.isNaN(at) && <span className="quiet"> · changed {elapsed(at, now)} ago</span>}</p>
      {long
        ? (
          <details className="worker-can-fold" data-testid="worker-can-fold">
            <summary><span className="worker-can-clamp" data-testid="worker-can-machine">{machine}</span></summary>
            <p className="worker-can-body">{flagsLine}</p>
          </details>
        )
        : <p className="worker-can-body"><span data-testid="worker-can-machine">{machine}</span> · {flagsLine}</p>}
    </div>
  );
}

function WorkerRow({ project, w, status, now, fetchedAt }: { project: string; w: Worker; status: WorkerStatus; now: number; fetchedAt: number }) {
  const seenAt = fetchedAt - w.secondsSinceSeen * 1000;
  const card = w.card;
  const secondsLeft = card ? card.secondsLeft - (now - fetchedAt) / 1000 : 0;
  return (
    <li className={`worker ${status}`} data-testid="worker" data-status={status}>
      <h2 className="worker-name">{w.name}</h2>
      <p className="worker-status" data-testid="worker-status">
        <span className="worker-shape" aria-hidden="true">{SHAPE[status]}</span>{" "}
        <span className="worker-word">{status === "stopping" && !card ? "Stopping" : WORD[status]}</span>
        {status === "running" && !card && <span className="quiet"> · waiting for work</span>}
      </p>
      {card && (
        <p className="worker-card" data-testid="worker-card">
          {status === "lost" ? "Held " : "Working on "}
          <a href={`#/p/${encodeURIComponent(project)}/c/${encodeURIComponent(card.id)}`}>#{card.id} {card.title}</a>
          <span className="quiet"> · {stageName(card.column)} · {elapsed(Date.parse(card.workingSince), now)}</span>
          {status === "lost" && <span className="worker-retry" data-testid="worker-retry"> Card #{card.id} {retryText(secondsLeft)}.</span>}
        </p>
      )}
      <CanRun can={w.can} now={now} />
      <dl className="worker-facts">
        <div><dt>Last seen</dt><dd>{status === "stopped" ? "Stopped" : `${elapsed(seenAt, now)} ago`}</dd></div>
        <div><dt>Host</dt><dd>{w.host} · {w.os}</dd></div>
        <div><dt>Started</dt><dd>{elapsed(Date.parse(w.startedAt), now)} ago</dd></div>
        <div><dt>Version</dt><dd>{w.version}</dd></div>
      </dl>
    </li>
  );
}
