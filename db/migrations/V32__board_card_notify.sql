-- Wake workers the moment a card moves (or a claim is taken or released) instead of waiting for the next
-- poll. Payload = project id; workers LISTEN on aiboard_board and ignore other projects. Lease renewals
-- only touch claim_expires_utc and do not notify.
CREATE OR REPLACE FUNCTION board_card_notify() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('aiboard_board', NEW.project_id);
    RETURN NULL;
END
$$;

CREATE TRIGGER board_card_changed
    AFTER INSERT OR UPDATE OF column_name, claim_token ON board_card
    FOR EACH ROW EXECUTE FUNCTION board_card_notify();
