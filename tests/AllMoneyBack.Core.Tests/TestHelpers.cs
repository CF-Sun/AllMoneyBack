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

    public Task ReplyAsync(string replyToken, IReadOnlyList<JsonObject> messages, CancellationToken ct = default)
    {
        Replies.Add((replyToken, messages));
        return Task.CompletedTask;
    }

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
    public LookupService Lookups { get; }
    public RecordService Records { get; }
    public ReportService Reports { get; }
    public SettingService Settings { get; }
    public BudgetService Budget { get; }

    public Services(TestDatabase tdb, DateTimeOffset? now = null)
    {
        Db = tdb.CreateContext();
        Clock = new FakeClock(now ?? new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.Zero));
        Time = new AppTime(Clock);
        Audit = new AuditService(Db);
        Users = new UserService(Db, Audit, Time);
        Lookups = new LookupService(Db, Audit, Time);
        Records = new RecordService(Db, Audit, Time);
        Reports = new ReportService(Db);
        Settings = new SettingService(Db, Time);
        Budget = new BudgetService(Db, Line, Time, NullLogger<BudgetService>.Instance);
    }

    public ChatService Chat(IClaudeClient claude) => new(claude, new ChatHistory(Db), Lookups, Records, Budget, Time,
        new ChatOptions(), NullLogger<ChatService>.Instance);

    /// <summary>建立主管理員與一般使用者，並寫入 4.4 初始方式與分類</summary>
    public async Task<(AppUser Admin, AppUser User)> SeedAsync()
    {
        var admin = await Users.SignInAsync("Uadmin", "主管理員", null);
        var user = await Users.SignInAsync("Uuser", "一般人", null);
        await Users.ChangeStatusAsync(admin.Id, user.Id, UserAction.Approve);
        foreach (var t in new[] { TxnType.Expense, TxnType.Income })
        {
            await Lookups.CreateAsync(admin.Id, LookupKind.Method, t, "現金");
            await Lookups.CreateAsync(admin.Id, LookupKind.Method, t, "轉帳");
            await Lookups.CreateAsync(admin.Id, LookupKind.Category, t, "泌乳");
            await Lookups.CreateAsync(admin.Id, LookupKind.Category, t, "臨托");
        }

        Db.ClearTracker();
        return (admin, (await Users.FindAsync(user.Id))!);
    }

    public async Task<int> MethodIdAsync(TxnType t, string name)
        => (await Lookups.ListAsync(LookupKind.Method, t, true)).Single(x => x.Name == name).Id;

    public async Task<int> CategoryIdAsync(TxnType t, string name)
        => (await Lookups.ListAsync(LookupKind.Category, t, true)).Single(x => x.Name == name).Id;

    public ValueTask DisposeAsync() => Db.DisposeAsync();
}
