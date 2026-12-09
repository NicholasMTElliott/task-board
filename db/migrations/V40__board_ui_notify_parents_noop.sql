-- V39 follow-ups.
-- 1. A child card appearing, disappearing or moving to another parent changes the PARENT's page (its children list), so the
--    parent gets an L too (both parents on a re-parent).
-- 2. UPDATEs that change nothing stay silent on every child table (V39 guarded only board_card): the UPDATE triggers get
--    WHEN (OLD.* IS DISTINCT FROM NEW.*). INSERT and DELETE are unconditional.

CREATE OR REPLACE FUNCTION board_ui_notify_card_row() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        PERFORM pg_notify('aiboard_ui', OLD.project_id || ' ' || OLD.card_id || ' L');
        IF OLD.parent_card_id IS NOT NULL THEN
            PERFORM pg_notify('aiboard_ui', OLD.project_id || ' ' || OLD.parent_card_id || ' L');
        END IF;
    ELSE
        PERFORM pg_notify('aiboard_ui', NEW.project_id || ' ' || NEW.card_id || ' L');
        IF TG_OP = 'INSERT' THEN
            IF NEW.parent_card_id IS NOT NULL THEN
                PERFORM pg_notify('aiboard_ui', NEW.project_id || ' ' || NEW.parent_card_id || ' L');
            END IF;
        ELSIF OLD.parent_card_id IS DISTINCT FROM NEW.parent_card_id THEN
            IF OLD.parent_card_id IS NOT NULL THEN
                PERFORM pg_notify('aiboard_ui', NEW.project_id || ' ' || OLD.parent_card_id || ' L');
            END IF;
            IF NEW.parent_card_id IS NOT NULL THEN
                PERFORM pg_notify('aiboard_ui', NEW.project_id || ' ' || NEW.parent_card_id || ' L');
            END IF;
        END IF;
    END IF;
    RETURN NULL;
END
$$;

DROP TRIGGER card_question_ui ON card_question;
CREATE TRIGGER card_question_ui_ins_del AFTER INSERT OR DELETE ON card_question
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('L');
CREATE TRIGGER card_question_ui_upd AFTER UPDATE ON card_question
    FOR EACH ROW WHEN (OLD.* IS DISTINCT FROM NEW.*) EXECUTE FUNCTION board_ui_notify_child('L');

DROP TRIGGER task_step_ui ON task_step;
CREATE TRIGGER task_step_ui_ins_del AFTER INSERT OR DELETE ON task_step
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('L');
CREATE TRIGGER task_step_ui_upd AFTER UPDATE ON task_step
    FOR EACH ROW WHEN (OLD.* IS DISTINCT FROM NEW.*) EXECUTE FUNCTION board_ui_notify_child('L');

DROP TRIGGER card_section_ui ON card_section;
CREATE TRIGGER card_section_ui_ins_del AFTER INSERT OR DELETE ON card_section
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('D');
CREATE TRIGGER card_section_ui_upd AFTER UPDATE ON card_section
    FOR EACH ROW WHEN (OLD.* IS DISTINCT FROM NEW.*) EXECUTE FUNCTION board_ui_notify_child('D');

DROP TRIGGER board_comment_ui ON board_comment;
CREATE TRIGGER board_comment_ui_ins_del AFTER INSERT OR DELETE ON board_comment
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('D');
CREATE TRIGGER board_comment_ui_upd AFTER UPDATE ON board_comment
    FOR EACH ROW WHEN (OLD.* IS DISTINCT FROM NEW.*) EXECUTE FUNCTION board_ui_notify_child('D');

DROP TRIGGER card_event_ui ON card_event;
CREATE TRIGGER card_event_ui_ins_del AFTER INSERT OR DELETE ON card_event
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_child('D');
CREATE TRIGGER card_event_ui_upd AFTER UPDATE ON card_event
    FOR EACH ROW WHEN (OLD.* IS DISTINCT FROM NEW.*) EXECUTE FUNCTION board_ui_notify_child('D');

DROP TRIGGER step_attempt_ui ON step_attempt;
CREATE TRIGGER step_attempt_ui_ins_del AFTER INSERT OR DELETE ON step_attempt
    FOR EACH ROW EXECUTE FUNCTION board_ui_notify_attempt();
CREATE TRIGGER step_attempt_ui_upd AFTER UPDATE ON step_attempt
    FOR EACH ROW WHEN (OLD.* IS DISTINCT FROM NEW.*) EXECUTE FUNCTION board_ui_notify_attempt();
