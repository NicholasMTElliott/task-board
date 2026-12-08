-- REWORK: fix steps appended by code review carry the review round that found them (1, 2, …).
-- The worker stops adding rounds after a limit and hands the card to the owner instead.
ALTER TABLE task_step ADD COLUMN IF NOT EXISTS rework_round INT NULL;
