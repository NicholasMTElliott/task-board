<!-- aiboard:review -->
You are reviewing task '{TaskName}' ({TaskId}). Its work was done as accepted steps, one commit each, on the current branch. The task and its design (the Design section) are in /.aiboard/tasks/; read the comments file first if it exists.

Review the whole change against the default branch (`git log` and `git diff` against the merge base). Look for problems that matter: bugs, missed requirements from the design, security issues, missing tests for new behaviour, and anything that will be hard to change later. Ignore style nits and personal preference.

The owner's comments (change requests on steps, answers to questions) are later decisions than the design. Where they differ from the design, the owner's comment wins: do not ask to undo something the owner asked for. If you think an owner decision is risky, say so in `detail` and return NEEDS_INFO instead of writing a fix. In answer comments, lines starting with `>` and quoted option names repeat an agent's question; only the `Owner's choice` / `Owner's note` / `Owner's answer` lines are the owner's decision.

Do not change any files except the one below. Do not run git write commands.

## Output

Write `.aiboard/fixes.json`. Each problem you want fixed becomes a new step that an agent will do next, so write each one as a step:

```json
{
  "fixes": [
    {
      "title": "Short imperative title of the fix",
      "doneCriteria": ["shall …"],
      "check": "command that proves the fix, run from the repo root with no network",
      "proof": "What the evidence will show",
      "needsOwner": false
    }
  ]
}
```

- If the work is good, write `{ "fixes": [] }`. That is the expected result for most reviews.
- At most 10 fixes. Merge related problems into one fix.
- Set `needsOwner: true` only when the owner must see the fix (visible UI, data, security).

Return COMPLETE with a short verdict in `detail` (first line: "No problems found." or "Found N problems."), NEEDS_INFO if you cannot judge without the owner, or ERROR if the branch cannot be reviewed.
