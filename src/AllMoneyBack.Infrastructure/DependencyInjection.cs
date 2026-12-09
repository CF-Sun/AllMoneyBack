using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Infrastructure.Anthropic;
using AllMoneyBack.Infrastructure.Data;
using AllMoneyBack.Infrastructure.Gcp;
using AllMoneyBack.Infrastructure.Line;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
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
        services.AddScoped<JobRunner>();
        services.AddScoped<PushJobs>();
        services.AddScoped<BackupJob>();

        services.AddHttpClient<ILineMessaging, LineMessagingClient>(c => c.Timeout = TimeSpan.FromSeconds(10));
        services.AddHttpClient<IClaudeClient, AnthropicClaudeClient>(c => c.Timeout = TimeSpan.FromSeconds(45));
        services.AddHttpClient<GcpMetadataToken>(c => c.Timeout = TimeSpan.FromSeconds(5));
        services.AddHttpClient<IBackupClient, CloudSqlBackupClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
        return services;
    }
}
