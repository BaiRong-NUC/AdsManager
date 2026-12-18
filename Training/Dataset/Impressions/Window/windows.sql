-- 日窗口不包含当日, 当日窗口严格排除同微秒记录.
game AS (
  SELECT *, UNIX_DATE(PARSE_DATE('%Y%m%d',event_date)) AS day_number,
    COUNTIF(active AND day_rank=1) OVER (PARTITION BY user_key ORDER BY UNIX_DATE(PARSE_DATE('%Y%m%d',event_date))
       RANGE BETWEEN 6 PRECEDING AND 1 PRECEDING) + COUNTIF(active AND day_rank=1) OVER earlier AS active_days_7d,
    IF(session_id IS NOT NULL, DIV(event_timestamp - MIN(IF(event_name='session_start',event_timestamp,NULL))
      OVER (PARTITION BY user_key,session_id ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING),1000000),NULL) AS session_duration,
    CAST(FLOOR(IFNULL(SUM(play_delta) OVER earlier,0)/1000) AS INT64) AS play_time_today
  FROM fixed
  WHERE is_ad OR (active AND day_rank=1) OR event_name='session_start' OR round_id IS NOT NULL
  WINDOW earlier AS (PARTITION BY user_key,event_date ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING)
),
displays AS (
  SELECT *, (event_timestamp-COALESCE(MAX(event_timestamp) OVER today, MAX(event_timestamp) OVER past))/1000000 AS seconds_since_last_ad,
    COUNT(*) OVER today AS today_ad_count,
    IF(session_id IS NULL,NULL,COUNT(*) OVER (PARTITION BY user_key,ad_format,session_id
      ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING)) AS session_ad_count,
    COUNT(price) OVER past + COUNT(price) OVER today AS history_ad_count
  FROM game WHERE is_ad
  WINDOW past AS (PARTITION BY user_key,ad_format ORDER BY day_number RANGE BETWEEN 30 PRECEDING AND 1 PRECEDING),
         today AS (PARTITION BY user_key,ad_format,event_date ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING)
),
prices AS (
  SELECT *, ARRAY_AGG(price) OVER (PARTITION BY user_key,ad_format
    ORDER BY event_timestamp,event_bundle_sequence_id,batch_event_index,sample_id ROWS BETWEEN 10 PRECEDING AND 1 PRECEDING) AS preceding_prices
  FROM displays WHERE price IS NOT NULL
),
windows AS (
  SELECT *, IF(history_ad_count=0,[],ARRAY_SLICE(ARRAY_REVERSE(FIRST_VALUE(preceding_prices) OVER (PARTITION BY user_key,ad_format,event_timestamp
    ORDER BY event_bundle_sequence_id,batch_event_index,sample_id)),0,history_ad_count-1)) AS recent
  FROM prices WHERE event_date>=@first
)
