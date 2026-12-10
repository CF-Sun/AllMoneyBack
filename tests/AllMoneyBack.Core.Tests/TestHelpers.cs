using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Infrastructure.Data;
using AllMoneyBack.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace AllMoneyBack.Core.Tests;

public class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}

public class FakeLine : ILineMessaging
{
    public List<(string To, string Text)> Pushes { get; } = [];
    public List<(string Token, IReadOnlyList<JsonObject> Messages)> Replies { get; } = [];
    public bool IsConfigured => true;

    public Task<bool> ReplyAsync(string replyToken, IReadOnlyList<JsonObject> messages, CancellationToken ct = default)
    {
        Replies.Add((replyToken, messages));
        return Task.FromResult(true);
    }

    public Task<bool> PushAsync(string to, IReadOnlyList<JsonObject> messages, CancellationToken ct = default) => Task.FromResult(true);

    public Task<bool> StartLoadingAsync(string userId, int seconds, CancellationToken ct = default) => Task.FromResult(true);

    public Task<LineContent> GetContentAsync(string messageId, long maxBytes, CancellationToken ct = default)
        => Task.FromResult(new LineContent(ContentStatus.Gone));

    public Task<bool> PushTextAsync(string to, string text, CancellationToken ct = default)
    {
        Pushes.Add((to, text));
        return Task.FromResult(true);
    }
}

/// <summary>依序回傳預先排好的 Claude 回應</summary>
public class FakeClaude(params JsonObject[] responses) : IClaudeClient
{
    private readonly Queue<JsonObject> _responses = new(responses);
    public List<JsonObject> Requests { get; } = [];
    public bool IsConfigured => true;

    public Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default)
    {
        Requests.Add((JsonObject)request.DeepClone());
        return Task.FromResult(_responses.Dequeue());
    }
}

/// <summary>以同一個 DbContext 組出所有 Core 服務</summary>
public sealed class Services : IAsyncDisposable
{
    public AppDbContext Db { get; }
    public FakeClock Clock { get; }
    public AppTime Time { get; }
    public FakeLine Line { get; } = new();
    public AuditService Audit { get; }
    public UserService Users { get; }
    public CategoryService Categories { get; }
    public LedgerStats Stats { get; }
    public DashboardService Dashboard { get; }
    public RecordService Records { get; }
    public AccountService Accounts { get; }
    public ReportService Reports { get; }
    public SettingService Settings { get; }
    public BudgetService Budget { get; }
    public TransferService Transfers { get; }
    public BalanceService Balances { get; }
    public RecurringService Recurrings { get; } // [新增] V007
    public Receipts.ReceiptOptions ReceiptOptions { get; } = new(); // [新增] V008
    public Receipts.ReceiptUsageService ReceiptUsage { get; }
    public Receipts.ReceiptDraftService Drafts { get; }

    public Services(TestDatabase tdb, DateTimeOffset? now = null)
    {
        Db = tdb.CreateContext();
        Clock = new FakeClock(now ?? new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.Zero));
        Time = new AppTime(Clock);
        Audit = new AuditService(Db);
        Users = new UserService(Db, Audit, Time);
        Categories = new CategoryService(Db, Audit, Time);
        Stats = new LedgerStats(Db);
        Dashboard = new DashboardService(Db, Stats, Users, Time);
        Records = new RecordService(Db, Audit, Time);
        Accounts = new AccountService(Db, Audit, Time);
        Reports = new ReportService(Db);
        Settings = new SettingService(Db, Time);
        Budget = new BudgetService(Db, Line, Time, NullLogger<BudgetService>.Instance);
        Transfers = new TransferService(Db, Audit, Time);
        Balances = new BalanceService(Db, Audit, Time);
        Recurrings = new RecurringService(Db, Records, Transfers, Budget, Line, Audit, Time, NullLogger<RecurringService>.Instance);
        ReceiptUsage = new Receipts.ReceiptUsageService(Db);
        Drafts = new Receipts.ReceiptDraftService(Db, Records, Accounts, ReceiptUsage, Budget, new ChatHistory(Db), Time, ReceiptOptions);
    }

    /// <summary>[新增] V007：把假時鐘設成台北某一天的中午</summary>
    public void SetToday(DateOnly d) => Clock.UtcNow = new DateTimeOffset(d.Year, d.Month, d.Day, 4, 0, 0, TimeSpan.Zero);

    public ChatService Chat(IClaudeClient claude) => new(claude, new ChatHistory(Db), Categories, Records, Budget, Accounts, Transfers, Time,
        new ChatOptions(), NullLogger<ChatService>.Instance);

    /// <summary>[新增] V008：帶確認卡片服務（LINE 通道會列出開著的卡片、加卡片工具）</summary>
    public ChatService ChatWithDrafts(IClaudeClient claude) => new(claude, new ChatHistory(Db), Categories, Records, Budget, Accounts, Transfers, Time,
        new ChatOptions(), NullLogger<ChatService>.Instance, Drafts);

    /// <summary>建立主管理員與一般使用者；每個形式建主分類「現金」「轉帳」，兩者底下各有子分類「泌乳」「臨托」</summary>
    public async Task<(AppUser Admin, AppUser User)> SeedAsync()
    {
        var admin = await Users.SignInAsync("Uadmin", "主管理員", null);
        var user = await Users.SignInAsync("Uuser", "一般人", null);
        await Users.ChangeStatusAsync(admin.Id, user.Id, UserAction.Approve);
        foreach (var t in new[] { TxnType.Expense, TxnType.Income })
        {
            foreach (var main in new[] { "現金", "轉帳" })
            {
                var m = await Categories.CreateMainAsync(admin.Id, t, main);
                await Categories.CreateSubAsync(admin.Id, m.Id, "泌乳");
                await Categories.CreateSubAsync(admin.Id, m.Id, "臨托");
            }
        }

        Db.ClearTracker();
        return (admin, (await Users.FindAsync(user.Id))!);
    }

    public async Task<int> MainIdAsync(TxnType t, string name)
        => (await Categories.TreeAsync(t, true)).Single(x => x.Name == name).Id;

    public async Task<int> SubIdAsync(TxnType t, string main, string sub)
        => (await Categories.TreeAsync(t, true)).Single(x => x.Name == main).Subs.Single(x => x.Name == sub).Id;

    public ValueTask DisposeAsync() => Db.DisposeAsync();
}
