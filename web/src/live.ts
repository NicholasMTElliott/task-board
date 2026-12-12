import { createContext, createElement, useCallback, useContext, useEffect, useMemo, useRef, useState, type ReactNode } from "react";
import { noteServerTime } from "./serverTime";

// The live stream: `GET /api/projects/{p}/live` (Server-Sent Events) says which cards changed; pages refetch through the
// normal API. A tab trusts the stream only from a `hello` until the next error, and polls whenever it isn't confirmed.
//
//   status  "off"         no stream and none will be tried (kill switch, or the API has none/disabled): poll every 10 s
//           "connecting"  a stream is being opened or re-opened (or this tab closed it while hidden): poll every 10 s
//           "live"        a `hello` arrived and nothing has gone wrong since: poll every 60 s as a safety net
//           "down"        the server's listener is down, or the stream kept failing (backoff): poll every 10 s
//
// Only the frame type and card ids are read from frames; no text from a frame is ever shown.

export type LiveStatus = "off" | "connecting" | "live" | "down";

/** What a stream frame can tell a page: which cards changed (`list` = the card list may differ, `detail` = only the card's detail) or "reload everything". */
export type LiveEvent = { type: "change"; list: string[]; detail: string[]; workers: boolean; quota: boolean } | { type: "reset" };

export type LiveApi = {
  status: LiveStatus;
  /** Calls `fn` for every change event until the returned function is called. A `reset` follows every `hello`. Nothing is delivered while the tab is hidden (it reconciles when it shows again). */
  subscribe: (fn: (e: LiveEvent) => void) => () => void;
};

const noop = () => {};
const OFF: LiveApi = { status: "off", subscribe: () => noop };

const LiveContext = createContext<LiveApi>(OFF);

/** Settings key; "off" turns the stream off in this browser (tests that drive the 10 s poll with a fake clock set it). */
export const LIVE_KILL_KEY = "aiboard:live";

/** True when this browser has live updates switched off. A blocked or missing localStorage counts as "not switched off". */
export function liveKilled(): boolean {
  try {
    return localStorage.getItem(LIVE_KILL_KEY) === "off";
  } catch {
    return false;
  }
}

/** Safety-net poll interval for a status: slow only while a confirmed stream is delivering changes. */
export const pollMs = (status: LiveStatus) => (status === "live" ? 60_000 : 10_000);

const HIDDEN_CLOSE_MS = 30_000;
const DEFAULT_HEARTBEAT_MS = 25_000;
const WATCHDOG_FACTOR = 2.5;
const MAX_FAILURES = 5;
const BACKOFF_FIRST_MS = 30_000;
const BACKOFF_MAX_MS = 300_000;
const PROBE_TIMEOUT_MS = 10_000;

const ids = (v: unknown): string[] => (Array.isArray(v) ? v.filter((x): x is string => typeof x === "string") : []);

/**
 * Opens and keeps the stream for `project` (one per visible tab) and reports its status. Closed after 30 s hidden; a
 * frame that arrives while hidden only marks the tab dirty, and showing it again reconciles once. No frame for 2.5
 * heartbeats closes and recreates the stream. Five failures in a row (or a stream the browser gave up on) stop the
 * stream: status "down", then a new try after 30 s, doubling to 5 min. A 404 means the stream is disabled or the project is gone: "off".
 */
export function useLiveStream(project: string | undefined): LiveApi {
  const [status, setStatus] = useState<LiveStatus>(() => (liveKilled() ? "off" : "connecting"));
  const listeners = useRef(new Set<(e: LiveEvent) => void>());
  const subscribe = useCallback((fn: (e: LiveEvent) => void) => {
    listeners.current.add(fn);
    return () => { listeners.current.delete(fn); };
  }, []);

  useEffect(() => {
    if (!project) return;
    if (liveKilled() || typeof EventSource === "undefined") { setStatus("off"); return; }

    const url = `/api/projects/${encodeURIComponent(project)}/live`;
    const emit = (e: LiveEvent) => listeners.current.forEach((fn) => fn(e));
    let es: EventSource | null = null;
    let stopped = false;       // cleanup ran, or the server said there is no stream: never open again
    let failures = 0;
    let backoffStep = 0;
    let heartbeatMs = DEFAULT_HEARTBEAT_MS;
    let dirty = false;         // a change arrived while this tab was hidden
    let watchdog: ReturnType<typeof setTimeout> | undefined;
    let hiddenTimer: ReturnType<typeof setTimeout> | undefined;
    let backoffTimer: ReturnType<typeof setTimeout> | undefined;
    let quiet = 0;             // silent-stream restarts in a row (only a heartbeat or a change clears it, not a `hello`)
    let probe: AbortController | undefined; // the status probe after giving up (open() waits for it)
    let probeDeadline: ReturnType<typeof setTimeout> | undefined;
    const hidden = () => document.visibilityState === "hidden";

    // A hidden tab fetches nothing: it remembers that something changed and reconciles when it shows again.
    const deliver = (e: LiveEvent) => {
      if (hidden()) dirty = true;
      else emit(e);
    };

    const closeStream = () => {
      clearTimeout(watchdog);
      es?.close();
      es = null;
    };
    const armWatchdog = () => {
      clearTimeout(watchdog);
      watchdog = setTimeout(() => {
        // The connection is open but silent: start over; the new `hello` reconciles. Repeated silence goes through the same
        // backoff as any other failure.
        closeStream();
        quiet++;
        if (quiet >= MAX_FAILURES) { void giveUp(); return; }
        setStatus("connecting");
        open();
      }, heartbeatMs * WATCHDOG_FACTOR);
    };
    /** A real frame from a healthy server (heartbeat, change, reset, down): the stream is not silent. */
    const heard = () => { quiet = 0; armWatchdog(); };

    const giveUp = async () => {
      closeStream();
      setStatus("down");
      // The browser doesn't say why it stopped. Ask once, within 10 s: 404 = disabled or gone (stop for good), anything else
      // (including no answer) = back off. The probe belongs to this effect: cleanup aborts it and open() waits for it.
      const ctl = new AbortController();
      probe = ctl;
      probeDeadline = setTimeout(() => ctl.abort(), PROBE_TIMEOUT_MS);
      let gone = false;
      try {
        const r = await fetch(url, { credentials: "same-origin", headers: { Accept: "text/event-stream" }, signal: ctl.signal });
        gone = r.status === 404;
      } catch { /* network down or no answer: back off like any other failure */ }
      ctl.abort();
      clearTimeout(probeDeadline);
      if (probe === ctl) probe = undefined;
      if (stopped) return;
      if (gone) {
        stopped = true; // terminal: not reopened by a visibility change either
        setStatus("off");
        return;
      }
      const delay = Math.min(BACKOFF_FIRST_MS * 2 ** backoffStep, BACKOFF_MAX_MS);
      backoffStep++;
      backoffTimer = setTimeout(() => {
        backoffTimer = undefined;
        failures = 0;
        quiet = 0;
        setStatus("connecting");
        open();
      }, delay);
    };

    function open() {
      if (stopped || es || hidden() || backoffTimer !== undefined || probe !== undefined) return;
      const source = new EventSource(url);
      es = source;
      armWatchdog();
      const json = (ev: Event): Record<string, unknown> => {
        try {
          const v = JSON.parse((ev as MessageEvent).data);
          return v && typeof v === "object" ? v : {};
        } catch {
          return {};
        }
      };
      source.addEventListener("hello", (ev) => {
        const d = json(ev);
        failures = 0;
        backoffStep = 0;
        if (typeof d.serverTime === "string") noteServerTime(d.serverTime);
        heartbeatMs = typeof d.heartbeat === "number" && d.heartbeat > 0 ? d.heartbeat * 1000 : DEFAULT_HEARTBEAT_MS;
        armWatchdog();
        setStatus(d.live === false ? "down" : "live");
        deliver({ type: "reset" }); // every hello reconciles fully: nothing is replayed
      });
      source.addEventListener("change", (ev) => {
        heard();
        const d = json(ev);
        // `quota`: a provider's quota state changed; the cards that wait for it start or stop waiting (P4-3).
        deliver({ type: "change", list: ids(d.list), detail: ids(d.detail), workers: d.workers === true, quota: d.quota === true });
      });
      source.addEventListener("reset", () => {
        heard();
        setStatus((s) => (s === "down" ? "live" : s)); // the server's listener is back
        deliver({ type: "reset" });
      });
      source.addEventListener("down", () => { heard(); setStatus("down"); });
      source.addEventListener("ping", heard);
      source.addEventListener("bye", () => { armWatchdog(); setStatus("connecting"); }); // the browser reconnects by itself
      source.onerror = () => {
        setStatus("connecting");
        failures++;
        if (source.readyState === EventSource.CLOSED || failures >= MAX_FAILURES) void giveUp();
      };
    }

    const onVisibility = () => {
      if (hidden()) {
        hiddenTimer = setTimeout(() => {
          if (stopped) return; // terminal "off" stays off
          closeStream();
          if (backoffTimer === undefined && probe === undefined) setStatus("connecting");
        }, HIDDEN_CLOSE_MS);
        return;
      }
      clearTimeout(hiddenTimer);
      open(); // a no-op when the stream is still open; a fresh `hello` reconciles when it was closed
      if (dirty) {
        dirty = false;
        emit({ type: "reset" });
      }
    };
    document.addEventListener("visibilitychange", onVisibility);

    setStatus("connecting");
    open();

    return () => {
      stopped = true;
      document.removeEventListener("visibilitychange", onVisibility);
      clearTimeout(hiddenTimer);
      clearTimeout(backoffTimer);
      clearTimeout(probeDeadline);
      probe?.abort();
      closeStream();
    };
  }, [project]);

  return useMemo(() => ({ status, subscribe }), [status, subscribe]);
}

/** Makes `value` the live API for everything below. */
export function LiveScope({ value, children }: { value: LiveApi; children: ReactNode }) {
  return createElement(LiveContext.Provider, { value }, children);
}

export const useLive = (): LiveApi => useContext(LiveContext);
