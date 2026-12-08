import { useCallback, useEffect, useRef, useState } from "react";
import { api, type CardSummary, type Column, type Project } from "./api";
import { Home } from "./Home";
import { Ticket } from "./Ticket";
import { laneOf, rankForOwner } from "./board";

// Routes (hash): #/            → first project
//                #/p/{project} → project home
//                #/p/{project}/c/{id} → ticket
type Route = { project?: string; card?: string };

function parseHash(): Route {
  const parts = location.hash.replace(/^#\/?/, "").split("/").map(decodeURIComponent);
  return { project: parts[0] === "p" ? parts[1] : undefined, card: parts[2] === "c" ? parts[3] : undefined };
}

export const go = (project: string, card?: string) => {
  location.hash = `#/p/${encodeURIComponent(project)}` + (card ? `/c/${encodeURIComponent(card)}` : "");
};

export function App() {
  const [route, setRoute] = useState<Route>(parseHash);
  const [projects, setProjects] = useState<Project[] | null>(null);
  const [columns, setColumns] = useState<Column[]>([]);
  const [cards, setCards] = useState<CardSummary[]>([]);
  const [cardsFor, setCardsFor] = useState<string | null>(null); // project the cards belong to (null = not loaded)
  const [user, setUser] = useState("");
  const [error, setError] = useState("");

  // True once the owner has navigated inside the app (a link or the back button), as opposed to
  // opening a page cold. The ticket moves focus to its heading only after in-app navigation.
  const navigated = useRef(false);

  useEffect(() => {
    const onHash = () => {
      navigated.current = true;
      setRoute(parseHash());
    };
    addEventListener("hashchange", onHash);
    return () => removeEventListener("hashchange", onHash);
  }, []);

  useEffect(() => {
    Promise.all([api.me(), api.projects(), api.workflow()])
      .then(([me, ps, wf]) => {
        setUser(me.name);
        setProjects(ps);
        setColumns(wf);
      })
      .catch((e) => setError(e.message));
  }, []);

  const project = route.project ?? projects?.[0]?.id;

  // A list response older than the newest one already applied is dropped: a slow poll must not bring back an old queue
  // (and with it an old "Review next" target).
  const listStarted = useRef(0);
  const listApplied = useRef(0);
  const refresh = useCallback(() => {
    if (!project) return;
    const mine = ++listStarted.current;
    api.cards(project).then((cs) => {
      if (mine < listApplied.current) return;
      listApplied.current = mine;
      setCards(cs);
      setCardsFor(project);
    }).catch((e) => setError(e.message));
  }, [project]);

  // Poll while the page is visible so agent progress shows up without a reload.
  useEffect(() => {
    refresh();
    const t = setInterval(() => document.visibilityState === "visible" && refresh(), 10_000);
    return () => clearInterval(t);
  }, [refresh]);

  // The owner's queue, in the order Home shows it: what "Review next" on a ticket points into.
  const queue = rankForOwner((cardsFor === project ? cards : []).filter((c) => laneOf(c, columns) === "you"));
  const needYou = queue.length;

  return (
    <div className="shell">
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
        {project && cardsFor === project && (
          <a className={needYou ? "need-count has" : "need-count"} href={`#/p/${project}`}>
            {needYou === 0 ? "Nothing needs you" : needYou === 1 ? "1 needs you" : `${needYou} need you`}
          </a>
        )}
        <span className="user">{user}</span>
      </header>

      {error && (
        <p className="banner error" role="alert">
          {error} <button onClick={() => location.reload()}>Reload</button>
        </p>
      )}

      <main>
        {projects === null && !error && <p className="quiet">Loading…</p>}
        {projects?.length === 0 && <FirstProject onCreated={(p) => { setProjects([p]); go(p.id); }} />}
        {project && !route.card && cardsFor !== project && !error && <p className="quiet">Loading…</p>}
        {project && !route.card && cardsFor === project && (
          <Home project={project} columns={columns} cards={cards} onChanged={refresh} />
        )}
        {project && route.card && (
          // Keyed by card: going from one ticket to another starts fresh, so a draft note or a late
          // response for the previous card can never be sent to or shown on this one.
          <Ticket key={`${project}/${route.card}`} project={project} cardId={route.card} columns={columns} user={user}
            queue={queue} focusHeading={navigated.current} onChanged={refresh} />
        )}
      </main>
    </div>
  );
}

function FirstProject({ onCreated }: { onCreated: (p: Project) => void }) {
  const [name, setName] = useState("");
  const [err, setErr] = useState("");
  const id = name.toLowerCase().trim().replace(/[^a-z0-9]+/g, "-").replace(/^-|-$/g, "");
  return (
    <form
      className="first-project"
      onSubmit={async (e) => {
        e.preventDefault();
        try {
          onCreated(await api.createProject(id, name.trim()));
        } catch (x) {
          setErr((x as Error).message);
        }
      }}
    >
      <h1>Start with a project</h1>
      <p>A project is one repository's board. You can add more later.</p>
      <label>
        Project name
        <input value={name} onChange={(e) => setName(e.target.value)} required autoFocus />
      </label>
      {id && <p className="quiet">Short name: {id}</p>}
      {err && <p className="error">{err}</p>}
      <button className="primary" disabled={!id}>Create project</button>
    </form>
  );
}
