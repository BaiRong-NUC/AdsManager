-- 在云端生成批内安装键, 保留测试标记用于排除整次安装. 参数白名单避免下载无关字段.
WITH raw AS (
  SELECT TO_HEX(SHA256(TO_JSON_STRING(STRUCT(@salt AS salt, stream_id, user_pseudo_id)))) AS user_key,
    event_name, event_date, event_timestamp, app_info.version AS app_version, geo.country AS geo_country,
    event_name = 'ls_test_device' OR EXISTS (
      SELECT 1 FROM UNNEST(event_params) WHERE REGEXP_CONTAINS(LOWER(key), r'debug|test|^_dbg$')
    ) AS test_event,
    -- 决策和快照共用历史字段名, 按各自事件读取, 不能跨事件补齐待结算的末价.
    ARRAY(SELECT AS STRUCT key, value FROM UNNEST(event_params) WHERE key IN (
      'decision_id', 'decision_time_ms', 'decision_country', 'ad_format', 'policy_version', 'config_version',
      'target_tier', 'is_probe', 'selection_reason', 'reference_ecpm', 'normal_tier', 'probe_multiplier',
      'probe_ecpm', 'probe_tier', 'ecpm_lag_1', 'ecpm_lag_2', 'ecpm_lag_3', 'window_ms', 'decay_rate', 'decline_count',
      'base_ready', 'probe_count_24h', 'seconds_since_probe', 'normal_shows_since_probe', 'last_probe_result',
      'snapshot_version', 'model_version', 'through_sequence', 'input_status', 'inventory_state', 'recent_shows',
      'device_brand', 'os_version', 'language', 'install_days', 'active_days_7d', 'session_duration', 'play_time_today',
      'ecpm_mean_3', 'ecpm_mean_10', 'ecpm_std_10', 'seconds_since_last_ad',
      'session_ad_count', 'today_ad_count', 'history_ad_count',
      'ad_unit_name', 'ad_unique_id', 'request_time_ms', 'load_reason', 'actual_tier', 'parent_load_id',
      'predicted_value', 'success', 'load_duration_ms', 'ad_source', 'value', 'retry_times', 'code', 'message',
      'network_response_version', 'network_response_count', 'network_response_truncated', 'network_responses',
      'network_responses_2', 'network_responses_3', 'network_responses_4', 'network_responses_5',
      'network_responses_6', 'network_responses_7', 'network_responses_8',
      'show_id', 'event_id', 'status_time_ms', 'placement', 'show_status', 'level_id', 'unit_id', 'flag',
      'is_first_opportunity', 'target_ready', 'load_decision_id', 'is_fallback', 'fallback_reason',
      'reject_reason', 'show_wait_ms', 'is_ready', 'revenue_id', 'ad_platform', 'currency', 'reward_type'
    )) AS event_params
  FROM `__DATASET__.__TABLES__*`
  WHERE _TABLE_SUFFIX BETWEEN @start AND @through AND event_date BETWEEN @start AND @through
    AND platform = @platform AND stream_id IS NOT NULL AND NULLIF(user_pseudo_id, '') IS NOT NULL
    AND event_name IN ('ls_ad_decision', 'ls_ad_snapshot', 'ls_ad_request', 'ls_ad_load',
                       'ls_ad_opportunity', 'ls_fail_display', 'ad_impression', 'ls_test_device')
),
-- 每个 SDK 运行内的决策、加载、展示和收益 ID 共用随机前缀. 排除没有 SDK 关联键的旧收益.
scoped AS (
  SELECT * EXCEPT(test_event),
    (SELECT MAX(SPLIT(value.string_value, '-')[SAFE_OFFSET(0)]) FROM UNNEST(event_params)
      WHERE key IN ('decision_id', 'show_id', 'ad_unique_id')) AS run_id,
    (SELECT MAX(value.string_value) FROM UNNEST(event_params) WHERE key = 'ad_format') AS ad_format
  FROM raw
  QUALIFY COUNTIF(test_event) OVER (PARTITION BY user_key) = 0
)
-- 按运行分批交给训练端, 避免全量排序和多路明细连接的行数膨胀. 快照单独保留并按决策键匹配格式.
SELECT user_key, ARRAY_AGG(STRUCT(event_name, event_date, event_timestamp, app_version, geo_country, event_params)
  ORDER BY event_timestamp) AS events
FROM scoped
WHERE run_id IS NOT NULL AND (event_name = 'ls_ad_snapshot' OR ad_format IN UNNEST(@formats))
GROUP BY user_key, run_id
HAVING COUNTIF(event_name = 'ls_ad_decision' AND event_date <= @target) > 0
