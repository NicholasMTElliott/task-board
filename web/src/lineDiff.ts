// Line diff for the section conflict compare. Pure: text in, runs out. The text is agent or owner
// text and stays plain text; this only decides which lines were added, removed or left alone.

export type DiffRun = { kind: "same" | "add" | "del"; lines: string[] };

/** Above this many cell comparisons (rows x rows after trimming the shared start and end) the diff is not attempted. */
export const MAX_CELLS = 4_000_000;

const split = (text: string): string[] => (text === "" ? [] : text.split("\n"));

function push(runs: DiffRun[], kind: DiffRun["kind"], line: string) {
  const last = runs[runs.length - 1];
  if (last && last.kind === kind) last.lines.push(line);
  else runs.push({ kind, lines: [line] });
}

/**
 * Runs that turn `from` into `to`, line by line. Shared first and last lines are stripped before the
 * comparison, so a small edit in a long text costs almost nothing. Returns null when the changed middle is too
 * large to compare (callers say "the whole text changed").
 */
export function diffLines(from: string, to: string): DiffRun[] | null {
  const a = split(from);
  const b = split(to);
  let start = 0;
  while (start < a.length && start < b.length && a[start] === b[start]) start++;
  let endA = a.length;
  let endB = b.length;
  while (endA > start && endB > start && a[endA - 1] === b[endB - 1]) { endA--; endB--; }

  const midA = a.slice(start, endA);
  const midB = b.slice(start, endB);
  if (midA.length * midB.length > MAX_CELLS) return null;

  const runs: DiffRun[] = [];
  for (let i = 0; i < start; i++) push(runs, "same", a[i]);

  // Longest common subsequence table over the changed middle.
  const n = midA.length;
  const m = midB.length;
  const w = m + 1;
  const t = new Uint32Array((n + 1) * w);
  for (let i = n - 1; i >= 0; i--) {
    for (let j = m - 1; j >= 0; j--) {
      t[i * w + j] = midA[i] === midB[j] ? t[(i + 1) * w + j + 1] + 1 : Math.max(t[(i + 1) * w + j], t[i * w + j + 1]);
    }
  }
  let i = 0;
  let j = 0;
  while (i < n && j < m) {
    if (midA[i] === midB[j]) { push(runs, "same", midA[i]); i++; j++; }
    else if (t[(i + 1) * w + j] >= t[i * w + j + 1]) { push(runs, "del", midA[i]); i++; }
    else { push(runs, "add", midB[j]); j++; }
  }
  while (i < n) push(runs, "del", midA[i++]);
  while (j < m) push(runs, "add", midB[j++]);

  for (let k = endA; k < a.length; k++) push(runs, "same", a[k]);
  return runs;
}

export type FoldedRun = DiffRun | { kind: "fold"; count: number };

/** Long unchanged runs shrink to `context` lines next to a change plus "N unchanged lines". */
export function foldUnchanged(runs: DiffRun[], context = 2): FoldedRun[] {
  const out: FoldedRun[] = [];
  runs.forEach((r, idx) => {
    if (r.kind !== "same" || r.lines.length <= context * 2 + 1) { out.push(r); return; }
    const first = idx === 0;
    const last = idx === runs.length - 1;
    const head = first ? 0 : context;
    const tail = last ? 0 : context;
    if (r.lines.length <= head + tail + 1) { out.push(r); return; }
    if (head) out.push({ kind: "same", lines: r.lines.slice(0, head) });
    out.push({ kind: "fold", count: r.lines.length - head - tail });
    if (tail) out.push({ kind: "same", lines: r.lines.slice(r.lines.length - tail) });
  });
  return out;
}

/** True when nothing differs. */
export const unchanged = (runs: DiffRun[]) => runs.every((r) => r.kind === "same");
