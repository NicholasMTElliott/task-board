import { useSyncExternalStore } from "react";
import "./topbar.css";
import type { Project } from "./api";
import { go } from "./route";
import type { LiveStatus } from "./live";

const PHONE = "(max-width: 40rem)";
function usePhone() {
  return useSyncExternalStore(
    (notify) => {
      const m = matchMedia(PHONE);
      m.addEventListener("change", notify);
      return () => m.removeEventListener("change", notify);
    },
    () => matchMedia(PHONE).matches,
  );
}

/**
 * The wordmark, project picker, "N need you" link and the signed-in user. `needYou` is null until the project's cards have loaded.
 * On a phone it is one row: the picker (shortened to fit), the count, "+ Card" (the New card page) and an Account
 * disclosure that holds the email; the wordmark is left out (the count links to the inbox).
 */
export function TopBar({ projects, project, needYou, user, live, liveOffNote, workers }: {
  projects: Project[] | null; project: string | undefined; needYou: number | null; user: string;
  /**
   * Running workers (null until the first read). `warn`: none is running while cards wait for an agent and no card is being worked
   * on. On a phone the link and the warning are in the Account panel.
   */
  workers?: { running: number; warn: boolean } | null;
  /** Live-update status, exposed as `data-live` for tests; nothing is shown. */
  live: LiveStatus;
  /** Not live for a while: say so quietly (on a phone inside the Account panel, where there is room). Plain text, never a live region. */
  liveOffNote?: boolean;
}) {
  const phone = usePhone();
  const offNote = liveOffNote ? <span className="live-offline" data-testid="live-offline">Live updates off · checking every 10 s</span> : null;
  const workersLink = project && workers
    ? (
      <a className={workers.warn ? "workers-link warn" : "workers-link"} href={`#/p/${encodeURIComponent(project)}/workers`} data-testid="workers-link">
        {workers.running === 0 ? "No worker running" : workers.running === 1 ? "1 worker" : `${workers.running} workers`}
      </a>
    )
    : null;
  return (
    <header className="topbar" data-live={live}>
      {!phone && <a className="wordmark" href="#/">aiboard</a>}
      {projects && projects.length > 0 && (
        <label className="project-pick">
          <span className="visually-hidden">Project</span>
          <select value={project} onChange={(e) => go(e.target.value)}>
            {projects.map((p) => (
              <option key={p.id} value={p.id}>{p.name}</option>
            ))}
          </select>
        </label>
      )}
      {project && needYou !== null && (
        <a className={needYou ? "need-count has" : "need-count"} href={`#/p/${project}`}>
          {needYou === 0 ? "Nothing needs you" : needYou === 1 ? "1 needs you" : `${needYou} need you`}
        </a>
      )}
      {!phone && workersLink}
      {phone && project && <a className="add-card" href={`#/p/${encodeURIComponent(project)}/new`}>+ Card</a>}
      {phone
        ? (
          <details className="account">
            <summary>Account</summary>
            <p className="account-panel">{user}{workersLink && <><br />{workersLink}</>}{offNote && <><br />{offNote}</>}</p>
          </details>
        )
        : <>{offNote}<span className="user">{user}</span></>}
    </header>
  );
}
