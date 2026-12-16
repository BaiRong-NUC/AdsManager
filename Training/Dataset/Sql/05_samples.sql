-- 标识、平台和渠道只作检查. 实际价格只作标签.
SELECT sample_id,user_key,event_timestamp,event_date,app_version,
  IFNULL(user_first_touch_timestamp < UNIX_MICROS(TIMESTAMP(PARSE_DATE('%Y%m%d',@start))),TRUE) AS history_truncated,
  platform,traffic_source,country,device_brand,os_version,language,ad_format,
  install_days,active_days_7d,session_duration,play_time_today,
  recent[SAFE_OFFSET(0)] AS ecpm_lag_1, recent[SAFE_OFFSET(1)] AS ecpm_lag_2, recent[SAFE_OFFSET(2)] AS ecpm_lag_3,
  (SELECT AVG(amount) FROM UNNEST(recent) AS amount WITH OFFSET AS pos WHERE pos<3) AS ecpm_mean_3,
  (SELECT AVG(amount) FROM UNNEST(recent) AS amount) AS ecpm_mean_10,
  (SELECT STDDEV_POP(CAST(amount AS NUMERIC)) FROM UNNEST(recent) AS amount) AS ecpm_std_10,
  seconds_since_last_ad,session_ad_count,today_ad_count,history_ad_count,price AS target_ecpm
FROM windows
