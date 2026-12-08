-- B3: the worker's run log leaves board_comment. board_comment keeps only what people write.

CREATE TABLE card_event (
    event_id       BIGSERIAL PRIMARY KEY,
    card_id        BIGINT NOT NULL REFERENCES board_card(card_id) ON DELETE CASCADE,
    kind           TEXT NOT NULL CHECK (kind IN ('run','step','cache_hit','gate','optional','candidate','step_loop',
                       'shutdown_notice','rate_limit_notice','dependency_blocked','completion_progress',
                       'cross_card_notification','created_ticket_dedupe')),
    state_name     TEXT NULL,
    step_name      TEXT NULL,          -- step name, 'gate_check', or step-loop label|done|halt|rework
    run_id         TEXT NULL,
    outcome        TEXT NULL,          -- COMPLETE|NEEDS_INFO|ERROR|warning|escalated|git_note|section_diagnostic|...
    attempt        INT NULL,
    author         TEXT NOT NULL,      -- DbBoard:AgentUser
    body           TEXT NOT NULL,      -- markdown, no marker line
    data           JSONB NOT NULL DEFAULT '{}'::jsonb,
    replace_key    TEXT NULL,          -- same key on the same card replaces the earlier event
    created_at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
);
CREATE INDEX idx_card_event_card ON card_event (card_id, created_at_utc, event_id);
CREATE UNIQUE INDEX ux_card_event_replace ON card_event (card_id, replace_key) WHERE replace_key IS NOT NULL;

-- Value of `key:` in an aiboard-log marker body (the text between '<!--' and '-->'); NULL when absent.
CREATE FUNCTION pg_temp.marker_field(m TEXT, k TEXT) RETURNS TEXT LANGUAGE plpgsql IMMUTABLE AS $$
DECLARE
    r TEXT[];
    v TEXT;
BEGIN
    r := regexp_match(m, '(?:^|\s)' || k || ':("(?:[^"\\]|\\.)*"|\S+)');
    IF r IS NULL THEN RETURN NULL; END IF;
    v := r[1];
    IF left(v, 1) = '"' AND length(v) >= 2 AND right(v, 1) = '"' THEN
        v := regexp_replace(substr(v, 2, length(v) - 2), '\\(.)', '\1', 'g');
    END IF;
    RETURN v;
END $$;

-- Convert agent comments to events, in comment order.
WITH src AS (
    SELECT c.comment_id, c.card_id, c.author, c.body, c.created_at_utc,
           (c.body ~ '^\s*<!--\s*aiboard-log\s') AS is_log,
           CASE WHEN c.body ~ '^\s*<!--\s*aiboard-log\s' AND strpos(c.body, '-->') > 0
                THEN substr(c.body, 1, strpos(c.body, '-->') - 1) END AS marker
    FROM board_comment c
    WHERE c.author_kind = 'agent'
), parsed AS (
    SELECT s.*,
           CASE WHEN s.is_log THEN pg_temp.marker_field(s.marker, 'kind') END AS mkind,
           CASE
               WHEN s.is_log AND strpos(s.body, '-->') > 0
                   THEN regexp_replace(substr(s.body, strpos(s.body, '-->') + 3), '^\r?\n', '')
               ELSE s.body
           END AS new_body
    FROM src s
), classified AS (
    SELECT p.*,
           CASE
               WHEN p.is_log THEN
                   CASE WHEN p.mkind IN ('run','step','cache_hit','gate','optional','candidate','step_loop',
                                         'shutdown_notice','rate_limit_notice','dependency_blocked','completion_progress',
                                         'cross_card_notification','created_ticket_dedupe') THEN p.mkind
                        WHEN p.mkind = 'evaluator' THEN 'candidate'
                        ELSE 'run' END
               WHEN p.body ~ '^\s*<!--\s*aiboard:children-progress' THEN 'completion_progress'
               WHEN p.body ~ '^\s*<!--\s*agent-dependency-blocked' THEN 'dependency_blocked'
               WHEN p.body ~ '^\s*<!--\s*agent-rate-limit:' THEN 'rate_limit_notice'
               WHEN p.body ~ '^Child task #\d+ complete\. Progress:' OR p.body ~ '^All \d+ child tasks complete' THEN 'completion_progress'
               WHEN p.body ~ 'created #\d+: ' THEN 'created_ticket_dedupe'
               ELSE 'run'
           END AS new_kind
    FROM parsed p
), keyed AS (
    SELECT k.*,
           CASE
               WHEN k.new_kind IN ('shutdown_notice','rate_limit_notice','dependency_blocked','completion_progress') THEN k.new_kind
               WHEN k.new_kind = 'cross_card_notification' AND k.is_log
                    AND pg_temp.marker_field(k.marker, 'source_card') IS NOT NULL
                    AND pg_temp.marker_field(k.marker, 'source_step') IS NOT NULL
                   THEN 'cross_card_notification:' || pg_temp.marker_field(k.marker, 'source_card') || ':' || pg_temp.marker_field(k.marker, 'source_step')
               WHEN k.new_kind = 'created_ticket_dedupe' AND k.is_log AND pg_temp.marker_field(k.marker, 'slug') IS NOT NULL
                   THEN 'created_ticket_dedupe:' || pg_temp.marker_field(k.marker, 'slug')
           END AS rkey
    FROM classified k
), ranked AS (
    SELECT k.*, row_number() OVER (PARTITION BY k.card_id, k.rkey ORDER BY k.comment_id DESC) AS rn
    FROM keyed k
)
INSERT INTO card_event (card_id, kind, state_name, step_name, run_id, outcome, attempt, author, body, data, replace_key, created_at_utc)
SELECT r.card_id,
       r.new_kind,
       CASE WHEN r.is_log THEN pg_temp.marker_field(r.marker, 'state') END,
       CASE WHEN r.is_log THEN pg_temp.marker_field(r.marker, 'step') END,
       CASE WHEN r.is_log THEN pg_temp.marker_field(r.marker, 'run') END,
       CASE WHEN r.is_log THEN pg_temp.marker_field(r.marker, 'outcome') END,
       CASE WHEN r.is_log AND pg_temp.marker_field(r.marker, 'attempt') ~ '^\d+$'
            THEN pg_temp.marker_field(r.marker, 'attempt')::int END,
       r.author,
       r.new_body,
       CASE WHEN r.is_log THEN jsonb_strip_nulls(jsonb_build_object(
            'slot', pg_temp.marker_field(r.marker, 'slot'),
            'candidate', pg_temp.marker_field(r.marker, 'candidate'),
            'provider', pg_temp.marker_field(r.marker, 'provider'),
            'source_run', pg_temp.marker_field(r.marker, 'source_run'),
            'kind_detail', pg_temp.marker_field(r.marker, 'kind_detail'),
            'slug', pg_temp.marker_field(r.marker, 'slug'),
            'source_card', pg_temp.marker_field(r.marker, 'source_card'),
            'source_step', pg_temp.marker_field(r.marker, 'source_step')))
            ELSE '{}'::jsonb END,
       CASE WHEN r.rn = 1 THEN r.rkey END,
       r.created_at_utc
FROM ranked r
ORDER BY r.comment_id;

DELETE FROM board_comment WHERE author_kind = 'agent';
ALTER TABLE board_comment DROP COLUMN author_kind;
