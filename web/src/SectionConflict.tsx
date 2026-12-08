import { useMemo } from "react";
import { diffLines, foldUnchanged } from "./lineDiff";

/** What is saved on the server now (the text the owner's draft conflicts with). */
export type LatestSection = { content: string; hash: string; updatedBy: string; updatedKind: "agent" | "owner"; updatedAt: string };

/**
 * "Latest saved": the saved text another writer changed, with the passages that differ from what the owner
 * opened marked in words (Added, Removed) as well as colour. Unchanged runs fold. All text is plain text.
 */
export function SectionConflict({ title, latest, baseContent, user }: {
  title: string; latest: LatestSection; baseContent: string; user: string;
}) {
  const runs = useMemo(() => {
    const d = diffLines(baseContent, latest.content.replace(/\n$/, ""));
    return d === null ? null : foldUnchanged(d);
  }, [baseContent, latest.content]);
  const by = latest.updatedKind === "owner"
    ? `Edited by ${latest.updatedBy === user ? "you" : latest.updatedBy}`
    : `Written by ${latest.updatedBy}`;
  const at = new Date(latest.updatedAt);
  const plain = runs !== null && runs.every((r) => r.kind === "same" || r.kind === "fold") ? "same" : null;

  return (
    <div className="conflict-latest" role="group" aria-labelledby={`latest-${title.replace(/\W+/g, "-")}`}>
      <h3 id={`latest-${title.replace(/\W+/g, "-")}`}>Latest saved</h3>
      <p className="section-meta">
        {by} · <time dateTime={latest.updatedAt}>{at.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" })}</time>
        . Changes since you opened {title}:
      </p>
      {runs === null ? (
        <>
          <p className="diff-note">The whole text changed.</p>
          <pre className="agent-text section-text">{latest.content}</pre>
        </>
      ) : plain ? (
        <p className="diff-note">The saved text reads the same as when you opened it.</p>
      ) : (
        <div className="diff">
          {runs.map((r, i) => {
            if (r.kind === "fold") return <p key={i} className="diff-fold">{r.count} unchanged {r.count === 1 ? "line" : "lines"}</p>;
            if (r.kind === "same") return <pre key={i} className="agent-text diff-same">{r.lines.join("\n")}</pre>;
            const word = r.kind === "add" ? "Added" : "Removed";
            return (
              <div key={i} className={`diff-run diff-${r.kind}`}>
                <span className="diff-word">{word}</span>
                {r.kind === "add"
                  ? <pre className="agent-text"><ins>{r.lines.join("\n")}</ins></pre>
                  : <pre className="agent-text"><del>{r.lines.join("\n")}</del></pre>}
              </div>
            );
          })}
        </div>
      )}
    </div>
  );
}
