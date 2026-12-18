-- 历史只保留展示、测试标识、会话起点以及每日首个活跃事件.
SELECT * FROM parsed
WHERE test_event OR event_name IN ('ad_impression','session_start') OR active
QUALIFY test_event OR event_name IN ('ad_impression','session_start') OR
  ROW_NUMBER() OVER (PARTITION BY user_key,event_date,active ORDER BY event_timestamp)=1
