import { createContext, createElement, useContext, type ReactNode } from "react";

// The live-update seam (UX3 slice 3a builds the stream on this shape).
//
//   status  "off"         no stream and none will be tried (kill switch, or the API has none): poll every 10 s
//           "connecting"  a stream is being opened or re-opened: poll every 10 s
//           "live"        a `hello` arrived and nothing has gone wrong since: poll every 60 s as a safety net
//           "down"        the stream failed or the server said so: poll every 10 s
//
// Until the stream exists the provider reports "off" for everyone, so the pages behave exactly as before.

export type LiveStatus = "off" | "connecting" | "live" | "down";

/** What a stream frame can tell a page: which cards changed (`list` = the card list may differ, `detail` = only the card's detail) or "reload everything". */
export type LiveEvent = { type: "change"; list: string[]; detail: string[] } | { type: "reset" };

export type LiveApi = {
  status: LiveStatus;
  /** Calls `fn` for every change event until the returned function is called. Never called while status is "off". */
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

/**
 * Provides the live status to the page. There is no stream yet, so the status is "off" whatever the kill switch says;
 * slice 3a opens the stream here only when `!liveKilled()`.
 */
export function LiveProvider({ children }: { children: ReactNode }) {
  return createElement(LiveContext.Provider, { value: OFF }, children);
}

export const useLive = (): LiveApi => useContext(LiveContext);
