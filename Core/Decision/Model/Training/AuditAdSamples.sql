-- 替换项目和数据集, 传入字符串 @app_id, @start_suffix 和 @end_suffix (属性时区 YYYYMMDD).
-- 只读完整日表. 两端多取一天核查迟到结果, 边界缺口不能直接视为失败或零收益.
WITH raw AS (
  SELECT stream_id, app_info.version AS app_version, event_timestamp, event_name,
    user_pseudo_id,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'tracking_session_id') AS session_id,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'event_id') AS eid,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'source_event_id') AS source_id,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'event_type') AS kind,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'ad_format') AS fmt,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'sample_kind') AS snapshot,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'load_id') AS load_id,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'show_id') AS show_id,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'revenue_id') AS revenue_id,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'config_version') AS config_version,
    (SELECT value.int_value FROM UNNEST(event_params) WHERE key = 'tier_count') AS tiers,
    (SELECT value.int_value FROM UNNEST(event_params) WHERE key = 'candidate_tier') AS tier,
    (SELECT COALESCE(value.double_value, value.float_value, value.int_value)
       FROM UNNEST(event_params) WHERE key = 'floor_usd') AS floor_usd,
    (SELECT COALESCE(value.double_value, value.float_value, value.int_value)
       FROM UNNEST(event_params) WHERE key = 'revenue_usd') AS revenue,
    (SELECT MAX(COALESCE(value.int_value, SAFE_CAST(value.string_value AS INT64)))
       FROM UNNEST(event_params) WHERE key IN ('debug_event', 'is_test')
         AND (key = 'is_test' OR COALESCE(value.int_value, SAFE_CAST(value.string_value AS INT64)) = 1)) AS test_flag
  FROM `your-project.analytics_000000000.events_*`
  WHERE _TABLE_SUFFIX BETWEEN @start_suffix AND @end_suffix
    AND app_info.id = @app_id
    AND event_name IN ('ls_ad_event', 'ls_ad_sample', 'ls_ad_environment', 'ls_ad_candidate', 'ls_ad_player')
), marked AS (
  -- 先识别整个运行周期的测试流量, 缺少标记时独立报告.
  SELECT *, MAX(test_flag) OVER (PARTITION BY stream_id, session_id) AS session_test,
    ROW_NUMBER() OVER (PARTITION BY stream_id, eid ORDER BY event_timestamp) AS copy_no
  FROM raw
), classified AS (
  SELECT *, CASE WHEN session_id IS NULL OR eid IS NULL THEN 'invalid_key'
    WHEN session_test = 1 THEN 'test' WHEN session_test = 0 THEN 'production' ELSE 'unknown' END AS cohort,
    eid IS NOT NULL AND copy_no = 1 AND session_id IS NOT NULL AS keep_row
  FROM marked
), checked AS (
  -- 每个快照分别核对候选. 按原事件计算窗口, 避免一对多连接放大请求数.
  SELECT *,
    COUNT(DISTINCT tier) OVER sample_window AS candidates,
    MAX(tier) OVER sample_window AS highest,
    MIN(tier) OVER sample_window AS lowest,
    COUNTIF(event_name = 'ls_ad_environment') OVER sample_window AS environments,
    COUNTIF(event_name = 'ls_ad_player') OVER sample_window AS players,
    COUNTIF(event_name = 'ls_ad_sample' AND snapshot = 'current') OVER origin AS current_rows,
    COUNTIF(event_name = 'ls_ad_sample' AND snapshot = 'prediction') OVER origin AS prediction_rows,
    COUNTIF(kind IN ('LoadSucceeded', 'LoadFailed')) OVER loading AS load_results,
    COUNTIF(kind = 'ShowRequested') OVER showing AS requests,
    COUNTIF(kind IN ('ShowRejected', 'ShowFailed', 'ShowClosed')) OVER showing AS endings,
    COUNTIF(kind = 'RevenuePaid' AND revenue_id IS NOT NULL AND revenue >= 0) OVER showing AS paid
  FROM classified WHERE keep_row
  WINDOW sample_window AS (PARTITION BY stream_id, session_id, COALESCE(source_id, eid), snapshot),
    origin AS (PARTITION BY stream_id, session_id, COALESCE(source_id, eid)),
    loading AS (PARTITION BY stream_id, session_id, COALESCE(load_id, eid)),
    showing AS (PARTITION BY stream_id, session_id, COALESCE(show_id, eid))
), audit AS (
  -- 重复行和缺键行只参与原始量校验, 流量分组和版本保留在最终结果中.
  SELECT stream_id, app_version, fmt, cohort, user_pseudo_id, eid, copy_no, keep_row,
    event_name, kind, tiers, candidates, highest, lowest, environments, current_rows, prediction_rows,
    tier, floor_usd, config_version, load_id, load_results, show_id, requests, endings, paid, players
  FROM checked
  UNION ALL
  SELECT stream_id, app_version, fmt, cohort, user_pseudo_id, eid, copy_no, keep_row,
    NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL
  FROM classified WHERE NOT keep_row
)
SELECT stream_id, app_version, fmt, cohort, COUNT(*) AS raw_rows,
  COUNTIF(eid IS NOT NULL AND copy_no > 1) AS duplicate_rows, COUNTIF(keep_row) AS unique_rows,
  COUNTIF(keep_row AND user_pseudo_id IS NULL) AS missing_install_key,
  COUNTIF(kind = 'DecisionSelected') AS decisions,
  COUNTIF(kind = 'DecisionSelected' AND prediction_rows != 1) AS missing_or_multiple_predictions,
  COUNTIF(kind IN ('DecisionSelected', 'LoadRequested', 'ShowRequested') AND current_rows != 1) AS bad_current,
  COUNTIF(event_name = 'ls_ad_sample' AND (tiers IS NULL OR tiers < 1 OR tiers != candidates
    OR highest != tiers OR lowest != 1)) AS bad_candidates,
  COUNTIF(event_name = 'ls_ad_candidate' AND tier > 1 AND floor_usd IS NULL) AS missing_floor,
  COUNTIF(event_name = 'ls_ad_sample' AND environments != 1) AS bad_environment,
  -- 玩家快照可选, 仅报告覆盖量, 未授权时不视为异常.
  COUNTIF(event_name = 'ls_ad_sample') AS snapshots,
  COUNTIF(event_name = 'ls_ad_sample' AND players = 1) AS snapshots_with_player,
  COUNTIF(event_name = 'ls_ad_environment' AND config_version IS NULL) AS missing_config,
  COUNTIF(kind = 'LoadRequested') AS loads,
  COUNTIF(kind = 'LoadRequested' AND (load_id IS NULL OR load_results != 1)) AS bad_load_chain,
  COUNTIF(kind = 'ShowRequested') AS opportunities,
  COUNTIF(kind = 'ShowRequested' AND (show_id IS NULL OR endings != 1 OR requests != 1)) AS bad_show_chain,
  COUNTIF(kind = 'ShowSucceeded') AS impressions,
  COUNTIF(kind IN ('ShowSucceeded', 'RevenuePaid') AND (show_id IS NULL OR requests != 1)) AS orphan_results,
  COUNTIF(kind = 'RevenueUnmatched') AS unmatched_revenue,
  SAFE_DIVIDE(COUNTIF(kind = 'ShowSucceeded' AND show_id IS NOT NULL AND requests = 1 AND paid > 0),
              COUNTIF(kind = 'ShowSucceeded')) AS revenue_coverage
FROM audit GROUP BY stream_id, app_version, fmt, cohort
ORDER BY stream_id, app_version, fmt, cohort
