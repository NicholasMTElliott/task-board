-- V37: one project key. Run tables use board_project.project_id instead of 'db:{project}'.
-- Stop workers and the API before applying. Run rows of projects that do not exist on the board are deleted.
DROP VIEW IF EXISTS v_cache_hit_rate, v_evaluator_reliability, v_slot_outcomes,
    v_provider_role_metrics, v_candidate_outcomes, v_card_rework, v_card_metrics,
    v_step_duration, v_run_metrics;

DELETE FROM step_result          WHERE tenant_id NOT IN (SELECT 'db:' || project_id FROM board_project);
DELETE FROM agent_run            WHERE tenant_id NOT IN (SELECT 'db:' || project_id FROM board_project);
DELETE FROM card_dependency_wait WHERE tenant_id NOT IN (SELECT 'db:' || project_id FROM board_project);

ALTER TABLE step_result DROP CONSTRAINT fk_step_result_agent_run;
UPDATE agent_run            SET tenant_id = substr(tenant_id, 4);
UPDATE step_result          SET tenant_id = substr(tenant_id, 4);
UPDATE card_dependency_wait SET tenant_id = substr(tenant_id, 4);
ALTER TABLE agent_run            RENAME COLUMN tenant_id TO project_id;
ALTER TABLE step_result          RENAME COLUMN tenant_id TO project_id;
ALTER TABLE card_dependency_wait RENAME COLUMN tenant_id TO project_id;

ALTER TABLE agent_run ADD CONSTRAINT fk_agent_run_project
    FOREIGN KEY (project_id) REFERENCES board_project(project_id) ON DELETE CASCADE;
ALTER TABLE step_result ADD CONSTRAINT fk_step_result_agent_run
    FOREIGN KEY (project_id, run_id) REFERENCES agent_run(project_id, run_id) ON DELETE CASCADE;
ALTER TABLE card_dependency_wait ADD CONSTRAINT fk_card_dependency_wait_project
    FOREIGN KEY (project_id) REFERENCES board_project(project_id) ON DELETE CASCADE;

ALTER INDEX idx_agent_run_tenant_card          RENAME TO idx_agent_run_project_card;
ALTER INDEX idx_agent_run_tenant_card_state    RENAME TO idx_agent_run_project_card_state;
ALTER INDEX idx_agent_run_tenant_started       RENAME TO idx_agent_run_project_started;
ALTER INDEX idx_step_result_tenant_run         RENAME TO idx_step_result_project_run;
ALTER INDEX idx_step_result_tenant_card        RENAME TO idx_step_result_project_card;
ALTER INDEX idx_step_result_tenant_card_state  RENAME TO idx_step_result_project_card_state;
ALTER INDEX idx_step_result_tenant_started     RENAME TO idx_step_result_project_started;
ALTER TABLE step_result RENAME CONSTRAINT uq_step_result_tenant_run_step TO uq_step_result_project_run_step;

CREATE VIEW v_cache_hit_rate AS
 SELECT project_id,
    state_name,
    step_name,
    role,
    provider,
    count(*) AS total_invocations,
    count(*) FILTER (WHERE (execution_kind = 'cache_hit'::text)) AS cache_hits,
        CASE
            WHEN (count(*) = 0) THEN NULL::numeric
            ELSE ((100.0 * (count(*) FILTER (WHERE (execution_kind = 'cache_hit'::text)))::numeric) / (count(*))::numeric)
        END AS hit_rate_percent
   FROM step_result
  WHERE ((completed_at_utc IS NOT NULL) AND (execution_kind = ANY (ARRAY['full_run'::text, 'cache_hit'::text])))
  GROUP BY project_id, state_name, step_name, role, provider
;

CREATE VIEW v_evaluator_reliability AS
 WITH evaluator_steps AS (
         SELECT step_result.project_id,
            step_result.run_id,
            step_result.state_name,
            step_result.step_index,
            step_result.slot_index,
            step_result.role AS evaluator_role,
            step_result.provider AS evaluator_provider,
            step_result.model AS evaluator_model
           FROM step_result
          WHERE ((step_result.step_name ~~ '%:evaluator'::text) AND (step_result.candidate_group_id IS NULL) AND (step_result.outcome = 'COMPLETE'::text))
        ), winners AS (
         SELECT sr.project_id,
            sr.run_id,
            sr.state_name,
            sr.step_index,
            sr.slot_index,
            sr.winner_regressed
           FROM step_result sr
          WHERE ((sr.selected = true) AND (sr.candidate_group_id IS NOT NULL))
        )
 SELECT e.project_id,
    e.evaluator_role,
    e.evaluator_provider,
    count(*) AS total_verdicts,
    count(*) FILTER (WHERE (w.winner_regressed = true)) AS regressed_count,
        CASE
            WHEN (count(*) FILTER (WHERE (w.winner_regressed IS NOT NULL)) = 0) THEN NULL::numeric
            ELSE ((100.0 * (count(*) FILTER (WHERE (w.winner_regressed = true)))::numeric) / (count(*) FILTER (WHERE (w.winner_regressed IS NOT NULL)))::numeric)
        END AS regression_rate_percent
   FROM (evaluator_steps e
     LEFT JOIN winners w ON (((w.project_id = e.project_id) AND (w.run_id = e.run_id) AND (w.state_name = e.state_name) AND (w.step_index = e.step_index) AND (NOT (w.slot_index IS DISTINCT FROM e.slot_index)))))
  GROUP BY e.project_id, e.evaluator_role, e.evaluator_provider
;

CREATE VIEW v_slot_outcomes AS
 WITH per_group AS (
         SELECT step_result.project_id,
            step_result.candidate_group_id,
            step_result.state_name,
            step_result.step_index,
            step_result.slot_index,
            bool_or((step_result.selected = true)) AS slot_won
           FROM step_result
          WHERE ((step_result.candidate_group_id IS NOT NULL) AND (step_result.slot_index IS NOT NULL))
          GROUP BY step_result.project_id, step_result.candidate_group_id, step_result.state_name, step_result.step_index, step_result.slot_index
        )
 SELECT project_id,
    state_name,
    step_index,
    slot_index,
    count(*) AS total_invocations,
    count(*) FILTER (WHERE (slot_won = true)) AS wins,
    count(*) FILTER (WHERE ((slot_won IS NULL) OR (slot_won = false))) AS failures,
        CASE
            WHEN (count(*) = 0) THEN NULL::numeric
            ELSE ((100.0 * (count(*) FILTER (WHERE (slot_won = true)))::numeric) / (count(*))::numeric)
        END AS win_rate_percent
   FROM per_group
  GROUP BY project_id, state_name, step_index, slot_index
;

CREATE VIEW v_provider_role_metrics AS
 SELECT project_id,
    role,
    provider,
    count(*) AS total_runs,
    count(*) FILTER (WHERE (selected = true)) AS wins,
    count(*) FILTER (WHERE (selected IS NOT NULL)) AS runs_with_decision,
        CASE
            WHEN (count(*) FILTER (WHERE (selected IS NOT NULL)) = 0) THEN NULL::numeric
            ELSE ((100.0 * (count(*) FILTER (WHERE (selected = true)))::numeric) / (count(*) FILTER (WHERE (selected IS NOT NULL)))::numeric)
        END AS win_rate_percent,
    avg(quality_score) FILTER (WHERE (quality_score IS NOT NULL)) AS avg_quality_score,
    avg(EXTRACT(epoch FROM (completed_at_utc - started_at_utc))) AS avg_duration_seconds,
    sum(cost_usd) AS total_cost_usd,
    avg(cost_usd) FILTER (WHERE (cost_usd IS NOT NULL)) AS avg_cost_usd,
    sum(input_tokens) AS total_input_tokens,
    sum(output_tokens) AS total_output_tokens,
    avg(input_tokens) FILTER (WHERE (input_tokens IS NOT NULL)) AS avg_input_tokens,
    avg(output_tokens) FILTER (WHERE (output_tokens IS NOT NULL)) AS avg_output_tokens,
    sum(cache_read_tokens) AS total_cache_read_tokens,
    sum(cache_creation_tokens) AS total_cache_creation_tokens,
    count(*) FILTER (WHERE (structurer_fallback_used = true)) AS structurer_fallback_count,
        CASE
            WHEN (count(*) = 0) THEN NULL::numeric
            ELSE ((100.0 * (count(*) FILTER (WHERE (structurer_fallback_used = true)))::numeric) / (count(*))::numeric)
        END AS structurer_fallback_rate_percent
   FROM step_result
  WHERE ((candidate_group_id IS NOT NULL) AND (completed_at_utc IS NOT NULL))
  GROUP BY project_id, role, provider
;

CREATE VIEW v_candidate_outcomes AS
 SELECT project_id,
    candidate_group_id,
    run_id,
    card_id,
    state_name,
    step_name,
    slot_index,
    candidate_index,
    role,
    provider,
    model,
    outcome,
    selected,
    quality_score,
    evaluator_reasoning,
    cost_usd,
    input_tokens,
    output_tokens,
    cache_read_tokens,
    cache_creation_tokens,
    structurer_fallback_used,
    winner_regressed,
    started_at_utc,
    completed_at_utc,
    EXTRACT(epoch FROM (completed_at_utc - started_at_utc)) AS duration_seconds
   FROM step_result
  WHERE ((candidate_group_id IS NOT NULL) AND (completed_at_utc IS NOT NULL))
;

CREATE VIEW v_card_rework AS
 SELECT project_id,
    card_id,
    state_name,
    count(*) AS entry_count,
    (count(*) - 1) AS rework_count
   FROM agent_run
  WHERE (outcome IS NOT NULL)
  GROUP BY project_id, card_id, state_name
 HAVING (count(*) > 1)
;

CREATE VIEW v_card_metrics AS
 SELECT project_id,
    card_id,
    min(started_at_utc) AS first_run_start,
    max(completed_at_utc) AS last_run_end,
    EXTRACT(epoch FROM (max(completed_at_utc) - min(started_at_utc))) AS cycle_time_seconds,
    sum(EXTRACT(epoch FROM (completed_at_utc - started_at_utc))) AS working_time_seconds,
    (EXTRACT(epoch FROM (max(completed_at_utc) - min(started_at_utc))) - sum(EXTRACT(epoch FROM (completed_at_utc - started_at_utc)))) AS waiting_time_seconds,
    count(*) AS total_runs,
    max(estimate) AS estimate
   FROM agent_run
  WHERE (completed_at_utc IS NOT NULL)
  GROUP BY project_id, card_id
;

CREATE VIEW v_step_duration AS
 SELECT project_id,
    id,
    run_id,
    card_id,
    state_name,
    step_name,
    step_index,
    role,
    model,
    provider,
    outcome,
    candidate_group_id,
    candidate_index,
    slot_index,
    selected,
    quality_score,
    cost_usd,
    input_tokens,
    output_tokens,
    cache_read_tokens,
    cache_creation_tokens,
    fast_path_hit,
    structurer_fallback_used,
    evaluator_prompt_chars,
    winner_regressed,
    started_at_utc,
    completed_at_utc,
    EXTRACT(epoch FROM (completed_at_utc - started_at_utc)) AS duration_seconds
   FROM step_result
  WHERE (completed_at_utc IS NOT NULL)
;

CREATE VIEW v_run_metrics AS
 SELECT project_id,
    run_id,
    card_id,
    state_name,
    agent_identity,
    git_branch,
    total_steps,
    completed_steps,
    outcome,
    error_detail,
    failure_reason,
    estimate,
    started_at_utc,
    completed_at_utc,
    EXTRACT(epoch FROM (completed_at_utc - started_at_utc)) AS duration_seconds,
    (outcome = 'COMPLETE'::text) AS is_complete,
    (outcome = 'ERROR'::text) AS is_error,
    (failure_reason = 'RATE_LIMIT'::text) AS is_rate_limited
   FROM agent_run
  WHERE (completed_at_utc IS NOT NULL)
;
