-- 同一安装、同一微秒、批次、单元、格式和金额相同的记录近似去重.
ordered AS (
  SELECT *,
    ROW_NUMBER() OVER (PARTITION BY user_key,event_date,active ORDER BY event_timestamp,event_bundle_sequence_id,batch_event_index) AS day_rank,
    ROW_NUMBER() OVER (PARTITION BY event_name,sample_id ORDER BY session_id,app_version) AS duplicate_rank,
    LAG(play_ms) OVER (PARTITION BY user_key,event_date,round_id ORDER BY event_timestamp,event_bundle_sequence_id,batch_event_index,play_ms) AS prior_play
  FROM events
),
fixed AS (
  SELECT * EXCEPT(os_version,language),
    REGEXP_EXTRACT(os_version, r'[0-9]+') AS os_version,
    LOWER(REGEXP_EXTRACT(language, r'^[A-Za-z]+')) AS language,
    IF(event_timestamp>=user_first_touch_timestamp,
       DIV(event_timestamp-user_first_touch_timestamp,86400000000),NULL) AS install_days,
    IF(round_id IS NULL,0,play_ms-IFNULL(prior_play,0)) AS play_delta,
    event_name='ad_impression' AND ad_format IN UNNEST(@formats) AND duplicate_rank=1 AS is_ad
  FROM ordered
),
