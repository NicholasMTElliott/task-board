import { useEffect, useLayoutEffect, useRef } from "react";
import type { Route } from "./route";

// Browser Back from a ticket lands on the inbox where the owner left it. The browser's own restoration runs before
// the page has its content, so it is switched off and the position is restored here, once Home has rendered.
//
// Each history entry is tagged with an index through history.replaceState({idx}) the first time it is shown, and its
// scroll position is kept under that index. `popstate` fires before `hashchange` (which is what moves App's route):
//   - a popstate to a tagged entry is Back/Forward: that entry's position is restored when its page renders;
//   - a popstate to an untagged entry is a link or a typed address: the new page starts at the top;
//   - a popstate that does not change the entry (the evidence viewer's own history entry, state {viewer:true}) is ignored.
// Only Home (no card, not the New card page) is restored; other pages start at the top as before.

const isHome = (r: Route) => !r.card && !r.isNew;

/** `homeReady`: the Home list of the route's project is rendered (not the loading placeholder). */
export function useInboxScroll(route: Route, homeReady: boolean): void {
  const positions = useRef(new Map<number, number>());
  const current = useRef<number | undefined>(undefined); // index of the entry on screen
  const y = useRef(0); // its latest scroll position
  const next = useRef(Date.now()); // not 0: a reload keeps the tags of older entries, so new ones must not collide
  const pending = useRef<number | null>(null); // where the page that is about to render should scroll to
  const hash = useRef(location.hash);

  useEffect(() => {
    const prior = history.scrollRestoration;
    history.scrollRestoration = "manual";
    // Every scroll is kept under the entry on screen, so a page left by a link (no popstate) still has its position: the scroll
    // a shorter next page causes is filed under that next page's entry.
    const onScroll = () => {
      // A page too short to scroll reports 0 because the browser clamped it, not because the owner was at the top: not a position.
      if (scrollY === 0 && document.documentElement.scrollHeight <= innerHeight + 1) return;
      y.current = scrollY;
      if (current.current !== undefined) positions.current.set(current.current, scrollY);
    };
    const onPop = () => {
      const state = history.state as { idx?: number; viewer?: boolean } | null;
      if (state?.viewer) return; // forward into the viewer entry (it is pushed, so this does not normally fire)
      if (location.hash === hash.current && state?.idx === current.current) return; // same entry: the viewer closing
      // The page is still the one being left (the next one hasn't rendered), so its real scroll position beats the last
      // scroll event, which may not have been delivered yet.
      const here = document.documentElement.scrollHeight > innerHeight + 1 ? scrollY : y.current;
      if (current.current !== undefined) positions.current.set(current.current, here);
      pending.current = state?.idx !== undefined ? positions.current.get(state.idx) ?? 0 : 0;
    };
    addEventListener("scroll", onScroll, { passive: true });
    addEventListener("popstate", onPop);
    return () => {
      removeEventListener("scroll", onScroll);
      removeEventListener("popstate", onPop);
      history.scrollRestoration = prior;
    };
  }, []);

  // After each route renders: tag a new entry, then scroll to the position decided in popstate.
  useLayoutEffect(() => {
    hash.current = location.hash;
    const state = history.state as { idx?: number; viewer?: boolean } | null;
    if (!state?.viewer) {
      if (state?.idx === undefined) history.replaceState({ ...(state ?? {}), idx: ++next.current }, "");
      current.current = (history.state as { idx: number }).idx;
    }
    if (pending.current !== null) {
      if (!isHome(route)) {
        scrollTo(0, 0);
        pending.current = null;
      } else if (homeReady) {
        // Only once this project's list is on screen: on the loading placeholder there is nothing to scroll to.
        scrollTo(0, pending.current);
        pending.current = null;
      }
    }
    y.current = scrollY;
  }, [route, homeReady]);
}
