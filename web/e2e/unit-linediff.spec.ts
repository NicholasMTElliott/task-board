import { test, expect } from "@playwright/test";
import { diffLines, foldUnchanged, MAX_CELLS } from "../src/lineDiff";

// Pure function tests: no browser, no server. Desktop project only (phone projects grep @phone).

test.describe("lineDiff", () => {
  test("identical text is one unchanged run", () => {
    expect(diffLines("a\nb", "a\nb")).toEqual([{ kind: "same", lines: ["a", "b"] }]);
  });

  test("an added line and a removed line are marked in order", () => {
    expect(diffLines("a\nb\nc", "a\nx\nb\nc")).toEqual([
      { kind: "same", lines: ["a"] }, { kind: "add", lines: ["x"] }, { kind: "same", lines: ["b", "c"] },
    ]);
    expect(diffLines("a\nb\nc", "a\nc")).toEqual([
      { kind: "same", lines: ["a"] }, { kind: "del", lines: ["b"] }, { kind: "same", lines: ["c"] },
    ]);
  });

  test("a replaced line is a removal then an addition", () => {
    expect(diffLines("a\nold\nc", "a\nnew\nc")).toEqual([
      { kind: "same", lines: ["a"] }, { kind: "del", lines: ["old"] }, { kind: "add", lines: ["new"] }, { kind: "same", lines: ["c"] },
    ]);
  });

  test("empty on either side", () => {
    expect(diffLines("", "a")).toEqual([{ kind: "add", lines: ["a"] }]);
    expect(diffLines("a", "")).toEqual([{ kind: "del", lines: ["a"] }]);
    expect(diffLines("", "")).toEqual([]);
  });

  test("a small edit in a long text is cheap: the shared start and end are stripped first", () => {
    const lines = Array.from({ length: 5000 }, (_, i) => `line ${i}`);
    const edited = [...lines];
    edited[2500] = "changed";
    const runs = diffLines(lines.join("\n"), edited.join("\n"));
    expect(runs).not.toBeNull();
    expect(runs!.filter((r) => r.kind !== "same")).toEqual([{ kind: "del", lines: ["line 2500"] }, { kind: "add", lines: ["changed"] }]);
  });

  test("a changed middle that is too large gives up (null)", () => {
    const n = Math.ceil(Math.sqrt(MAX_CELLS)) + 10;
    const a = Array.from({ length: n }, (_, i) => `a${i}`).join("\n");
    const b = Array.from({ length: n }, (_, i) => `b${i}`).join("\n");
    expect(diffLines(a, b)).toBeNull();
  });

  test("long unchanged runs fold to two lines of context", () => {
    const lines = Array.from({ length: 20 }, (_, i) => `l${i}`);
    const edited = [...lines];
    edited[10] = "X";
    const folded = foldUnchanged(diffLines(lines.join("\n"), edited.join("\n"))!);
    expect(folded[0]).toEqual({ kind: "fold", count: 8 });
    expect(folded[1]).toEqual({ kind: "same", lines: ["l8", "l9"] });
    expect(folded.at(-1)).toEqual({ kind: "fold", count: 7 });
  });

  test("markup in lines is just text", () => {
    expect(diffLines("<b>a</b>", "<script>x</script>")).toEqual([
      { kind: "del", lines: ["<b>a</b>"] }, { kind: "add", lines: ["<script>x</script>"] },
    ]);
  });
});
