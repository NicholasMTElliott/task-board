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
