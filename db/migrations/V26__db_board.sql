-- Phase 1: self-hosted board (BoardProvider=db). Replaces GitHub Projects / Trello as card store.
-- Tenant = project. Every query filters on project_id.

CREATE TABLE IF NOT EXISTS board_project (
    project_id     TEXT PRIMARY KEY,                -- slug, e.g. 'task-board'
    name           TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE TABLE IF NOT EXISTS board_card (
    card_id         BIGSERIAL PRIMARY KEY,           -- shown as #N
    project_id      TEXT NOT NULL REFERENCES board_project(project_id),
    title           TEXT NOT NULL,
    body            TEXT NOT NULL DEFAULT '',
    column_name     TEXT NOT NULL,
    parent_card_id  BIGINT NULL REFERENCES board_card(card_id),
    labels          TEXT[] NOT NULL DEFAULT '{}',
    assignees       TEXT[] NOT NULL DEFAULT '{}',
    fields          JSONB NOT NULL DEFAULT '{}'::jsonb, -- name -> string value (priority, Estimate, Type, ...)
    is_closed       BOOLEAN NOT NULL DEFAULT FALSE,
    created_at_utc  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at_utc  TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_board_card_project_column ON board_card (project_id, column_name);
CREATE INDEX IF NOT EXISTS idx_board_card_parent ON board_card (parent_card_id) WHERE parent_card_id IS NOT NULL;

CREATE TABLE IF NOT EXISTS board_comment (
    comment_id     BIGSERIAL PRIMARY KEY,
    card_id        BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    author         TEXT NOT NULL,
    body           TEXT NOT NULL,
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    updated_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS idx_board_comment_card ON board_comment (card_id, comment_id);

CREATE TABLE IF NOT EXISTS board_card_dependency (
    blocked_card_id BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    blocker_card_id BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    created_at_utc  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    PRIMARY KEY (blocked_card_id, blocker_card_id),
    CHECK (blocked_card_id <> blocker_card_id)
);

CREATE INDEX IF NOT EXISTS idx_board_card_dependency_blocker ON board_card_dependency (blocker_card_id);
