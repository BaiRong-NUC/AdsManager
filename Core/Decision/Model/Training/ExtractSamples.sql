-- 每行对应 PDF Viewer 插屏或激励基线单元的一次真实美元收益回调. 日期取完整 GA4 日表.
-- 只导出训练需要的字段, 用应用内匿名键关联历史, 输出结果保存于本机 TMP/.
WITH app_events AS (
  SELECT stream_id, user_pseudo_id, event_date, event_timestamp, event_name,
    platform, device, event_params
  FROM `pdf-app-b39bb.analytics_553074468.events_*`
  WHERE _TABLE_SUFFIX BETWEEN '20261003' AND '20261202'
    AND app_info.id = 'com.octopus.pdf.viewer'
    AND user_pseudo_id IS NOT NULL
), test_users AS (
  -- 排除时间窗内曾使用自测机或明确启用调试的安装, 覆盖同一安装后续无标记的事件.
  SELECT DISTINCT stream_id, user_pseudo_id
  FROM app_events
  WHERE device.mobile_model_name = 'SM-S9010'
    OR EXISTS (SELECT 1 FROM UNNEST(event_params) p WHERE p.key = 'debug_event'
      AND COALESCE(CAST(p.value.int_value AS STRING), p.value.string_value) = '1')
), paid AS (
  -- 每条收益只提取一次. 保留零收入, 从多种 GA4 数值类型读取同一个 value.
  SELECT e.stream_id, e.user_pseudo_id, event_date, event_timestamp, platform,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'ad_format') AS source_format,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'ad_unit_name') AS unit,
    REGEXP_EXTRACT(device.operating_system_version, r'\d+') AS os_major,
    device.mobile_brand_name AS brand, device.mobile_model_name AS model,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'revenue_id') AS revenue_id,
    (SELECT COALESCE(value.double_value, value.float_value, CAST(value.int_value AS FLOAT64))
      FROM UNNEST(event_params) WHERE key = 'value') * 1000 AS ecpm
  FROM app_events e
  WHERE event_name = 'ls_ad_impression'
    AND NOT EXISTS (SELECT 1 FROM test_users t WHERE t.stream_id = e.stream_id
      AND t.user_pseudo_id = e.user_pseudo_id)
    AND (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'currency') = 'USD'
)
-- 同一 stream 中的重复收益取最早回调. 序号仅用于相同时间戳的可重复排序.
SELECT TO_HEX(SHA256(TO_JSON_STRING(STRUCT(stream_id, user_pseudo_id)))) AS user_key,
  IF(source_format = 'interstitial', 'INTER', 'REWARDED') AS ad_format,
  event_date, event_timestamp, platform, os_major, brand, model, ecpm,
  ROW_NUMBER() OVER (PARTITION BY stream_id, user_pseudo_id, event_timestamp ORDER BY revenue_id) AS tie_order
FROM paid
WHERE NULLIF(revenue_id, '') IS NOT NULL AND ecpm >= 0 AND NOT IS_INF(ecpm) AND NOT IS_NAN(ecpm)
  -- 格式和基线 ID 成对校验. 奖励发放事件没有展示收入, 不能作收益标签.
  AND ((source_format = 'interstitial' AND unit = 'ca-app-pub-2983753198316819/4383163713')
    OR (source_format = 'rewarded' AND unit = 'ca-app-pub-2983753198316819/3289573895'))
QUALIFY ROW_NUMBER() OVER (PARTITION BY stream_id, revenue_id ORDER BY event_timestamp) = 1
