-- P3-3: web tools. The tool gateway logs every call an agent makes; the worker copies the log into tool_call after the
-- container is gone, and writes one card_event of kind 'tool' per run (a summary, plain text, always untrusted).
--   card_event.kind   gains 'tool'. The V34 CHECK is unnamed in the migration, so its name is looked up before it is replaced.
--   tool_call         one row per call. call_id is the gateway's own uuid: a retried ingest does nothing (ON CONFLICT DO NOTHING).
--                     run_id = agent_run id (the budget's key), container = the agent container the call came from.
--                     args = {"value": "<url or query>"}; the page text itself is in the artifact store by text_sha.
-- Apply only to the owner's database through scripts (docker compose run --rm migrate): no worker or API needs to stop.

DO $$
DECLARE
    c TEXT;
BEGIN
    FOR c IN
        SELECT conname FROM pg_constraint
        WHERE conrelid = 'card_event'::regclass AND contype = 'c' AND pg_get_constraintdef(oid) ~ '\mkind\M'
    LOOP
        EXECUTE format('ALTER TABLE card_event DROP CONSTRAINT %I', c);
    END LOOP;
END $$;

ALTER TABLE card_event ADD CONSTRAINT card_event_kind_check CHECK (kind IN ('run','step','cache_hit','gate','optional','candidate',
    'step_loop','shutdown_notice','rate_limit_notice','dependency_blocked','completion_progress','cross_card_notification',
    'created_ticket_dedupe','tool'));

-- Who created a card. Web tool seed URLs come only from the brief of an owner-created card: an agent-created card (generated
-- child tasks) carries text an agent wrote, so its brief seeds nothing. Existing cards are the owner's.
ALTER TABLE board_card ADD COLUMN created_kind TEXT NOT NULL DEFAULT 'owner' CHECK (created_kind IN ('owner', 'agent'));

CREATE TABLE tool_call (
    call_id        UUID PRIMARY KEY,
    project_id     TEXT NOT NULL REFERENCES board_project(project_id) ON DELETE CASCADE,
    card_id        BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    run_id         TEXT NOT NULL,
    container      TEXT NOT NULL,
    tool           TEXT NOT NULL,
    args           JSONB NOT NULL DEFAULT '{}'::jsonb,
    verdict        TEXT NOT NULL CHECK (verdict IN ('allowed','denied')),
    reason         TEXT NULL,
    status         INT NOT NULL DEFAULT 0,
    bytes          INT NOT NULL DEFAULT 0,
    text_sha       TEXT NULL CHECK (text_sha IS NULL OR text_sha ~ '^[0-9a-f]{64}$'),
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX idx_tool_call_card ON tool_call (project_id, card_id, created_at_utc);
