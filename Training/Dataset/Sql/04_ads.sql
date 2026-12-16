-- 展示计数包含无有效价格的展示, 收益窗口只保留同格式有效美元价格.
displays AS (
  SELECT *,
    (event_timestamp-MAX(event_timestamp) OVER past)/1000000 AS seconds_since_last_ad,
    COUNTIF(event_date=@target) OVER past AS today_ad_count,
    IF(session_id IS NULL,NULL,COUNT(*) OVER (PARTITION BY user_key,ad_format,session_id
      ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING)) AS session_ad_count,
    COUNT(price) OVER past AS history_ad_count
  FROM game WHERE is_ad
  WINDOW past AS (PARTITION BY user_key,ad_format ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING)
),
prices AS (
  SELECT *, ARRAY_AGG(price) OVER (PARTITION BY user_key,ad_format
    ORDER BY event_timestamp,event_bundle_sequence_id,batch_event_index,sample_id ROWS BETWEEN 10 PRECEDING AND 1 PRECEDING) AS preceding_prices
  FROM displays WHERE price IS NOT NULL
),
-- 同微秒展示共享第一行的历史, 即使批次不同也不把并列价格当先验.
windows AS (
  SELECT *, ARRAY_REVERSE(FIRST_VALUE(preceding_prices) OVER (PARTITION BY user_key,ad_format,event_timestamp
    ORDER BY event_bundle_sequence_id,batch_event_index,sample_id)) AS recent
  FROM prices WHERE event_date=@target
)
