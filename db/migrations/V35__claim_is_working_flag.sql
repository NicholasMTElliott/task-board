-- B4: a card stays in its stage while a worker runs it; the live claim is the working flag.
ALTER TABLE board_card
    ADD COLUMN claimed_by     TEXT NULL,         -- worker display name ("Family on MACHINE")
    ADD COLUMN claimed_at_utc TIMESTAMPTZ NULL,
    ADD COLUMN claimed_column TEXT NULL;         -- column at claim time; working only while the card is still there

-- Working columns are gone. Cards left in one go back to the stage that leads there and run again.
UPDATE board_card SET column_name = CASE column_name
        WHEN 'Designing'        THEN 'Ready for Design'
        WHEN 'Writing Contract' THEN 'Ready for Contract'
        WHEN 'Running Step'     THEN 'Steps'
        WHEN 'Reviewing Code'   THEN 'Ready for Code Review'
        WHEN 'Merging'          THEN 'Approved'
        WHEN 'Tasking'          THEN 'Ready for Tasking'
        WHEN 'Implementing'     THEN 'Ready for Implementation'
        WHEN 'Testing'          THEN 'Ready for Test'
        WHEN 'In progress'      THEN 'Ready' END,
    updated_at_utc = NOW()
WHERE column_name IN ('Designing','Writing Contract','Running Step','Reviewing Code','Merging',
                      'Tasking','Implementing','Testing','In progress');

-- Workers are stopped while this runs: drop every claim.
UPDATE board_card SET claim_token = NULL, claim_expires_utc = NULL WHERE claim_token IS NOT NULL;
