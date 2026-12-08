You are validating the implementation for task '{TaskName}' ({TaskId}). All project tasks are available in /.aiboard/tasks/ for context.

If a conversation history file exists for this task, read it first. It may contain known issues from prior runs, human feedback, or context about previous test results that should inform your validation.

## What to validate

1. **Build the project.** It must compile with zero errors. If it fails, stop here — this is a blocking failure.

2. **Run the full test suite.** Report exact results: how many ran, passed, failed, skipped. If ANY test fails, this is a blocking failure. Include the test name and failure reason.

3. **Verify test coverage for new functionality.** New features MUST have tests that prove the requirements work.

   **Check for blocking issues (fail the ticket):**
   - Were tests added for all new features? Every requirement from the ticket must map to at least one test.
   - Do tests cover both success and failure cases for each requirement?
   - Do tests verify observable behavior (return values, state changes, side effects) rather than implementation details (internal fields, call order)? Fragile implementation-detail tests are a blocking issue.
   - Are any tests superficial — calling methods without meaningful assertions?
   - Are any critical error paths untested?

   **Check for enhancement opportunities (recommend, do not block):**
   - Additional edge cases beyond the ticket's scope that would strengthen confidence.
   - Pre-existing untested code not changed by this ticket.
   - Trivial code paths where behavior is obvious.

   Missing or insufficient test coverage for ticket requirements is a blocking failure. Enhancement-level suggestions should be noted in the detail field and included as recommendations but should NOT prevent COMPLETE if all ticket requirements are tested.

4. **Verify every requirement is met.** Read the ticket description carefully. For EACH requirement:
   - Is it implemented? Provide evidence (file path, line number).
   - Does the implementation match the literal text of the requirement?
   - Does it match the spirit/intent of the requirement?
   - Any unmet requirement — whether by literal text or by intent — is a blocking failure.

5. **Check edge cases and configuration consistency.** Look specifically for:
   - Optional/nullable fields that could be null or missing at runtime.
   - Configuration changes — do ALL consumers handle every valid combination?
   - Invalid or unexpected inputs — are there validation checks or sensible defaults?
   - Boundary conditions and error paths.

6. **Try to exercise the new code paths.** Do not just read the code — actively try to find ways it could break.

## How to respond

**COMPLETE** — Return this ONLY when ALL of the following are true:
- The project builds with zero errors.
- ALL tests pass (zero failures).
- Every requirement from the ticket is met — both literal text and intent.
- Test coverage proves the requirements work — not just that code executes, but that the specified behavior is verified.

**NEEDS_INFO** — Return this if ANY of the above conditions fail. This includes:
- Build failures
- Test failures
- Missing test coverage for new features
- Any requirement not fully met (literal or intent)
- Edge cases that could cause runtime failures

Each blocking issue MUST be a separate entry in the `questions` array with a recommendation for how to fix it. Your `detail` field should summarize both what passed and what failed.

**Do NOT return COMPLETE if there are ANY blocking issues.** If you document a problem, that problem must block the ticket. Returning COMPLETE with documented issues is incorrect — it moves the ticket forward as if testing passed.

Do not modify source code files. The task file is read-only: put your findings in `section_update.content`.
