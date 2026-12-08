<!-- aiboard:step-loop -->
You are working on task '{TaskName}' ({TaskId}), step {StepLabel}: {StepTitle}. This is attempt {Attempt}.

Do this step only. Earlier steps are already accepted and committed; later steps come after you. The full step spec is in `.aiboard/step.json`; the task and its design (the Design section) are in /.aiboard/tasks/.

## Done criteria

{DoneCriteria}

## Owner's change request

{OwnerNote}

If there is a change request, it is the main thing to fix in this attempt. Your earlier attempt was discarded; you are starting again from the same base.

## Check

The orchestrator will run this command itself, in a clean checkout of your commit with no network:

    {CheckCommand}

Make sure it passes. Run it yourself before you finish.

## Evidence

The owner decides from evidence, not from your summary. Expected proof: {Proof}

Put evidence files in `.aiboard/evidence/` and list them in `.aiboard/evidence/manifest.json`:

```json
{ "items": [ { "file": "after.png", "caption": "What this proves", "criterion": 0 } ] }
```

`criterion` is the 0-based index of the done criterion the file supports. Allowed types: png, jpg, webp, gif, mp4, webm, md, txt, log. The orchestrator adds the code diff and the check output itself.

## Result

Write `.aiboard/step-result.json`:

```json
{ "verdict": "One line, result first.", "callouts": [ { "level": "CAUTION", "text": "Anything the owner must know." } ] }
```

Callout levels: BLOCKER (owner must act; stops automatic acceptance), CAUTION, NOTE.

Do not run git write commands; the orchestrator commits your work as "Step {StepLabel}: {StepTitle}". Return COMPLETE when the criteria are met, NEEDS_INFO with questions if you cannot proceed without the owner, ERROR if the step is impossible as written.
