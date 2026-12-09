import { useCallback, useEffect, useRef, useState } from "react";
import { api, type CardSummary, type Column, type Project } from "./api";
import { Home } from "./Home";
import { Ticket } from "./Ticket";
import { TopBar } from "./TopBar";
import { laneOf, rankForOwner } from "./board";
import { go, parseHash, type Route } from "./route";
import { useInboxScroll } from "./useInboxScroll";
import { InboxPane } from "./InboxPane";
import { pollMs, useLive } from "./live";
import type { TicketLayout } from "./viewport";

export function App() {
  const { status: liveStatus } = useLive();
  // What the open ticket latched. The inbox pane shows only for "split"; it stays while the next ticket is loading
  // (no flicker between two split cards) and goes when a ticket reports "page" or the route leaves the ticket.
  const [layout, setLayout] = useState<TicketLayout>("page");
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
  useEffect(() => {
    if (!route.card) setLayout("page");
  }, [route.card]);
  useInboxScroll(route, !!project && cardsFor === project);

  // A list response older than the newest one already applied is dropped: a slow poll must not bring back an old queue
  // (and with it an old "Review next" target).
  const listStarted = useRef(0);
  const listApplied = useRef(0);
  // The project on screen: a list that was asked for another project (the owner has since moved away) is dropped, so a late
  // answer can't replace the list under a page that is being restored.
  const activeProject = useRef(project);
  activeProject.current = project;
  const refresh = useCallback(() => {
    if (!project) return;
    const mine = ++listStarted.current;
    api.cards(project).then((cs) => {
      if (activeProject.current !== project) return;
      if (mine < listApplied.current) return;
      listApplied.current = mine;
      setCards(cs);
      setCardsFor(project);
    }).catch((e) => setError(e.message));
  }, [project]);

  // Poll while the page is visible so agent progress shows up without a reload.
  useEffect(() => {
    refresh();
    const t = setInterval(() => document.visibilityState === "visible" && refresh(), pollMs(liveStatus));
    return () => clearInterval(t);
  }, [refresh, liveStatus]);

  // The owner's queue, in the order Home shows it: what "Review next" on a ticket points into.
  const queue = rankForOwner((cardsFor === project ? cards : []).filter((c) => laneOf(c, columns) === "you"));
  const needYou = queue.length;

  return (
    <div className="shell">
      <TopBar live={liveStatus} projects={projects} project={project} needYou={project && cardsFor === project ? needYou : null} user={user} />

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
          // The wrapper is always there, so the ticket's place in the tree is the same with or without the pane and it
          // never remounts when the pane appears.
          <div className={layout === "split" ? "split" : undefined}>
            {layout === "split" && (
              <InboxPane project={project} columns={columns} cards={cardsFor === project ? cards : undefined} queue={queue} openId={route.card} />
            )}
            {/* Keyed by card: going from one ticket to another starts fresh, so a draft note or a late
                response for the previous card can never be sent to or shown on this one. */}
            <Ticket key={`${project}/${route.card}`} project={project} cardId={route.card} columns={columns} user={user}
              queue={queue} cards={cardsFor === project ? cards : undefined} focusHeading={navigated.current} view={route.view}
              onChanged={refresh} onLayout={setLayout} />
          </div>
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
