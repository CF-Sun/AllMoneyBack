-- 收據照片記帳（V008_ReceiptPhoto）營運與驗收查詢（收據照片記帳 SA 3.5、D124）
-- 用法：psql -v in_price=0.10 -v out_price=0.50 -v fx=32 -f docs/dev/receipt-usage.sql
--   in_price／out_price＝每百萬 Token 美元價（Haiku 5.5：0.10／0.50；Haiku 4.5：1.00／5.00），fx＝美元兌新台幣匯率
-- 只讀計數與 Token，不含任何單據內容。

\if :{?in_price} \else \set in_price 0.10 \endif
\if :{?out_price} \else \set out_price 0.50 \endif
\if :{?fx} \else \set fx 32 \endif

-- 【營運】全站最近 30 天每日照片用量與費用估算（US-62-4）
SELECT usage_date,
       count(*)                AS users,
       sum(photos)             AS photos,
       sum(cards)              AS cards,
       sum(asked)              AS asked,
       sum(rejected)           AS rejected,
       sum(failed)             AS failed,
       sum(confirmed)          AS confirmed,
       sum(cancelled)          AS cancelled,
       sum(edited)             AS edited,
       sum(qr_used)            AS qr_used,
       sum(qr_mismatch)        AS qr_mismatch,
       sum(input_tokens)       AS input_tokens,
       sum(output_tokens)      AS output_tokens,
       round((sum(input_tokens) * :in_price + sum(output_tokens) * :out_price) / 1e6 * :fx, 2) AS est_twd,
       round((sum(input_tokens) * :in_price + sum(output_tokens) * :out_price) / 1e6 * :fx
             / NULLIF(sum(photos) + sum(failed), 0), 3)                                         AS est_twd_per_photo
  FROM receipt_photo_usage
 WHERE usage_date >= (now() AT TIME ZONE 'Asia/Taipei')::date - 30
 GROUP BY usage_date ORDER BY usage_date DESC;

-- 【驗收】未確認不入帳：開著的卡片不可連到紀錄（應為 0 列）
SELECT id FROM receipt_draft WHERE status IN ('pending', 'ask_amount', 'ask_paid') AND record_id IS NOT NULL;

-- 【驗收】只記一筆：每張已確認卡片最多一筆紀錄（應為 0 列）
SELECT record_id, count(*) FROM receipt_draft WHERE record_id IS NOT NULL GROUP BY 1 HAVING count(*) > 1;

-- 【驗收】結束的卡片沒有殘留內容（應為 0 列）
SELECT id FROM receipt_draft
 WHERE status IN ('confirmed', 'cancelled', 'expired')
   AND num_nonnulls(amount, amount_candidates, record_date, merchant, note, invoice_number) > 0;

-- 【驗收】過期太久沒清（purge-trash 跑過後應為 0 列）
SELECT id, status, expires_at FROM receipt_draft WHERE expires_at < now() - interval '1 day';
