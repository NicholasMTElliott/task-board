-- Worker claim on a card (step loop). A worker moves the card into the in-progress column and sets
-- claim_token in one conditional UPDATE, so two workers can never run the same card. The claim is a
-- lease: the worker renews claim_expires_utc while it works; a card left in the in-progress column
-- with an expired (or no) claim was abandoned by a dead worker and is moved back for a retry.
ALTER TABLE board_card
    ADD COLUMN claim_token TEXT NULL,
    ADD COLUMN claim_expires_utc TIMESTAMPTZ NULL;
