-- P4-2: what a worker can run. Advice for placement (a card a worker can't run is skipped, not claimed); never security.
-- '{}' = unknown (an older worker): the API treats it as "could run anything" and never shows a capability wait for it.
ALTER TABLE worker
    ADD COLUMN capabilities        JSONB       NOT NULL DEFAULT '{}'::jsonb,
    ADD COLUMN capabilities_at_utc TIMESTAMPTZ NULL;

-- The workers list and the cards' "waiting for a worker with ..." change with the capability set: widen the update
-- trigger of V43. Heartbeats (last_seen_utc alone) stay silent.
DROP TRIGGER worker_ui_update ON worker;
CREATE TRIGGER worker_ui_update
    AFTER UPDATE ON worker
    FOR EACH ROW
    WHEN ((OLD.state, OLD.lost_at_utc, OLD.capabilities) IS DISTINCT FROM (NEW.state, NEW.lost_at_utc, NEW.capabilities))
    EXECUTE FUNCTION worker_ui_notify();
