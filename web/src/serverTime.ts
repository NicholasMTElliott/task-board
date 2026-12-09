// Server time as this tab sees it. The offset comes from the `Date` header of every API response (one-second
// resolution, which is plenty for "12 min"), so elapsed times don't depend on the tab's clock being right
// and don't need a live stream.

let skewMs = 0;

/** Record the server's clock from a response's `Date` header. Ignores a missing or unreadable header. */
export function noteServerDate(header: string | null) {
  if (!header) return;
  const server = Date.parse(header);
  // The header is cut to whole seconds, so the real time is half a second later on average.
  if (!Number.isNaN(server)) skewMs = server + 500 - Date.now();
}

/** Record the server's clock from an ISO time with millisecond precision (the live stream's `hello`). Ignores an unreadable value. */
export function noteServerTime(iso: string) {
  const server = Date.parse(iso);
  if (!Number.isNaN(server)) skewMs = server - Date.now();
}

/** Now, in server time (ms since epoch). */
export const serverNow = () => Date.now() + skewMs;

/** The offset applied by `serverNow` (server minus this tab). */
export const serverSkewMs = () => skewMs;
