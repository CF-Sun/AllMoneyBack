using AllMoneyBack.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Receipts;

/// <summary>用量計數的增量（每個欄位加多少）</summary>
public sealed record UsageDelta
{
    public int Cards { get; init; }
    public int Asked { get; init; }
    public int Rejected { get; init; }
    public int Edited { get; init; }
    public int Confirmed { get; init; }
    public int Cancelled { get; init; }
    public int QrUsed { get; init; }
    public int QrMismatch { get; init; }
    public long InputTokens { get; init; }
    public long OutputTokens { get; init; }
}

/// <summary>
/// [新增] V008 每日照片額度與營運計數（SA 收據照片 3.5、D123、D124）。全部是單句參數化 SQL，跨執行個體準確。
/// </summary>
public class ReceiptUsageService(IAppDb db)
{
    /// <summary>原子計數：沒有回傳列＝已達上限（ON CONFLICT DO UPDATE … WHERE photos &lt; 上限）</summary>
    public async Task<bool> TryConsumeAsync(long me, DateOnly today, int limit, CancellationToken ct = default)
    {
        if (limit < 1) return false;
        var rows = await db.Database.SqlQuery<int>($"""
            INSERT INTO receipt_photo_usage (user_id, usage_date, photos) VALUES ({me}, {today}, 1)
            ON CONFLICT (user_id, usage_date) DO UPDATE
               SET photos = receipt_photo_usage.photos + 1, updated_at = now()
             WHERE receipt_photo_usage.photos < {limit}
            RETURNING photos AS "Value"
            """).ToListAsync(ct);
        return rows.Count > 0;
    }

    /// <summary>系統端失敗扣回（photos − 1、failed ＋ 1）</summary>
    public Task RefundAsync(long me, DateOnly today, CancellationToken ct = default)
        => db.Database.ExecuteSqlAsync($"""
            UPDATE receipt_photo_usage SET photos = GREATEST(photos - 1, 0), failed = failed + 1, updated_at = now()
             WHERE user_id = {me} AND usage_date = {today}
            """, ct);

    /// <summary>累加計數（沒有那一天的列就建一列，photos 不動）</summary>
    public Task AddAsync(long me, DateOnly day, UsageDelta d, CancellationToken ct = default)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO receipt_photo_usage (user_id, usage_date, cards, asked, rejected, edited, confirmed, cancelled,
                                             qr_used, qr_mismatch, input_tokens, output_tokens)
            VALUES ({me}, {day}, {d.Cards}, {d.Asked}, {d.Rejected}, {d.Edited}, {d.Confirmed}, {d.Cancelled},
                    {d.QrUsed}, {d.QrMismatch}, {d.InputTokens}, {d.OutputTokens})
            ON CONFLICT (user_id, usage_date) DO UPDATE SET
                cards = receipt_photo_usage.cards + EXCLUDED.cards,
                asked = receipt_photo_usage.asked + EXCLUDED.asked,
                rejected = receipt_photo_usage.rejected + EXCLUDED.rejected,
                edited = receipt_photo_usage.edited + EXCLUDED.edited,
                confirmed = receipt_photo_usage.confirmed + EXCLUDED.confirmed,
                cancelled = receipt_photo_usage.cancelled + EXCLUDED.cancelled,
                qr_used = receipt_photo_usage.qr_used + EXCLUDED.qr_used,
                qr_mismatch = receipt_photo_usage.qr_mismatch + EXCLUDED.qr_mismatch,
                input_tokens = receipt_photo_usage.input_tokens + EXCLUDED.input_tokens,
                output_tokens = receipt_photo_usage.output_tokens + EXCLUDED.output_tokens,
                updated_at = now()
            """, ct);
}
