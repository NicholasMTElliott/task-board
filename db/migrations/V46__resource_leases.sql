-- P4-4: exclusive resources and concurrency caps in the database (plan docs/plans/P4-4-resource-leases.md, amendments M1, M3, M6).
-- A resource is a named capacity (the Claude login, the Codex login, the local model, the GPU). A lease is one row with an expiry
-- that its holder renews; the database clock judges it, so a dead holder frees its slot by itself. Number V46 follows V45 (P4-2);
-- renumber at merge if that changes.
--
-- resource:          one row per resource name; capacity is the cap. scope 'host' keeps one count per host (see resource_key).
-- resource_key:      unambiguous: g|{name} for a global resource, h|{utf-8 byte length of name}|{name}|{host} for a per-host one (no label or host name can collide).
-- resource_lease:    live while expires_at_utc > now(). Plain columns for project and card, NO foreign keys (M1): acquire must never
--                    block behind a card or project lock, and expiry plus the cleanup remove rows. No worker foreign key either:
--                    deleting a worker row must never free a slot.
-- resource_external: "someone outside the board is using this" (the GPU). Per resource_key, so a busy GPU on one machine does not
--                    block another (M3). Expires by itself.
CREATE TABLE resource (
    name           TEXT PRIMARY KEY,
    kind           TEXT NOT NULL,
    scope          TEXT NOT NULL CHECK (scope IN ('global', 'host')),
    capacity       INT NOT NULL CHECK (capacity BETWEEN 1 AND 64),
    providers      TEXT[] NOT NULL DEFAULT '{}',
    updated_by     TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL DEFAULT now()
);

CREATE TABLE resource_lease (
    lease_id        UUID PRIMARY KEY,
    resource_key    TEXT NOT NULL,
    resource_name   TEXT NOT NULL REFERENCES resource (name) ON DELETE CASCADE,
    project_id      TEXT NOT NULL,
    card_id         BIGINT NOT NULL,
    claim_token     TEXT NOT NULL,
    holder          TEXT NOT NULL,           -- credential of one acquisition: renew and release must present it (a lease id alone is not enough)
    worker_id       UUID NULL,
    host            TEXT NOT NULL,
    acquired_at_utc TIMESTAMPTZ NOT NULL DEFAULT now(),
    expires_at_utc  TIMESTAMPTZ NOT NULL
);
CREATE INDEX resource_lease_key ON resource_lease (resource_key, expires_at_utc);

CREATE TABLE resource_external (
    resource_key   TEXT PRIMARY KEY,
    until_utc      TIMESTAMPTZ NOT NULL,
    reason         TEXT NOT NULL,
    detail         TEXT NULL,
    updated_by     TEXT NULL,
    updated_at_utc TIMESTAMPTZ NOT NULL DEFAULT now()
);

-- Live updates. A lease INSERT tells the web UI ("{project} 0 Q": capacity changed) in every project; a DELETE also wakes the
-- workers (aiboard_board, bare project id) so an idle worker re-selects when a slot frees (M6). Renewals (UPDATE) are silent.
CREATE OR REPLACE FUNCTION resource_ui_notify() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    p TEXT;
BEGIN
    FOR p IN SELECT project_id FROM board_project LOOP
        PERFORM pg_notify('aiboard_ui', p || ' 0 Q');
    END LOOP;
    RETURN NULL;
END
$$;

CREATE OR REPLACE FUNCTION resource_wake_notify() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    p TEXT;
BEGIN
    FOR p IN SELECT project_id FROM board_project LOOP
        PERFORM pg_notify('aiboard_board', p);
        PERFORM pg_notify('aiboard_ui', p || ' 0 Q');
    END LOOP;
    RETURN NULL;
END
$$;

CREATE TRIGGER resource_lease_insert
    AFTER INSERT ON resource_lease
    FOR EACH ROW EXECUTE FUNCTION resource_ui_notify();

CREATE TRIGGER resource_lease_delete
    AFTER DELETE ON resource_lease
    FOR EACH ROW EXECUTE FUNCTION resource_wake_notify();

CREATE TRIGGER resource_insert
    AFTER INSERT ON resource
    FOR EACH ROW EXECUTE FUNCTION resource_wake_notify();

CREATE TRIGGER resource_delete
    AFTER DELETE ON resource
    FOR EACH ROW EXECUTE FUNCTION resource_wake_notify();

CREATE TRIGGER resource_update
    AFTER UPDATE ON resource
    FOR EACH ROW
    WHEN (OLD.capacity IS DISTINCT FROM NEW.capacity)
    EXECUTE FUNCTION resource_wake_notify();

-- An outside-use mark appearing, disappearing or changing its reason or detail wakes everyone. Extending a live mark (the publisher does
-- it every ~20 s while the GPU stays busy) is silent; re-marking one that had already run out counts as appearing.
CREATE TRIGGER resource_external_insert
    AFTER INSERT ON resource_external
    FOR EACH ROW EXECUTE FUNCTION resource_wake_notify();

CREATE TRIGGER resource_external_delete
    AFTER DELETE ON resource_external
    FOR EACH ROW EXECUTE FUNCTION resource_wake_notify();

CREATE TRIGGER resource_external_update
    AFTER UPDATE ON resource_external
    FOR EACH ROW
    WHEN (OLD.reason IS DISTINCT FROM NEW.reason OR OLD.detail IS DISTINCT FROM NEW.detail OR OLD.until_utc <= clock_timestamp())
    EXECUTE FUNCTION resource_wake_notify();
