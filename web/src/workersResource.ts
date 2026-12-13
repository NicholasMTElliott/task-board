import { useCallback, useEffect, useRef, useState } from "react";
import { api, ApiError, type Worker, type WorkersInfo } from "./api";
import { pollMs, type LiveApi } from "./live";
import { serverNow } from "./serverTime";

/** What the Workers screen and the top bar read. One read loop per project, owned by App. */
export type WorkersRes = {
  /** The last good answer (kept while a later read fails); null before the first one. */
  info: WorkersInfo | null;
  /** Server time (ms) when `info` arrived: `secondsSinceSeen` and `secondsLeft` are as of this moment. */
  fetchedAt: number;
  /** The latest read failed (the last good answer, if any, is still shown). */
  failed: boolean;
  /** True once a read for THIS project has succeeded. */
  loaded: boolean;
  /** Reads again now (the Try again button). */
  reload: () => void;
};

export type WorkerStatus = Worker["status"];

/**
 * Milliseconds until a worker the server called running or stopping could have crossed the "not responding" line, if it has not
 * reported since the answer arrived; null when none can. Heartbeats send no message, so the page cannot know a worker is still
 * beating: it never decides "not responding" itself. At this time it asks the server (which reads the database clock) and keeps
 * the server's status until the answer comes. A worker that went quiet is therefore shown within a read of crossing the line,
 * and a healthy one never flaps.
 */
export function msUntilWorthAsking(workers: Worker[], lostAfterSeconds: number, secondsSinceFetch: number): number | null {
  let soonest: number | null = null;
  for (const w of workers) {
    if (w.state === "stopped" || w.status === "lost") continue;
    const ms = (lostAfterSeconds - w.secondsSinceSeen - Math.max(0, secondsSinceFetch)) * 1000;
    if (soonest === null || ms < soonest) soonest = ms;
  }
  return soonest === null ? null : Math.max(1000, soonest);
}

/** When the card a not-responding worker holds can be taken by another worker, as a sentence fragment. */
export function retryText(secondsLeftNow: number): string {
  if (secondsLeftNow <= 0) return "can be taken over now";
  if (secondsLeftNow <= 60) return "will be retried within a minute";
  return `will be retried in about ${Math.ceil(secondsLeftNow / 60)} min`;
}

const SOON_MS = 300;

/**
 * Reads `GET /workers` for the project: at once, again soon after a `workers` or `reset` stream event, and on a poll
 * (60 s while the stream is live, else 10 s). A read that was asked for another project, or is older than one already applied,
 * is dropped. While the tab is hidden nothing is read; one read runs when it shows again.
 */
export function useWorkersResource(project: string | undefined, live: LiveApi, onSignedOut?: (message: string) => void): WorkersRes {
  const [state, setState] = useState<{ project: string; info: WorkersInfo; fetchedAt: number } | null>(null);
  const [failed, setFailed] = useState(false);
  const started = useRef(0);
  const applied = useRef(0);
  const active = useRef(project);
  active.current = project;

  const load = useCallback(() => {
    if (!project) return;
    const mine = ++started.current;
    api.workers(project).then((info) => {
      if (active.current !== project || mine < applied.current) return;
      applied.current = mine;
      setState({ project, info, fetchedAt: serverNow() });
      setFailed(false);
    }).catch((e: Error) => {
      if (active.current !== project || mine < applied.current) return;
      applied.current = mine;
      if (e instanceof ApiError && e.status === 401) onSignedOut?.(e.message);
      setFailed(true);
    });
  }, [project, onSignedOut]);

  const missed = useRef(false);
  const visibleLoad = useCallback(() => {
    if (document.visibilityState !== "visible") { missed.current = true; return; }
    load();
  }, [load]);

  // At most one read a second, however many things ask: the first ask sets the deadline and later ones fold into it.
  const lastStart = useRef(0);
  const soon = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const loadSoon = useCallback(() => {
    if (soon.current !== undefined) return;
    soon.current = setTimeout(() => {
      soon.current = undefined;
      lastStart.current = Date.now();
      visibleLoad();
    }, Math.max(SOON_MS, 1000 - (Date.now() - lastStart.current)));
  }, [visibleLoad]);
  useEffect(() => () => { clearTimeout(soon.current); soon.current = undefined; }, [loadSoon]);

  useEffect(() => { load(); }, [load]);
  // Heartbeats are silent, so the page asks: at least every third of the "not responding" limit, even with a live stream.
  const lostAfterMs = (state?.info.lostAfterSeconds ?? 45) * 1000;
  useEffect(() => {
    const t = setInterval(visibleLoad, Math.min(pollMs(live.status), Math.max(1000, lostAfterMs / 3)));
    return () => clearInterval(t);
  }, [visibleLoad, live.status, lostAfterMs]);
  const { subscribe } = live;
  // A change in the card list can be a claim or a release (the card a worker holds), so it asks too.
  useEffect(() => subscribe((e) => { if (e.type === "reset" || e.workers || e.quota || e.list.length > 0) loadSoon(); }), [subscribe, loadSoon]);
  // When a worker the server called running could have crossed the line by now, ask; keep the server's status until it answers.
  useEffect(() => {
    if (!state) return;
    const ms = msUntilWorthAsking(state.info.workers, state.info.lostAfterSeconds, (serverNow() - state.fetchedAt) / 1000);
    if (ms === null) return;
    const t = setTimeout(loadSoon, ms);
    return () => clearTimeout(t);
  }, [state, loadSoon]);
  useEffect(() => {
    const onShow = () => {
      if (document.visibilityState === "visible" && missed.current) { missed.current = false; loadSoon(); }
    };
    document.addEventListener("visibilitychange", onShow);
    return () => document.removeEventListener("visibilitychange", onShow);
  }, [loadSoon]);

  const mine = state && state.project === project ? state : null;
  return { info: mine?.info ?? null, fetchedAt: mine?.fetchedAt ?? 0, failed, loaded: mine !== null, reload: load };
}
