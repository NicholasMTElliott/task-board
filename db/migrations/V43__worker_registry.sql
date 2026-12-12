-- P4-1a: the worker registry. One row per worker process start; display only. The claim lease stays the only thing
-- that decides who runs a card (docs/plans/P4-1a-worker-registry.md, W1). "Lost" is derived by the API from
-- last_seen_utc (database clock); lost_at_utc exists only so the API sweeper's change is a real row change that notifies.

CREATE TABLE worker (
    worker_id      UUID PRIMARY KEY,
    project_id     TEXT NOT NULL REFERENCES board_project (project_id) ON DELETE CASCADE,
    display_name   TEXT NOT NULL,
    host           TEXT NOT NULL,
    os             TEXT NOT NULL,
    mode           TEXT NOT NULL,
    version        TEXT NOT NULL,
    state          TEXT NOT NULL CHECK (state IN ('running', 'stopping', 'stopped')),
    started_at_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
    last_seen_utc  TIMESTAMPTZ NOT NULL DEFAULT now(),
    stopped_at_utc TIMESTAMPTZ NULL,
    lost_at_utc    TIMESTAMPTZ NULL
);
-- last_seen_utc is written every beat: no index on it.
CREATE INDEX worker_project_idx ON worker (project_id);

-- Which worker holds the claim. No backfill; NULL for claims taken by an older worker.
-- A deleted worker row leaves a live claim alone (the column goes to NULL).
ALTER TABLE board_card ADD COLUMN claimed_worker_id UUID NULL REFERENCES worker (worker_id) ON DELETE SET NULL;

-- A claim statement that changes the token but not claimed_worker_id (an older worker, a test fixture) must not leave
-- the PREVIOUS holder's id on the card.
CREATE OR REPLACE FUNCTION board_card_claim_worker_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.claimed_worker_id IS NOT DISTINCT FROM OLD.claimed_worker_id THEN
        NEW.claimed_worker_id := NULL;
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER board_card_claim_worker_guard
    BEFORE UPDATE OF claim_token ON board_card
    FOR EACH ROW
    WHEN (OLD.claim_token IS DISTINCT FROM NEW.claim_token)
    EXECUTE FUNCTION board_card_claim_worker_guard();

-- Live updates (channel aiboard_ui, V39): "{project} 0 W" = the workers list may have changed. Card id 0 is a placeholder.
-- Heartbeats (last_seen_utc alone) are silent: only a new or deleted row, a state change or a lost mark notifies.
CREATE OR REPLACE FUNCTION worker_ui_notify() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM pg_notify('aiboard_ui', OLD.project_id || ' 0 W');
    ELSE
        PERFORM pg_notify('aiboard_ui', NEW.project_id || ' 0 W');
    END IF;
    RETURN NULL;
END
$$;

CREATE TRIGGER worker_ui_insert_delete
    AFTER INSERT OR DELETE ON worker
    FOR EACH ROW EXECUTE FUNCTION worker_ui_notify();

CREATE TRIGGER worker_ui_update
    AFTER UPDATE ON worker
    FOR EACH ROW
    WHEN ((OLD.state, OLD.lost_at_utc) IS DISTINCT FROM (NEW.state, NEW.lost_at_utc))
    EXECUTE FUNCTION worker_ui_notify();
