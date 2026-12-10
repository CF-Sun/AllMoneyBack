using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Infrastructure.Anthropic;
using AllMoneyBack.Infrastructure.Data;
using AllMoneyBack.Infrastructure.Gcp;
using AllMoneyBack.Infrastructure.Imaging;
using AllMoneyBack.Infrastructure.Line;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAllMoneyBack(this IServiceCollection services, IConfiguration config)
    {
        services.Configure<DbOptions>(config.GetSection("Db"));
        services.Configure<LineOptions>(config.GetSection("Line"));
        services.Configure<AnthropicOptions>(config.GetSection("Anthropic"));
        services.Configure<BackupOptions>(config.GetSection("Backup"));

        var dbOptions = config.GetSection("Db").Get<DbOptions>() ?? new DbOptions();
        var connectionString = dbOptions.BuildConnectionString(config.GetConnectionString("Default"));
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString));
        services.AddScoped<IAppDb>(sp => sp.GetRequiredService<AppDbContext>());

        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton(sp => new AppTime(sp.GetRequiredService<IClock>(), config["App:TimeZone"] ?? "Asia/Taipei"));
        services.AddSingleton(sp => new ChatOptions { Model = sp.GetRequiredService<IOptions<AnthropicOptions>>().Value.Model });

        services.AddScoped<AuditService>();
        services.AddScoped<UserService>();
        services.AddScoped<UserDeletionService>(); // [新增] 自行刪除帳號（US-38）
        services.AddScoped<CategoryService>();
        services.AddScoped<LedgerStats>();
        services.AddScoped<DashboardService>();
        services.AddScoped<RecordService>();
        services.AddScoped<AccountService>();
        services.AddScoped<TransferService>(); // [新增] V006
        services.AddScoped<RecurringService>(); // [新增] V007 固定收支
        services.AddScoped<BalanceService>();
        services.AddScoped<ReportService>();
        services.AddScoped<SettingService>();
        services.AddScoped<BudgetService>();
        services.AddScoped<ChatHistory>();
        services.AddScoped<ChatService>();
        // [新增] V008 照片記帳（SA 收據照片 4.9、8.1）。設定在啟動時驗證，不合法改預設並記 Warning
        var receiptOptions = config.GetSection(ReceiptOptions.Section).Get<ReceiptOptions>() ?? new ReceiptOptions();
        services.AddSingleton(sp => receiptOptions.Normalize(sp.GetService<ILoggerFactory>()?.CreateLogger("ReceiptPhoto")));
        services.AddSingleton<IReceiptImageProcessor, SkiaReceiptImageProcessor>();
        services.AddScoped<ReceiptUsageService>();
        services.AddScoped<ReceiptDraftService>();
        services.AddScoped(sp => new ReceiptRecognizer(sp.GetRequiredService<IClaudeClient>(), sp.GetRequiredService<ReceiptOptions>()));
        services.AddScoped<JobRunner>();
        services.AddScoped<PushJobs>();
        services.AddScoped<BackupJob>();

        services.AddHttpClient<ILineMessaging, LineMessagingClient>(c => c.Timeout = TimeSpan.FromSeconds(10));
        // [新增] V008：照片下載用另一個 HttpClient（逾時 15 秒），不開內容記錄（SA 4.6）
        services.AddHttpClient(LineMessagingClient.ContentClientName, c => c.Timeout = TimeSpan.FromSeconds(15));
        services.AddHttpClient<IClaudeClient, AnthropicClaudeClient>(c => c.Timeout = TimeSpan.FromSeconds(45));
        services.AddHttpClient<GcpMetadataToken>(c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddHttpClient<IBackupClient, CloudSqlBackupClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
        return services;
    }
}
