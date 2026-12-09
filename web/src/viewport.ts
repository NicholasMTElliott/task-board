import { useState } from "react";

/** A phone in portrait (the same 40rem breakpoint the stylesheets use), or a coarse-pointer device that is short (a phone in landscape). */
export const FOCUS_QUERY = "(max-width: 40rem), (pointer: coarse) and (max-height: 30rem)";

export const matchesFocusLayout = () => typeof matchMedia === "function" && matchMedia(FOCUS_QUERY).matches;

/**
 * Whether this screen gets the Focus layout. Read once when the ticket opens and never again: turning the phone or opening
 * the keyboard must not swap the page under the owner while they type.
 */
export function useFocusLayout(): boolean {
  const [phone] = useState(matchesFocusLayout);
  return phone;
}

/** A screen wide enough for the inbox pane (20rem) beside a decision (up to 44rem) inside the 72rem shell. */
export const SPLIT_QUERY = "(min-width: 64rem)";

export const matchesSplitLayout = () => typeof matchMedia === "function" && matchMedia(SPLIT_QUERY).matches;

/** What a ticket tells the app about the page it latched: "split" = inbox pane + Focus decision, "page" = the card's own page. */
export type TicketLayout = "split" | "page";

/**
 * TEMPORARY seam (removed when the split ships, UX3 slice 5): the split is off unless this browser opts in with
 * `localStorage["aiboard:split"] = "on"`. The e2e harness sets it to audit which desktop tests assume the full card.
 */
export const SPLIT_FLAG_KEY = "aiboard:split";

export function splitSeamOn(): boolean {
  try {
    return localStorage.getItem(SPLIT_FLAG_KEY) === "on";
  } catch {
    return false;
  }
}

/** Whether this screen gets the split. Read once when the ticket opens, like `useFocusLayout`. False until the seam is switched on. */
export function useSplitLayout(): boolean {
  const [wide] = useState(() => splitSeamOn() && matchesSplitLayout());
  return wide;
}
