-- 仅从原始日表读取允许的字段, 广告历史与游戏活动共用一次扫描.
WITH raw AS (
  SELECT TO_HEX(SHA256(TO_JSON_STRING(STRUCT(@salt AS salt, stream_id, user_pseudo_id)))) AS user_key,
    event_date, event_timestamp, event_name, event_bundle_sequence_id, batch_event_index,
    user_first_touch_timestamp, platform, app_info.version AS app_version,
    geo.country AS country, device.mobile_brand_name AS device_brand,
    device.operating_system_version AS os_version, device.language AS language,
    traffic_source.source AS traffic_source,
    (SELECT AS STRUCT
       MAX(IF(key='ga_session_id', value.int_value, NULL)) AS session_id,
       MAX(IF(key='engagement_time_msec', value.int_value, NULL)) AS engaged,
       MAX(IF(key='unit_id', NULLIF(TRIM(value.string_value), ''), NULL)) AS round_id,
       MAX(IF(key='play_time', COALESCE(SAFE_CAST(value.string_value AS FLOAT64), value.double_value, value.int_value), NULL)) AS play_ms,
       MAX(IF(key='ad_format', UPPER(TRIM(value.string_value)), NULL)) AS ad_format,
       MAX(IF(key='ad_unit_name', value.string_value, NULL)) AS ad_unit,
       MAX(IF(key='currency', UPPER(TRIM(value.string_value)), NULL)) AS currency,
       MAX(IF(key='value', COALESCE(value.double_value, value.int_value, SAFE_CAST(value.string_value AS FLOAT64)), NULL)) AS usd,
       LOGICAL_OR(REGEXP_CONTAINS(LOWER(key), r'debug|test|^_dbg$')) AS debug_key
     FROM UNNEST(event_params)) AS params
  FROM `__DATASET__.events_intraday_*`
  WHERE _TABLE_SUFFIX BETWEEN @start AND @target AND event_date BETWEEN @start AND @target
    AND platform = @platform AND stream_id IS NOT NULL AND NULLIF(user_pseudo_id, '') IS NOT NULL
    AND event_timestamp > 0
    AND (event_name IN ('ad_impression','ls_test_device') OR event_date >= @week)
),
-- 无效价格仍可作为展示, 不进入价格序列. 先保留测试标记再过滤整个安装.
parsed AS (
  SELECT * EXCEPT(params), params.session_id, params.ad_format, params.ad_unit,
    event_name='ls_test_device' OR (event_name='ad_impression' AND params.debug_key) AS test_event,
    event_name IN ('level_start','level_end') OR IFNULL(params.engaged,0)>0 AS active,
    IF(event_name='level_end' AND event_date>=@first AND params.play_ms BETWEEN 0 AND 1e15,
       params.round_id, NULL) AS round_id,
    params.play_ms,
    IF(params.currency='USD' AND params.usd>=0 AND NOT IS_INF(params.usd*1000), params.usd*1000, NULL) AS price
  FROM raw
),
events AS (
  SELECT *, TO_HEX(SHA256(TO_JSON_STRING(STRUCT(user_key,event_timestamp,event_bundle_sequence_id,
    batch_event_index,ad_format,ad_unit,price)))) AS sample_id
  FROM parsed
  -- HISTORY_SOURCE
  WHERE test_event OR active OR event_name='session_start'
     OR (event_name='ad_impression' AND ad_format IN UNNEST(@formats))
  QUALIFY COUNTIF(test_event) OVER (PARTITION BY user_key)=0
    AND COUNTIF(event_date>=@first AND event_name='ad_impression' AND ad_format IN UNNEST(@formats)
      AND price IS NOT NULL) OVER (PARTITION BY user_key)>0
),
