import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { api, ApiError, type CardSummary, type Column, type Project } from "./api";
import { Home } from "./Home";
import { Ticket } from "./Ticket";
import { TopBar } from "./TopBar";
import { laneOf, rankForOwner } from "./board";
import { go, parseHash, type Route } from "./route";
import { useInboxScroll } from "./useInboxScroll";
import { InboxPane } from "./InboxPane";
import { LiveScope, pollMs, useLiveStream } from "./live";
import { serverNow } from "./serverTime";
import { Workers } from "./Workers";
import { useWorkersResource } from "./workersResource";
import type { TicketLayout } from "./viewport";

/** How long a lease must be gone before the page looks again (the DB doesn't change when a lease runs out, so nothing notifies). */
const LEASE_GRACE_MS = 2_000;
const LEASE_FLOOR_MS = 5_000;
/** New cards that need the owner are announced together after this long. */
const ANNOUNCE_MERGE_MS = 2_000;
const ANNOUNCE_CLEAR_MS = 8_000;
/** Not live for this long: the top bar says so. */
const OFFLINE_NOTE_MS = 30_000;

export function App() {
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
  const live = useLiveStream(project);
  const liveStatus = live.status;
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
  // A failed list read shows a note that clears on the next success; being signed out is the one failure that won't clear itself.
  const [listFailed, setListFailed] = useState(false);
  const lastListFetch = useRef(0);
  const refresh = useCallback(() => {
    if (!project) return;
    const mine = ++listStarted.current;
    lastListFetch.current = Date.now();
    api.cards(project).then((cs) => {
      if (activeProject.current !== project) return;
      if (mine < listApplied.current) return;
      listApplied.current = mine;
      setCards(cs);
      setCardsFor(project);
      setListFailed(false);
    }).catch((e: Error) => {
      if (activeProject.current !== project) return;
      // A failure older than a read already applied (success or failure) says nothing about now.
      if (mine < listApplied.current) return;
      listApplied.current = mine;
      if (e instanceof ApiError && e.status === 401) setError(e.message);
      else setListFailed(true);
    });
  }, [project]);

  // Everything scheduled (poll, stream, lease) goes through `refreshVisible`: while the tab is hidden it only notes that a read
  // was missed, and one read runs when the tab shows again.
  const missed = useRef(false);
  const refreshVisible = useCallback(() => {
    if (document.visibilityState !== "visible") { missed.current = true; return; }
    refresh();
  }, [refresh]);

  // The stream says cards changed: look again soon. The first change sets the deadline (300 ms, at most one read a second)
  // and later ones fold into that read, so a steady trickle of changes can't push the read back forever.
  const soonTimer = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const refreshSoon = useCallback(() => {
    if (soonTimer.current !== undefined) return;
    soonTimer.current = setTimeout(() => {
      soonTimer.current = undefined;
      refreshVisible();
    }, Math.max(300, 1000 - (Date.now() - lastListFetch.current)));
  }, [refreshVisible]);
  useEffect(() => () => { clearTimeout(soonTimer.current); soonTimer.current = undefined; }, [refreshSoon]);
  useEffect(() => {
    const onShow = () => {
      if (document.visibilityState === "visible" && missed.current) { missed.current = false; refreshSoon(); }
    };
    document.addEventListener("visibilitychange", onShow);
    return () => document.removeEventListener("visibilitychange", onShow);
  }, [refreshSoon]);
  const { subscribe } = live;
  useEffect(
    // `workers`: a worker appeared, stopped or changed what it can run (P4-2): cards may start or stop waiting for one.
    () => subscribe((e) => { if (e.type === "reset" || e.list.length > 0 || e.quota || e.workers) refreshSoon(); }),
    [subscribe, refreshSoon],
  );

  // First read of a project; then a safety-net poll (60 s with a confirmed stream, else 10 s).
  useEffect(() => { refresh(); }, [refresh]);
  useEffect(() => {
    const t = setInterval(refreshVisible, pollMs(liveStatus));
    return () => clearInterval(t);
  }, [refreshVisible, liveStatus]);

  // The owner's queue, in the order Home shows it: what "Review next" on a ticket points into.
  const queue = rankForOwner((cardsFor === project ? cards : []).filter((c) => laneOf(c, columns) === "you"));
  const needYou = queue.length;
  const queueRef = useRef(queue);
  queueRef.current = queue;

  // A lease that runs out changes nothing in the database, so nothing notifies: look again just after the earliest one ends
  // (never sooner than 5 s from now; once per distinct end time).
  const earliestLease = useMemo(() => {
    let min: string | null = null;
    for (const c of cardsFor === project ? cards : []) {
      if (c.working && (min === null || Date.parse(c.working.until) < Date.parse(min))) min = c.working.until;
    }
    return min;
  }, [cards, cardsFor, project]);
  useEffect(() => {
    if (!earliestLease) return;
    const t = setTimeout(refreshVisible, Math.max(LEASE_FLOOR_MS, Date.parse(earliestLease) + LEASE_GRACE_MS - serverNow()));
    return () => clearTimeout(t);
  }, [earliestLease, refreshVisible]);

  // A quota that comes back (or a probe that becomes due) changes nothing in the database until a worker acts, so nothing
  // notifies: look again just after the earliest "next try" of a waiting card (never sooner than 5 s; once per distinct time).
  const earliestTry = useMemo(() => {
    let min: string | null = null;
    for (const c of cardsFor === project ? cards : []) {
      const at = c.wait?.reason === "quota" ? c.wait.nextTryAt : null;
      if (at && (min === null || Date.parse(at) < Date.parse(min))) min = at;
    }
    return min;
  }, [cards, cardsFor, project]);
  useEffect(() => {
    if (!earliestTry) return;
    const t = setTimeout(refreshVisible, Math.max(LEASE_FLOOR_MS, Date.parse(earliestTry) + LEASE_GRACE_MS - serverNow()));
    return () => clearTimeout(t);
  }, [earliestTry, refreshVisible]);

  // Cards that newly need the owner are announced (politely, together). Silent on the first read of a project, on reorders,
  // removals and lease renewals (the ids in the "you" lane didn't change), and for a card the owner just decided on this tab.
  const [announcement, setAnnouncement] = useState("");
  const baseline = useRef<{ project: string; ids: Set<string> } | null>(null);
  const decidedHere = useRef(new Map<string, number>()); // card id -> first list read that started after the decision
  const pendingNew = useRef(new Map<string, string>());
  const announceTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  const clearTimer = useRef<ReturnType<typeof setTimeout>>(undefined);
  useEffect(() => {
    if (!project || cardsFor !== project || columns.length === 0) return;
    const now = new Set(queueRef.current.map((c) => c.id));
    const base = baseline.current;
    const own = decidedHere.current;
    // A card whose decision is being sent from this tab is held back: it stays out of the baseline, so if the send is refused
    // and the card really did arrive it is announced then; if the decision is recorded it is `own` and never announced.
    const sending = sendingHere.current;
    if (base && base.project === project) {
      for (const c of queueRef.current) if (!base.ids.has(c.id) && !own.has(c.id) && !sending.has(c.id)) pendingNew.current.set(c.id, c.title);
      if (pendingNew.current.size > 0) {
        clearTimeout(announceTimer.current);
        announceTimer.current = setTimeout(() => {
          // Whatever is still waiting on the owner when the merge window ends.
          const still = new Set(queueRef.current.map((c) => c.id));
          const items = [...pendingNew.current].filter(([id]) => still.has(id));
          pendingNew.current.clear();
          if (items.length === 0) return;
          setAnnouncement(items.length === 1 ? `1 more card needs you: #${items[0][0]} ${items[0][1]}.` : `${items.length} more cards need you.`);
          clearTimeout(clearTimer.current);
          clearTimer.current = setTimeout(() => setAnnouncement(""), ANNOUNCE_CLEAR_MS);
        }, ANNOUNCE_MERGE_MS);
      }
    } else {
      pendingNew.current.clear();
    }
    for (const [id, from] of own) if (from <= listApplied.current) own.delete(id);
    for (const id of sending) now.delete(id);
    baseline.current = { project, ids: now };
  }, [cards, cardsFor, columns, project]);
  useEffect(() => () => { clearTimeout(announceTimer.current); clearTimeout(clearTimer.current); }, []);
  // The owner's own decision on a card: held back from the moment the send starts (the stream or a poll can show the card's
  // new place before the answer arrives); recorded = the reads that follow never announce it; refused or failed = released
  // and reconciled, so a card that really did arrive is announced.
  const sendingHere = useRef(new Set<string>());
  const sendPhase = useCallback((id: string, phase: "start" | "failed") => {
    if (phase === "start") { sendingHere.current.add(id); return; }
    sendingHere.current.delete(id);
    refresh();
  }, [refresh]);
  const decided = useCallback((id: string) => {
    sendingHere.current.delete(id);
    decidedHere.current.set(id, listStarted.current + 1);
    refresh();
  }, [refresh]);

  // The worker registry (display only): one read loop for the top bar and the Workers screen.
  const workersRes = useWorkersResource(project, live, setError);
  const workersSummary = useMemo(() => {
    if (!project || !workersRes.loaded || !workersRes.info) return null;
    // The server's status, never the page's own guess: heartbeats are silent, so the page asks again instead (workersResource).
    const running = workersRes.info.workers.filter((w) => w.status === "running").length;
    const stopping = workersRes.info.workers.filter((w) => w.status === "stopping").length;
    const list = cardsFor === project ? cards : [];
    // Cards wait for an agent and nobody is working on one: the warning. Any card being worked on means a worker is alive.
    const waiting = list.some((c) => laneOf(c, columns) === "queued") && !list.some((c) => c.working);
    return { running, stopping, warn: running === 0 && waiting };
  }, [project, workersRes.loaded, workersRes.info, cards, cardsFor, columns]);

  // Not live for a while: say so quietly, in the top bar.
  const [offline, setOffline] = useState(false);
  useEffect(() => {
    if (liveStatus === "live") { setOffline(false); return; }
    const t = setTimeout(() => setOffline(true), OFFLINE_NOTE_MS);
    return () => clearTimeout(t);
  }, [liveStatus]);

  return (
    <LiveScope value={live}>
    <div className="shell">
      <TopBar live={liveStatus} liveOffNote={offline} projects={projects} project={project} needYou={project && cardsFor === project ? needYou : null} user={user} workers={workersSummary} />

      {/* Polite, merged, never a status role: existing status locators can't match it. */}
      <div className="visually-hidden" aria-live="polite" aria-atomic="true" data-testid="live-announcer">{announcement}</div>
      <div className="list-retry" aria-live="polite" data-testid="list-retry">{listFailed ? "Can't reach the board. Retrying…" : null}</div>

      {error && (
        <p className="banner error" role="alert">
          {error} <button onClick={() => location.reload()}>Reload</button>
        </p>
      )}

      <main>
        {projects === null && !error && <p className="quiet">Loading…</p>}
        {projects?.length === 0 && <FirstProject onCreated={(p) => { setProjects([p]); go(p.id); }} />}
        {project && route.workers && <Workers project={project} res={workersRes} focusHeading={navigated.current} />}
        {project && !route.workers && !route.card && cardsFor !== project && !error && <p className="quiet">Loading…</p>}
        {project && !route.workers && !route.card && cardsFor === project && (
          <Home project={project} columns={columns} cards={cards} onChanged={refresh} />
        )}
        {project && !route.workers && route.card && (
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
              onChanged={() => decided(route.card!)} onSend={(phase) => sendPhase(route.card!, phase)} onLayout={setLayout} />
          </div>
        )}
      </main>
    </div>
    </LiveScope>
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
