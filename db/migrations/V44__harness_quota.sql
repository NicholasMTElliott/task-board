-- P4-3: quota out. One row per (provider family, account) says whether that login's usage window is used up,
-- when it resets (if the CLI said), and when one probe run may go. One row per owner decision about a waiting card.
-- No worker or API needs to stop. Number V44 follows V43 (P4-1a, worker registry); renumber at merge if that changes.
--
-- harness_quota: not project-scoped. One Claude login serves every project in the database.
--   state           ok | out
--   out_since_utc   the episode id: set when the account goes out, kept while it stays out (failed probes do not change it)
--   resets_at_utc   from the CLI when it said so, otherwise NULL
--   limit_type      the window kind the CLI named (five_hour, seven_day ...)
--   next_probe_utc  never before the reset + 60 s; unknown reset = 30 min doubling to 4 h. After it passes the account is
--                   "probe-open": one run may go (see probe_until_utc). "Out" is computed from this at read time, so a dead
--                   worker cannot leave an account out for ever.
--   probe_until_utc the probe slot lease: a run holding it is the probe
--   probe_count     failed probes in a row (kept for 10 minutes after a clear so a limit that comes straight back keeps its backoff)
CREATE TABLE harness_quota (
    provider        TEXT NOT NULL,
    account_key     TEXT NOT NULL,
    state           TEXT NOT NULL CHECK (state IN ('ok', 'out')),
    out_since_utc   TIMESTAMPTZ NULL,
    resets_at_utc   TIMESTAMPTZ NULL,
    limit_type      TEXT NULL,
    next_probe_utc  TIMESTAMPTZ NULL,
    probe_until_utc TIMESTAMPTZ NULL,
    probe_count     INT NOT NULL DEFAULT 0,
    try_now_prev_probe_utc TIMESTAMPTZ NULL,  -- "Try now" moved next_probe_utc to now(); this is where it was, so a failed Try-now probe puts it back
    last_message    TEXT NULL,
    updated_at_utc  TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (provider, account_key)
);

-- An owner's decision about a card waiting on quota. choice: wait (stop asking while this episode lasts) |
-- substitute (run once on the fallback). A decision is valid only for the quota episode, the state and the column
-- visit it was made for; the worker consumes a substitute decision under its claim. The latest unconsumed row wins.
CREATE TABLE card_quota_decision (
    decision_id        BIGSERIAL PRIMARY KEY,
    project_id         TEXT NOT NULL REFERENCES board_project (project_id) ON DELETE CASCADE,
    card_id            BIGINT NOT NULL REFERENCES board_card (card_id) ON DELETE CASCADE,
    state_name         TEXT NOT NULL,
    column_entered_utc TIMESTAMPTZ NOT NULL,
    provider           TEXT NOT NULL,
    episode_utc        TIMESTAMPTZ NOT NULL,
    choice             TEXT NOT NULL CHECK (choice IN ('wait', 'substitute')),
    decided_by         TEXT NOT NULL,
    decided_at_utc     TIMESTAMPTZ NOT NULL DEFAULT now(),
    consumed_at_utc    TIMESTAMPTZ NULL,
    consumed_run_id    TEXT NULL
);
CREATE INDEX card_quota_decision_card ON card_quota_decision (card_id, decision_id DESC);

-- Wake workers (aiboard_board, bare project id) and the web UI (aiboard_ui, "{project} 0 Q": the quota state changed)
-- in every project when a quota row changes in a way that matters: state, episode, reset, next probe or the probe slot.
CREATE OR REPLACE FUNCTION harness_quota_notify() RETURNS trigger LANGUAGE plpgsql AS $$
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

CREATE TRIGGER harness_quota_insert
    AFTER INSERT ON harness_quota
    FOR EACH ROW EXECUTE FUNCTION harness_quota_notify();

-- A row removed by hand (the account is simply back) notifies too.
CREATE TRIGGER harness_quota_delete
    AFTER DELETE ON harness_quota
    FOR EACH ROW EXECUTE FUNCTION harness_quota_notify();

CREATE TRIGGER harness_quota_update
    AFTER UPDATE ON harness_quota
    FOR EACH ROW
    WHEN ((OLD.state, OLD.out_since_utc, OLD.resets_at_utc, OLD.next_probe_utc, OLD.probe_until_utc)
          IS DISTINCT FROM
          (NEW.state, NEW.out_since_utc, NEW.resets_at_utc, NEW.next_probe_utc, NEW.probe_until_utc))
    EXECUTE FUNCTION harness_quota_notify();

-- A decision wakes the project's workers and refreshes the card in the UI (kind L).
CREATE OR REPLACE FUNCTION card_quota_decision_notify() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM pg_notify('aiboard_board', NEW.project_id);
    PERFORM pg_notify('aiboard_ui', NEW.project_id || ' ' || NEW.card_id || ' L');
    RETURN NULL;
END
$$;

CREATE TRIGGER card_quota_decision_insert
    AFTER INSERT ON card_quota_decision
    FOR EACH ROW EXECUTE FUNCTION card_quota_decision_notify();
