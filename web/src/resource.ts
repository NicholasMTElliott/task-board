import { useCallback, useEffect, useRef, useState, type MutableRefObject } from "react";
import { ApiError } from "./api";

// A loaded thing with an honest state. Nothing is guessed while it loads or after it fails:
// `failed` keeps the last good data (`last`) so a form the owner is typing in stays put.
// `code` is the HTTP status when the server answered (404 = not there), undefined for network failures.

export type Res<T> =
  | { status: "loading" }
  | { status: "ok"; data: T }
  | { status: "failed"; error: string; code?: number; last?: T };

/** The data to show: the current data, else the last good data, else nothing. */
export const dataOf = <T,>(r: Res<T>): T | undefined =>
  r.status === "ok" ? r.data : r.status === "failed" ? r.last : undefined;

/**
 * Loads one resource. Every fetch gets a sequence number and a response older than the newest one
 * already applied is dropped. A response to a request started before the shared `epoch` was bumped
 * (an owner decision was submitted) is dropped too, so a slow poll can't bring a decided form back.
 */
export function useResource<T>(fetcher: () => Promise<T>, epoch: MutableRefObject<number>) {
  const [res, setRes] = useState<Res<T>>({ status: "loading" });
  const started = useRef(0);
  const applied = useRef(0);
  const alive = useRef(true);
  useEffect(() => {
    alive.current = true;
    return () => { alive.current = false; };
  }, []);

  /** Resolves true when this request's data was applied as a success; false when it failed or was dropped as stale. */
  const reload = useCallback((): Promise<boolean> => {
    const mine = ++started.current;
    const myEpoch = epoch.current;
    const stale = () => !alive.current || myEpoch !== epoch.current || mine < applied.current;
    return fetcher().then(
      (data) => {
        if (stale()) return false;
        applied.current = mine;
        setRes({ status: "ok", data });
        return true;
      },
      (e: Error) => {
        if (stale()) return false;
        applied.current = mine;
        setRes((prev) => ({ status: "failed", error: e.message, code: e instanceof ApiError ? e.status : undefined, last: dataOf(prev) }));
        return false;
      },
    );
  }, [fetcher, epoch]);

  return { res, reload };
}
