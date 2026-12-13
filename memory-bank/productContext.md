# Product Context

## Why This Exists
Ticket toil (drafting designs, test plans, pushing cards along) goes to specialised AI agents; the human keeps review and approval.

## Problems It Solves
- Missing/informal designs → Senior Engineer agent writes structured plans.
- Ad-hoc QA → QA agent validates implementations.
- Stalled pipeline → agents drive transitions.
- Untrusted AI output → mandatory manual gates + automated gate checks.
- Unnoticed cross-ticket conflicts → review steps before and after design.
- Inconsistent sizing → calibration-based estimator agent.
- Stories without tasks → agents generate child task cards.
- Manual sequencing → dependencies block pickup until prerequisites are satisfied.

## Operator Flow (`workflow.classic.json`; step-loop flow: systemPatterns → Step loop)
1. Create a card in **Backlog**; write requirements; move to **Ready for Design**.
2. Run `pwsh scripts/start.ps1 -Workspace <repo>` (board + worker; QUICKSTART.md) or `aiboard --mode agent --card-id {N}` for one card.
3. Design: review related tickets → design → cross-ticket conflict review → estimate. Gate check, optional specialist reviews.
   Card → **Designed** with the estimate set; a parent story's estimate = sum of its children.
4. Operator approves: story (`type` story) → **Ready for Tasking**; task/bug → **Ready for Implementation**.
5. Tasking (stories): child tasks inherit priority, get best-guess estimates, land in **Ready for Design**; story estimate = sum.
   Story → **Waiting for Tasks**, done automatically when all children reach **Done**. Hard sequencing → `blockedBy`/`blocks` front matter.
6. Implementation: implement → code review (+ gate, optional reviews) → **Ready for Test**.
7. Test: QA → memory-bank documentation update (+ gate incl. doc check, optional reviews) → **Tested**.
8. Operator moves to **Approved**; the system merges and moves to **Done**.
- Agent needs info → card to the state's **Questions** column with the questions; operator answers and moves it back to re-trigger.
- Error → **Error** column with details.

## UX Goals
- The web board is the only interface the operator needs.
- All planning content lives on the card. The owner's brief stays apart from agent output (sections: design, reviews);
  the owner can edit a section on the web board, and only steps that read it re-run.
- Each step adds its own history entry (run-log event, one timeline with people's comments).
- Approval = moving the card to the next column.
- Blocked tickets stay visible in their column with a dependency note; the runner picks other work.
- Idle cost ≈ $0.
