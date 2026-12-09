import { useSyncExternalStore } from "react";
import { serverNow } from "./serverTime";

// One shared timer, aligned to the minute, for every elapsed-time label on the page. A component that calls
// `useMinuteClock()` re-renders once a minute and reads the time it should show from the returned value.
// Elapsed text is never put in a live region, so this never announces anything.

const listeners = new Set<() => void>();
let timer: ReturnType<typeof setTimeout> | undefined;
let minute = Math.floor(serverNow() / 60_000);

function schedule() {
  const now = serverNow();
  timer = setTimeout(() => {
    minute = Math.floor(serverNow() / 60_000);
    listeners.forEach((l) => l());
    if (listeners.size > 0) schedule();
    else timer = undefined;
  }, 60_000 - (now % 60_000) + 50);
}

function subscribe(listener: () => void) {
  listeners.add(listener);
  if (timer === undefined) {
    minute = Math.floor(serverNow() / 60_000);
    schedule();
  }
  return () => {
    listeners.delete(listener);
    if (listeners.size === 0 && timer !== undefined) {
      clearTimeout(timer);
      timer = undefined;
    }
  };
}

/** Server time in ms, refreshed once a minute (on the minute). */
export function useMinuteClock(): number {
  useSyncExternalStore(subscribe, () => minute);
  return serverNow();
}
