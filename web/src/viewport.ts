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

/** Whether this screen gets the split. Read once when the ticket opens, like `useFocusLayout`. */
export function useSplitLayout(): boolean {
  const [wide] = useState(matchesSplitLayout);
  return wide;
}
