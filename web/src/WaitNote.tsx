import "./workers.css";
import type { CapabilityWait } from "./api";
import { missingPhrase } from "./board";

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
