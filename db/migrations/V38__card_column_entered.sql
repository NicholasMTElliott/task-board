-- UX1 slice 9: when did the card enter its current column? The inbox shows "waiting 3 h" and breaks ties by the longest wait.
-- A trigger keeps it right for every move path (API, worker, owner decisions, SQL); comments, section edits and field changes
-- do not touch it. Older rows are backfilled from updated_at_utc, which is only approximate.
--
-- Stop the worker and the API before migrating (as for V34). NOW() is the transaction start time, so a card moved inside a
-- longer transaction records the time the transaction began.

ALTER TABLE board_card ADD COLUMN column_entered_utc TIMESTAMPTZ NOT NULL DEFAULT NOW();

-- Backfill BEFORE the trigger exists so the backfill itself is not treated as a move.
UPDATE board_card SET column_entered_utc = updated_at_utc;

CREATE FUNCTION board_card_column_entered() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.column_name IS DISTINCT FROM OLD.column_name THEN
        NEW.column_entered_utc := NOW();
    END IF;
    RETURN NEW;
END
$$;

-- BEFORE trigger: sets the row's own column. V32's AFTER notify trigger is unaffected.
CREATE TRIGGER board_card_column_entered
    BEFORE UPDATE OF column_name ON board_card
    FOR EACH ROW EXECUTE FUNCTION board_card_column_entered();
