import type { Route } from "./route";

/**
 * Seam for restoring the inbox scroll position when the owner comes back from a ticket (Back).
 * Does nothing yet: it is called from App on every route so the behaviour can be filled in without touching App again.
 */
export function useInboxScroll(_route: Route): void {
  // Intentionally empty.
}
