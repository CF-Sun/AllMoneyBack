using System.Threading.RateLimiting;

namespace AllMoneyBack.Web.Infrastructure;

/// <summary>
/// [新增] 對話記帳限流（SA 15.3、15.7，資安 Medium）：依 user id 分區，固定視窗每分鐘 10 次，網站與 LINE 共用同一個額度。
/// 記憶體內限流，每個執行個體各自計算（最多 2 個執行個體，實際上限最多 2 倍）。
/// </summary>
public sealed class ChatRateLimiter : IDisposable
{
    public const int DefaultPermitsPerMinute = 10;

    private readonly PartitionedRateLimiter<long> _limiter;

    public ChatRateLimiter(int permitsPerMinute = DefaultPermitsPerMinute)
    {
        _limiter = PartitionedRateLimiter.Create<long, long>(userId => RateLimitPartition.GetFixedWindowLimiter(userId, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permitsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true,
        }));
    }

    /// <summary>取得一次額度；超過上限回 false（不呼叫 Claude）</summary>
    public bool TryAcquire(long userId)
    {
        using var lease = _limiter.AttemptAcquire(userId);
        return lease.IsAcquired;
    }

    public void Dispose() => _limiter.Dispose();
}
