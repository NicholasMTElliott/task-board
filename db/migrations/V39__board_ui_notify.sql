-- Tell the web API when something the board shows has changed. Channel aiboard_ui, payload "{project} {card_id} {L|D}"
-- (never content; well under 100 bytes). L = the card list may have changed (card row, steps, attempts, questions,
-- dependencies). D = only the card's detail changed (sections, comments, events, evidence). Lease renewals
-- (claim_expires_utc alone) and no-op updates stay silent. V32 (aiboard_board, workers) is unchanged.
-- Postgres drops identical payloads within one transaction, so a bulk write collapses to one notification.

CREATE OR REPLACE FUNCTION board_ui_notify(p_card BIGINT, p_kind CHAR) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    v_project TEXT;
BEGIN
    IF p_card IS NULL THEN RETURN; END IF;
    SELECT project_id INTO v_project FROM board_card WHERE card_id = p_card;
    IF v_project IS NULL THEN RETURN; END IF; -- the card is already gone (cascade)
    PERFORM pg_notify('aiboard_ui', v_project || ' ' || p_card || ' ' || p_kind);
END
$$;

-- board_card itself: the project id is on the row.
CREATE OR REPLACE FUNCTION board_ui_notify_card_row() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM pg_notify('aiboard_ui', OLD.project_id || ' ' || OLD.card_id || ' L');
    ELSE
        PERFORM pg_notify('aiboard_ui', NEW.project_id || ' ' || NEW.card_id || ' L');
    END IF;
    RETURN NULL;
END
$$;

CREATE TRIGGER board_card_ui_insert_delete
    AFTER INSERT OR DELETE ON board_card
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_card_row();

-- WHEN, not UPDATE OF: UPDATE OF also fires when a column is set to its old value.
CREATE TRIGGER board_card_ui_update
    AFTER UPDATE ON board_card
    FOR EACH ROW
    WHEN ((OLD.column_name, OLD.claim_token, OLD.claimed_column, OLD.title, OLD.body, OLD.fields, OLD.labels,
           OLD.assignees, OLD.priority, OLD.card_type, OLD.estimate, OLD.is_closed, OLD.parent_card_id,
           OLD.approval_mode, OLD.contract_status)
          IS DISTINCT FROM
          (NEW.column_name, NEW.claim_token, NEW.claimed_column, NEW.title, NEW.body, NEW.fields, NEW.labels,
           NEW.assignees, NEW.priority, NEW.card_type, NEW.estimate, NEW.is_closed, NEW.parent_card_id,
           NEW.approval_mode, NEW.contract_status))
    EXECUTE FUNCTION board_ui_notify_card_row();

-- Child tables with a card_id column. TG_ARGV[0] = kind.
CREATE OR REPLACE FUNCTION board_ui_notify_child() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM board_ui_notify(OLD.card_id, TG_ARGV[0]::CHAR);
    ELSE
        PERFORM board_ui_notify(NEW.card_id, TG_ARGV[0]::CHAR);
    END IF;
    RETURN NULL;
END
$$;

CREATE TRIGGER card_question_ui AFTER INSERT OR UPDATE OR DELETE ON card_question
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('L');
CREATE TRIGGER task_step_ui AFTER INSERT OR UPDATE OR DELETE ON task_step
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('L');
CREATE TRIGGER card_section_ui AFTER INSERT OR UPDATE OR DELETE ON card_section
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('D');
CREATE TRIGGER board_comment_ui AFTER INSERT OR UPDATE OR DELETE ON board_comment
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('D');
CREATE TRIGGER card_event_ui AFTER INSERT OR UPDATE OR DELETE ON card_event
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('D');

-- step_attempt reaches the card through task_step.
CREATE OR REPLACE FUNCTION board_ui_notify_attempt() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE
    v_step BIGINT;
BEGIN
    IF TG_OP = 'DELETE' THEN v_step := OLD.step_id; ELSE v_step := NEW.step_id; END IF;
    PERFORM board_ui_notify((SELECT card_id FROM task_step WHERE step_id = v_step), 'L');
    RETURN NULL;
END
$$;

CREATE TRIGGER step_attempt_ui AFTER INSERT OR UPDATE OR DELETE ON step_attempt
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_attempt();

-- step_evidence (INSERT only) reaches the card through step_attempt and task_step.
CREATE OR REPLACE FUNCTION board_ui_notify_evidence() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM board_ui_notify(
        (SELECT s.card_id FROM step_attempt a JOIN task_step s ON s.step_id = a.step_id WHERE a.attempt_id = NEW.attempt_id), 'D');
    RETURN NULL;
END
$$;

CREATE TRIGGER step_evidence_ui AFTER INSERT ON step_evidence
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_evidence();

-- Dependencies: both cards' summaries change (blockedBy / unblocks).
CREATE OR REPLACE FUNCTION board_ui_notify_dependency() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM board_ui_notify(OLD.blocked_card_id, 'L');
        PERFORM board_ui_notify(OLD.blocker_card_id, 'L');
    ELSE
        PERFORM board_ui_notify(NEW.blocked_card_id, 'L');
        PERFORM board_ui_notify(NEW.blocker_card_id, 'L');
    END IF;
    RETURN NULL;
END
$$;

CREATE TRIGGER board_card_dependency_ui AFTER INSERT OR DELETE ON board_card_dependency
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_dependency();
