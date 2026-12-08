-- Queue path removed (Phase 2B B2): pgmq queues and the per-card lock tables are unused.
DROP EXTENSION IF EXISTS pgmq CASCADE;
DROP SCHEMA IF EXISTS pgmq CASCADE;
DROP TABLE IF EXISTS card_state, processed_events;
