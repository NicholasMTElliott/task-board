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
 * A worker's status now, from the server's answer plus the time since it arrived. The server derives "lost" on the database
 * clock; this keeps the page right between reads (a worker that went quiet turns "not responding" without waiting for the
 * next read). A stopped worker is never lost.
 */
export function statusNow(w: Worker, lostAfterSeconds: number, secondsSinceFetch: number): WorkerStatus {
  if (w.state === "stopped") return "stopped";
  if (w.status === "lost") return "lost";
  return w.secondsSinceSeen + Math.max(0, secondsSinceFetch) >= lostAfterSeconds ? "lost" : w.state;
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

  const soon = useRef<ReturnType<typeof setTimeout> | undefined>(undefined);
  const loadSoon = useCallback(() => {
    if (soon.current !== undefined) return;
    soon.current = setTimeout(() => { soon.current = undefined; visibleLoad(); }, SOON_MS);
  }, [visibleLoad]);
  useEffect(() => () => { clearTimeout(soon.current); soon.current = undefined; }, [loadSoon]);

  useEffect(() => { load(); }, [load]);
  useEffect(() => {
    const t = setInterval(visibleLoad, pollMs(live.status));
    return () => clearInterval(t);
  }, [visibleLoad, live.status]);
  const { subscribe } = live;
  useEffect(() => subscribe((e) => { if (e.type === "reset" || e.workers) loadSoon(); }), [subscribe, loadSoon]);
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
