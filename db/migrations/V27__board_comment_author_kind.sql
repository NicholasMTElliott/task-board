-- Who wrote a comment is stored, not inferred from its text (agents can write anything).
ALTER TABLE board_comment ADD COLUMN IF NOT EXISTS author_kind TEXT NOT NULL DEFAULT 'agent'
    CHECK (author_kind IN ('agent', 'human'));
UPDATE board_comment SET author_kind = 'human' WHERE author <> 'aiboard-agent';
