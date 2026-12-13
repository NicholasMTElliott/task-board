import "./workers.css";
import type { CapabilityWait, ResourceWait } from "./api";
import { missingPhrase, resourceTag } from "./board";

/**
 * Why a card sits in an agent column with nobody picking it up (P4-2): no running worker can run it. Says what the closest
 * running worker lacks, in plain words, and what to do. Nothing for the owner to decide on the card, so there is no form; the one
 * link goes to the Workers page, which shows what each worker can run. Requirement names are owner data: plain text only.
 */
export function WaitNote({ wait, project }: { wait: CapabilityWait; project: string }) {
  const lacks = missingPhrase(wait.missing);
  return (
    <section className="decide wait-note" aria-label="Waiting for a worker" data-testid="wait-note">
      <p className="wait-note-head">Waiting for a worker with {lacks}.</p>
      <p className="wait-note-body">
        Running workers: {wait.workers}. {wait.workers === 1 ? "None of them has" : "The closest one still lacks"}: {lacks}.
        {" "}Start a worker that does, or change <code>requires</code> in the workflow.
      </p>
      <p className="wait-note-link"><a href={`#/p/${encodeURIComponent(project)}/workers`}>What each worker can run</a></p>
    </section>
  );
}

/**
 * Why a card sits in an agent column with nobody picking it up (P4-4): the slot it needs first is full, or the GPU is in use
 * outside the board. Names the cards of this project that hold the slots (up to three, as links to those cards) and counts the
 * rest; another project's cards are never named. Titles and reasons are owner and host data: plain text. Nothing to decide here.
 */
export function ResourceWaitNote({ wait, project }: { wait: ResourceWait; project: string }) {
  const r = wait.resource;
  const what = resourceTag(wait);
  return (
    <section className="decide wait-note" aria-label="Waiting for a free slot" data-testid="wait-note-resource">
      <p className="wait-note-head">{what}.</p>
      {r.external ? (
        <p className="wait-note-body">
          Something outside the board is using it{r.externalDetail ? `: ${r.externalDetail}` : ""}. The card starts by itself when it is free again.
          {r.externalReason === "hold-file" && <> A hold file (<code>gpu-hold</code>) says so; delete it when you are done.</>}
        </p>
      ) : (
        <p className="wait-note-body">
          {r.held} of {r.capacity} are taken. The card starts by itself as soon as one is free; nothing needs doing.
        </p>
      )}
      {(r.heldBy.length > 0 || r.otherHolders > 0) && (
        <div className="wait-note-holders" data-testid="wait-note-holders">
          <p className="wait-note-label">Held by</p>
          <ul>
            {r.heldBy.map((h) => (
              <li key={h.cardId}><a href={`#/p/${encodeURIComponent(project)}/c/${encodeURIComponent(h.cardId)}`}>#{h.cardId} {h.title}</a></li>
            ))}
            {r.otherHolders > 0 && <li>{r.otherHolders} more (other cards or other projects)</li>}
          </ul>
        </div>
      )}
      <p className="wait-note-link"><a href={`#/p/${encodeURIComponent(project)}/workers`}>Shared slots on the Workers page</a></p>
    </section>
  );
}
