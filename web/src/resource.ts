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
 * What a response that arrives now should resolve to, or null when it is current and must be applied.
 * - false: the component is gone, or the epoch changed since the request started (an owner decision was submitted).
 * - true: a newer read of the same epoch was already applied as a success (superseded, not failed).
 * - false: a newer read of the same epoch was applied, but as a failure.
 */
export function droppedVerdict(s: {
  alive: boolean; myEpoch: number; epoch: number; mine: number; applied: number; appliedOkEpoch: number | null;
}): boolean | null {
  if (!s.alive || s.myEpoch !== s.epoch) return false;
  if (s.mine < s.applied) return s.appliedOkEpoch === s.myEpoch;
  return null;
}

/**
 * Loads one resource. Every fetch gets a sequence number and a response older than the newest one
 * already applied is dropped. A response to a request started before the shared `epoch` was bumped
 * (an owner decision was submitted) is dropped too, so a slow poll can't bring a decided form back.
 */
export function useResource<T>(fetcher: () => Promise<T>, epoch: MutableRefObject<number>) {
  const [res, setRes] = useState<Res<T>>({ status: "loading" });
  const started = useRef(0);
  const applied = useRef(0);
  // The epoch of the newest applied response when it was a success (null when it was a failure or nothing is applied yet).
  const appliedOkEpoch = useRef<number | null>(null);
  const alive = useRef(true);
  useEffect(() => {
    alive.current = true;
    return () => { alive.current = false; };
  }, []);

  /**
   * Resolves true when this request's data was applied as a success, or was superseded by a newer read of the same epoch
   * that was applied as a success (the page already shows data at least as fresh); false when it failed, or was dropped
   * because the epoch changed (a decision was submitted since) or the component is gone.
   */
  const reload = useCallback((): Promise<boolean> => {
    const mine = ++started.current;
    const myEpoch = epoch.current;
    const dropped = () => droppedVerdict({
      alive: alive.current, myEpoch, epoch: epoch.current, mine, applied: applied.current, appliedOkEpoch: appliedOkEpoch.current,
    });
    return fetcher().then(
      (data) => {
        const d = dropped();
        if (d !== null) return d;
        applied.current = mine;
        appliedOkEpoch.current = myEpoch;
        setRes({ status: "ok", data });
        return true;
      },
      (e: Error) => {
        // A failed read that a newer success already replaced is a drop, not a failure to report.
        const d = dropped();
        if (d !== null) return d;
        applied.current = mine;
        appliedOkEpoch.current = null;
        setRes((prev) => ({ status: "failed", error: e.message, code: e instanceof ApiError ? e.status : undefined, last: dataOf(prev) }));
        return false;
      },
    );
  }, [fetcher, epoch]);

  return { res, reload };
}
