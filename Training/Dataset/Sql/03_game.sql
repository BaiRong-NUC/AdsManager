-- 只用 T 之前的事件. 每天第一次活跃贡献 1, 同局后续有效终值只补差额.
game AS (
  SELECT *,
    COUNTIF(active AND day_rank=1 AND event_date>=@week) OVER prior AS active_days_7d,
    IF(session_id IS NOT NULL, DIV(event_timestamp - MIN(IF(event_name='session_start',event_timestamp,NULL))
      OVER (PARTITION BY user_key,session_id ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING),1000000),NULL) AS session_duration,
    CAST(FLOOR(IFNULL(SUM(play_delta) OVER prior,0)/1000) AS INT64) AS play_time_today
  FROM fixed
  WHERE is_ad OR (active AND day_rank=1) OR event_name='session_start' OR round_id IS NOT NULL
  WINDOW prior AS (PARTITION BY user_key ORDER BY event_timestamp RANGE BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING)
),
