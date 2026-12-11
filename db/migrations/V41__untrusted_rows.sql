-- P3-2 (R1): text an untrusted step (outside content, e.g. web research) wrote stays untrusted on the data, not only in the
-- workflow file. A renamed or swapped workflow can't un-taint it, and the API reads the flag from the row.
--   card_section.untrusted  sticky: an agent write sets it to (old OR new); an owner edit never clears it.
--   card_event.untrusted    the run's events stay out of every later agent's Agent History.
--   step_result.untrusted   the run's step results stay out of .aiboard/context/step-history.md.
-- Existing rows are trusted (nothing untrusted existed before this migration).
-- The V39/V40 notify triggers fire on any changed row (OLD.* IS DISTINCT FROM NEW.*) and need no change.

ALTER TABLE card_section ADD COLUMN untrusted BOOLEAN NOT NULL DEFAULT false;
ALTER TABLE card_event   ADD COLUMN untrusted BOOLEAN NOT NULL DEFAULT false;
ALTER TABLE step_result  ADD COLUMN untrusted BOOLEAN NOT NULL DEFAULT false;
