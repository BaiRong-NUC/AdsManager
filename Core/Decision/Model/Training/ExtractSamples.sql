-- 每行对应 PDF Viewer 插屏或激励基线单元的一次真实美元收益回调. 日期取完整 GA4 日表.
-- 只导出训练需要的字段, 用应用内匿名键关联历史, 输出结果保存于本机 TMP/.
WITH app_events AS (
  SELECT stream_id, user_pseudo_id, event_date, event_timestamp, event_name,
    platform, device, event_params
  FROM `pdf-app-b39bb.analytics_553074468.events_*`
  WHERE _TABLE_SUFFIX BETWEEN '20261003' AND '20261202'
    AND app_info.id = 'com.octopus.pdf.viewer'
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
    EXISTS (SELECT 1 FROM test_users t WHERE t.stream_id = e.stream_id
      AND t.user_pseudo_id = e.user_pseudo_id) AS is_test,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'currency') AS currency,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'ad_format') AS source_format,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'ad_unit_name') AS unit,
    REGEXP_EXTRACT(device.operating_system_version, r'\d+') AS os_major,
    device.mobile_brand_name AS brand, device.mobile_model_name AS model,
    (SELECT value.string_value FROM UNNEST(event_params) WHERE key = 'revenue_id') AS revenue_id,
    (SELECT COALESCE(value.double_value, value.float_value, CAST(value.int_value AS FLOAT64))
      FROM UNNEST(event_params) WHERE key = 'value') * 1000 AS ecpm
  FROM app_events e
  WHERE event_name = 'ls_ad_impression'
), scoped AS (
  -- 与项目基线配置对应后再统计样本量. 给每条回调分配一个排除原因, 避免漏斗重复扣数.
  SELECT *, CASE
    WHEN is_test THEN 'test_device'
    WHEN NULLIF(user_pseudo_id, '') IS NULL THEN 'missing_user'
    WHEN currency IS DISTINCT FROM 'USD' THEN 'currency'
    WHEN NULLIF(revenue_id, '') IS NULL THEN 'missing_revenue_id'
    WHEN ecpm IS NULL OR ecpm < 0 OR IS_INF(ecpm) OR IS_NAN(ecpm) THEN 'invalid_value'
    ELSE 'valid' END AS quality
  FROM paid
  WHERE (source_format = 'interstitial' AND unit = 'ca-app-pub-2983753198316819/4383163713')
    OR (source_format = 'rewarded' AND unit = 'ca-app-pub-2983753198316819/3289573895')
), audited AS (
  -- 只在通过质量检查的记录中判定重复. 被排除的记录仅用于按日统计.
  SELECT *, CASE WHEN quality = 'valid' AND ROW_NUMBER() OVER (
    PARTITION BY stream_id, revenue_id, quality ORDER BY event_timestamp, user_pseudo_id, ecpm) > 1
    THEN 'duplicate' ELSE quality END AS disposition
  FROM scoped
)
-- 有效样本进入训练, 排除记录仅返回日期、广告格式和质量分类.
SELECT IF(disposition = 'valid', TO_HEX(SHA256(TO_JSON_STRING(STRUCT(stream_id, user_pseudo_id)))), NULL) AS user_key,
  IF(source_format = 'interstitial', 'INTER', 'REWARDED') AS ad_format,
  event_date, disposition, IF(disposition = 'valid', event_timestamp, NULL) AS event_timestamp,
  IF(disposition = 'valid', platform, NULL) AS platform, IF(disposition = 'valid', os_major, NULL) AS os_major,
  IF(disposition = 'valid', brand, NULL) AS brand, IF(disposition = 'valid', model, NULL) AS model,
  IF(disposition = 'valid', ecpm, NULL) AS ecpm, IF(disposition = 'valid', ROW_NUMBER() OVER (
    PARTITION BY stream_id, user_pseudo_id, event_timestamp ORDER BY revenue_id), NULL) AS tie_order
FROM audited
