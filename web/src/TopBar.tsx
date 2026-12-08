import "./topbar.css";
import type { Project } from "./api";
import { go } from "./route";

/** The wordmark, project picker, "N need you" link and the signed-in user. `needYou` is null until the project's cards have loaded. */
export function TopBar({ projects, project, needYou, user }: {
  projects: Project[] | null; project: string | undefined; needYou: number | null; user: string;
}) {
  return (
    <header className="topbar">
      <a className="wordmark" href="#/">aiboard</a>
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
      <span className="user">{user}</span>
    </header>
  );
}
