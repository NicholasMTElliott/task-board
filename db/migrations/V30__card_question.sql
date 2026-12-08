-- Structured owner questions (NEEDS_INFO). One batch per agent run; a new batch withdraws any
-- earlier open questions on the card. Evidence files live in the artifact store (by SHA-256).
CREATE TABLE IF NOT EXISTS card_question (
    question_id     BIGSERIAL PRIMARY KEY,
    card_id         BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    batch_id        UUID NOT NULL,
    seq             INT NOT NULL,
    asked_in        TEXT NOT NULL,                      -- state / step that asked
    return_column   TEXT NULL,                          -- where answering sends the card
    attempt_id      BIGINT NULL REFERENCES step_attempt(attempt_id) ON DELETE SET NULL, -- step loop: answer = reject note
    header          TEXT NULL,
    question        TEXT NOT NULL,
    context         TEXT NULL,
    multi_select    BOOLEAN NOT NULL DEFAULT FALSE,
    options         JSONB NOT NULL DEFAULT '[]'::jsonb, -- [{label, description, pros[], cons[], ramifications, recommended, moveTo}]
    evidence        JSONB NOT NULL DEFAULT '[]'::jsonb, -- [{sha256, contentType, kind, caption, bytes}]
    status          TEXT NOT NULL DEFAULT 'open' CHECK (status IN ('open', 'answered', 'withdrawn')),
    answer          JSONB NULL,                         -- {"selected":[0,2],"text":"..."}
    answered_by     TEXT NULL,
    answered_at_utc TIMESTAMPTZ NULL,
    created_at_utc  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    UNIQUE (batch_id, seq)
);

CREATE INDEX IF NOT EXISTS idx_card_question_open ON card_question (card_id) WHERE status = 'open';
CREATE INDEX IF NOT EXISTS idx_card_question_evidence ON card_question USING GIN (evidence jsonb_path_ops);
