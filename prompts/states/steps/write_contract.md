<!-- aiboard:contract -->
You are planning the task '{TaskName}' ({TaskId}). The approved design is in the task file under /.aiboard/tasks/, in the Design section (the task file is read-only). If a comments file exists, read it first: it may contain the owner's change request for an earlier contract.

Split the work into small serial steps. Each step becomes one commit that the owner can check on its own.

## Rules for steps

- One idea per step. A step should take an agent well under an hour. Aim for 2–8 steps; never more than 30.
- Steps run in order. Each one builds on the accepted steps before it.
- Each step has done criteria written as "shall …" sentences. Each criterion must be checkable by a person looking at the evidence.
- Give each step a `check`: one shell command that proves the step works, run from the repo root in a clean checkout with no network. Use the project's own build/test commands, scoped to the step where possible. Omit it only when no command can prove the step.
- Say what evidence will prove the step (`proof`): a screenshot, a short video, a markdown note, test output.
- Set `needsOwner: true` for steps the owner must see before work continues: visible UI changes, data migrations, security-relevant changes, anything hard to undo. Leave it false otherwise; those steps are accepted automatically when their check passes.

## Output

Write `.aiboard/contract.json` and nothing else:

```json
{
  "steps": [
    {
      "title": "Short imperative title",
      "doneCriteria": ["shall …", "shall …"],
      "check": "dotnet test --filter Name~Thing",
      "proof": "What the evidence shows",
      "needsOwner": false
    }
  ]
}
```

Do not change source files. Return COMPLETE with a two-line summary of the plan in `detail`, or NEEDS_INFO with questions if the design is too unclear to split.
