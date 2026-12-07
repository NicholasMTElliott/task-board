-- Phase 2: tasks run as small serial steps. Each step has attempts (CYCLE = new attempt);
-- each attempt has one commit and its evidence. Evidence files live in the artifact store,
-- addressed by SHA-256; these tables hold metadata only.

ALTER TABLE board_card
    ADD COLUMN IF NOT EXISTS approval_mode TEXT NOT NULL DEFAULT 'checkpoints'
        CHECK (approval_mode IN ('checkpoints', 'every_step')),
    ADD COLUMN IF NOT EXISTS contract_status TEXT NULL
        CHECK (contract_status IN ('proposed', 'approved', 'rejected'));

CREATE TABLE IF NOT EXISTS task_step (
    step_id        BIGSERIAL PRIMARY KEY,
    card_id        BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    seq            INT NOT NULL,                      -- run order; fix steps get the next seq
    label          TEXT NOT NULL,                     -- '1', '2', 'F-1'
    title          TEXT NOT NULL,
    done_criteria  JSONB NOT NULL DEFAULT '[]'::jsonb, -- ["shall ...", ...]
    check_command  TEXT NULL,                         -- re-run by the server at the step's commit
    proof          TEXT NOT NULL DEFAULT '',          -- what the evidence will show
    needs_owner    BOOLEAN NOT NULL DEFAULT FALSE,    -- flagged: owner approves even in checkpoints mode
    kind           TEXT NOT NULL DEFAULT 'planned' CHECK (kind IN ('planned', 'fix')),
    status         TEXT NOT NULL DEFAULT 'queued'
                   CHECK (status IN ('queued', 'running', 'verifying', 'presented', 'accepted', 'failed')),
    stale          BOOLEAN NOT NULL DEFAULT FALSE,    -- card moved back past this step; hidden, not deleted
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    UNIQUE (card_id, label),
    UNIQUE (card_id, seq)
);

CREATE TABLE IF NOT EXISTS step_attempt (
    attempt_id      BIGSERIAL PRIMARY KEY,
    step_id         BIGINT NOT NULL REFERENCES task_step(step_id) ON DELETE CASCADE,
    n               INT NOT NULL,
    status          TEXT NOT NULL DEFAULT 'running'
                    CHECK (status IN ('running', 'verifying', 'presented', 'accepted', 'rejected', 'failed')),
    owner_note      TEXT NULL,          -- the change request that started this attempt (attempt 2+)
    base_sha        TEXT NULL,          -- branch head before the attempt
    commit_sha      TEXT NULL,          -- the attempt's one commit
    attempt_ref     TEXT NULL,          -- refs/aiboard/attempts/... keeps rejected attempts reachable
    verdict         TEXT NULL,          -- agent's 1–2 line result, verdict first
    detail          TEXT NULL,          -- full agent report (behind Details)
    callouts        JSONB NOT NULL DEFAULT '[]'::jsonb, -- [{"level":"BLOCKER|CAUTION|NOTE","text":"..."}]
    check_status    TEXT NULL CHECK (check_status IN ('pass', 'fail', 'error', 'none')),
    check_exit_code INT NULL,
    check_output    TEXT NULL,          -- tail of the server-run check output
    checked_at_utc  TIMESTAMPTZ NULL,
    files_changed   INT NULL,
    lines_added     INT NULL,
    lines_removed   INT NULL,
    decided_by      TEXT NULL,
    decided_at_utc  TIMESTAMPTZ NULL,
    reject_note     TEXT NULL,
    auto_accepted   BOOLEAN NOT NULL DEFAULT FALSE,
    started_at_utc  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    finished_at_utc TIMESTAMPTZ NULL,
    UNIQUE (step_id, n)
);

CREATE TABLE IF NOT EXISTS step_evidence (
    evidence_id     BIGSERIAL PRIMARY KEY,
    attempt_id      BIGINT NOT NULL REFERENCES step_attempt(attempt_id) ON DELETE CASCADE,
    seq             INT NOT NULL,
    kind            TEXT NOT NULL CHECK (kind IN ('image', 'video', 'markdown', 'diff', 'log')),
    caption         TEXT NOT NULL,      -- what this proves
    criterion_index INT NULL,           -- which done-criterion it supports (0-based)
    artifact_sha256 TEXT NOT NULL,
    content_type    TEXT NOT NULL,
    bytes           BIGINT NOT NULL,
    created_at_utc  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    UNIQUE (attempt_id, seq)
);

CREATE INDEX IF NOT EXISTS idx_step_evidence_sha ON step_evidence (artifact_sha256);
