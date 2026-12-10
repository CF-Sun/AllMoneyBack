using System.Security.Claims;
using System.Text;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Infrastructure;
using AllMoneyBack.Infrastructure.Data;
using AllMoneyBack.Infrastructure.Line;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// Cloud Run 以 PORT 環境變數指定埠號
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Logging.ClearProviders();
if (builder.Environment.IsDevelopment()) builder.Logging.AddSimpleConsole();
else builder.Logging.AddJsonConsole(o => o.IncludeScopes = false); // Cloud Logging 結構化 log

builder.Services.Configure<AppOptions>(config.GetSection("App"));
builder.Services.Configure<JobsOptions>(config.GetSection("Jobs"));
builder.Services.Configure<OperatorOptions>(config.GetSection("App:Operator")); // [新增] 公開頁的營運者資料（D57）
builder.Services.AddAllMoneyBack(config);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<CurrentUser>();
builder.Services.AddSingleton(new ChatRateLimiter(config.GetValue("Chat:RateLimitPerMinute", ChatRateLimiter.DefaultPermitsPerMinute))); // [新增] 限流
builder.Services.AddSingleton<AllMoneyBack.Web.Line.ReceiptConcurrency>(); // [新增] V008 每個執行個體同時處理照片上限（D112）
builder.Services.AddScoped<AllMoneyBack.Web.Line.ReceiptPhotoHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ActiveUserHandler>();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();
builder.Services.AddProblemDetails();

// 多個體共用 Cookie 加密金鑰（SA 8）
builder.Services.AddDataProtection()
    .SetApplicationName("AllMoneyBack")
    .PersistKeysToDbContext<AppDbContext>();

builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear(); // Cloud Run 前端（Google Front End）
    o.KnownProxies.Clear();
});

var lineLogin = config.GetSection("Line:Login").Get<LineLoginOptions>() ?? new LineLoginOptions();
var baseUrl = config["App:BaseUrl"] ?? "";
var jobsAudience = config["Jobs:Audience"] is { Length: > 0 } aud ? aud : baseUrl;

var auth = builder.Services.AddAuthentication(o =>
    {
        o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    });
auth
    .AddCookie(o =>
    {
        o.Cookie.Name = "amb.auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        o.ExpireTimeSpan = TimeSpan.FromDays(30);
        o.SlidingExpiration = true;
        o.LoginPath = "/auth/login";
        o.AccessDeniedPath = "/pending";
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (IsApi(ctx.Request)) return ApiExceptionHandler.WriteErrorAsync(ctx.HttpContext, 401, ErrorCodes.AuthRequired, "請先登入");
            ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
        o.Events.OnRedirectToAccessDenied = async ctx =>
        {
            var current = ctx.HttpContext.RequestServices.GetRequiredService<CurrentUser>();
            var user = await current.GetAsync();
            var active = user?.Status == UserStatus.Active;
            if (IsApi(ctx.Request))
            {
                await (active
                    ? ApiExceptionHandler.WriteErrorAsync(ctx.HttpContext, 403, ErrorCodes.Forbidden, "你沒有此功能的權限")
                    : ApiExceptionHandler.WriteErrorAsync(ctx.HttpContext, 403, ErrorCodes.AccountNotActive, "帳號尚未開通或已停用"));
                return;
            }

            ctx.Response.Redirect(active ? "/" : "/pending"); // [調整] 已開通但權限不足導回首頁（SA 2.7）
        };
    })
    .AddJwtBearer("SchedulerOidc", o =>
    {
        // Cloud Scheduler 以服務帳號簽發的 Google ID Token 呼叫 /internal/jobs/*
        o.Authority = "https://accounts.google.com";
        o.MapInboundClaims = false;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuers = ["https://accounts.google.com", "accounts.google.com"],
            ValidAudience = jobsAudience,
            ValidateAudience = true,
        };
    });

// LINE Login 未設定時不註冊（/auth/login 會顯示「尚未設定」）
if (lineLogin.IsConfigured)
{
    auth.AddOpenIdConnect(AuthSchemes.Line, "LINE", o =>
    {
        // LINE Login（OpenID Connect），state、nonce、PKCE（SA 5.1）
        o.Authority = "https://access.line.me";
        o.ClientId = lineLogin.ChannelId;
        o.ClientSecret = lineLogin.ChannelSecret;
        o.ResponseType = OpenIdConnectResponseType.Code;
        o.UsePkce = true;
        o.CallbackPath = "/auth/line/callback";
        o.Scope.Clear();
        o.Scope.Add("openid");
        o.Scope.Add("profile");
        o.SaveTokens = false;
        o.GetClaimsFromUserInfoEndpoint = false;
        o.MapInboundClaims = false;
        o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = "https://access.line.me",
            ValidAudience = lineLogin.ChannelId,
            NameClaimType = "name",
            // 網頁登入的 id_token 以 Channel Secret 做 HS256 簽章；其餘（ES256）由 discovery 的 JWKS 驗證
            IssuerSigningKeys = string.IsNullOrEmpty(lineLogin.ChannelSecret)
                ? []
                : [new SymmetricSecurityKey(Encoding.UTF8.GetBytes(lineLogin.ChannelSecret))],
        };
        o.Events.OnRedirectToIdentityProvider = ctx =>
        {
            ctx.ProtocolMessage.SetParameter("bot_prompt", "aggressive"); // 登入同意畫面可勾選加入 Bot 好友
            return Task.CompletedTask;
        };
        o.Events.OnTokenValidated = async ctx =>
        {
            var p = ctx.Principal!;
            var lineUserId = p.FindFirstValue("sub") ?? throw new AppException(ErrorCodes.ValidationFailed, 400, "LINE 沒有回傳使用者代碼");
            var users = ctx.HttpContext.RequestServices.GetRequiredService<UserService>();
            var user = await users.SignInAsync(lineUserId, p.FindFirstValue("name") ?? "", p.FindFirstValue("picture"));

            // Cookie 只放 user id
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.Id.ToString())],
                CookieAuthenticationDefaults.AuthenticationScheme);
            ctx.Principal = new ClaimsPrincipal(identity);
            ctx.Properties!.IsPersistent = true;
            // [調整] 依 returnUrl 白名單決定去處（D58）；待開通者只能被帶到 /account/delete
            ctx.Properties.Items.TryGetValue(ReturnUrls.ItemKey, out var returnUrl);
            ctx.Properties.RedirectUri = ReturnUrls.AfterLogin(user.Status, returnUrl);
        };
        o.Events.OnRemoteFailure = ctx =>
        {
            // state 不符、使用者取消授權：不建帳號，回登入失敗頁
            ctx.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>()
                .LogWarning(ctx.Failure, "LINE login failed");
            ctx.Response.Redirect("/auth/failed");
            ctx.HandleResponse();
            return Task.CompletedTask;
        };
    });
}

builder.Services.AddAuthorization(o =>
{
    var active = new AuthorizationPolicyBuilder(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser().AddRequirements(new ActiveUserRequirement()).Build();
    o.FallbackPolicy = active;
    o.AddPolicy(Policies.Active, active);
    o.AddPolicy(Policies.Signed, p => p.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme).RequireAuthenticatedUser());
    o.AddPolicy(Policies.OwnerOnly, p => p.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser().AddRequirements(new ActiveUserRequirement(UserRole.Owner)));
    o.AddPolicy(Policies.CategoryManager, p => p.AddAuthenticationSchemes(CookieAuthenticationDefaults.AuthenticationScheme)
        .RequireAuthenticatedUser().AddRequirements(new ActiveUserRequirement(UserRole.Owner, UserRole.Manager)));
    o.AddPolicy(Policies.Scheduler, p => p.AddAuthenticationSchemes("SchedulerOidc").RequireAuthenticatedUser()
        .RequireAssertion(ctx =>
        {
            var expected = config["Jobs:ServiceAccountEmail"];
            return !string.IsNullOrEmpty(expected)
                   && string.Equals(ctx.User.FindFirstValue("email"), expected, StringComparison.OrdinalIgnoreCase)
                   && ctx.User.FindFirstValue("email_verified") == "true";
        }));
});

builder.Services.AddAntiforgery(o =>
{
    o.HeaderName = "RequestVerificationToken";
    o.Cookie.Name = "amb.af";
    o.Cookie.SameSite = SameSiteMode.Lax;
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
});

builder.Services.AddControllersWithViews(o =>
    {
        o.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
        o.Filters.Add(new AntiforgeryResultFilter());
    })
    .AddJsonOptions(o => o.JsonSerializerOptions.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping);
builder.Services.Configure<ApiBehaviorOptions>(o =>
{
    o.InvalidModelStateResponseFactory = ctx => new BadRequestObjectResult(new
    {
        code = ErrorCodes.ValidationFailed,
        message = "欄位驗證失敗",
        traceId = ctx.HttpContext.TraceIdentifier,
        errors = ctx.ModelState.Where(kv => kv.Value?.Errors.Count > 0)
            .ToDictionary(kv => kv.Key, kv => kv.Value!.Errors[0].ErrorMessage),
    });
});

// Razor 輸出中文不轉成 &#x…; 實體（仍會跳脫 HTML 特殊字元）
builder.Services.Configure<Microsoft.Extensions.WebEncoders.WebEncoderOptions>(o =>
    o.TextEncoderSettings = new System.Text.Encodings.Web.TextEncoderSettings(System.Text.Unicode.UnicodeRanges.All));
builder.Services.AddHsts(o => o.MaxAge = TimeSpan.FromDays(365));

var app = builder.Build();

// [新增] 公開頁的營運者資料缺漏：不擋啟動，只寫 Error log，由部署檢查把關（D57、X16）
{
    var op = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<OperatorOptions>>().Value;
    if (op.MissingKeys() is { Count: > 0 } missing)
        app.Services.GetRequiredService<ILogger<Program>>()
            .LogError("App:Operator settings missing or invalid: {Keys}. Privacy pages show placeholders.", string.Join(", ", missing));
}

if (app.Configuration.GetValue("App:MigrateOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
if (!app.Environment.IsDevelopment()) app.UseHsts();

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "strict-origin-when-cross-origin";
    h["X-Frame-Options"] = "DENY";
    h["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: https://profile.line-scdn.net https://*.line-scdn.net; " +
        "connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self' https://access.line.me";
    await next();
});

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.Use(async (ctx, next) =>
{
    // 稽核紀錄的來源 IP
    ctx.RequestServices.GetRequiredService<AuditService>().IpAddress = ctx.Connection.RemoteIpAddress;
    await next();
});

// [調整] 健康檢查：Cloud Run 前端會攔截 /healthz（回 Google 404，請求進不了容器），
// 故新增 /health 為正式路徑；/healthz 保留相容（本機、內部探測仍可用）。
static async Task<IResult> HealthCheck(AppDbContext db) =>
    await db.Database.CanConnectAsync() ? Results.Ok(new { status = "ok" }) : Results.StatusCode(503);
app.MapGet("/health", HealthCheck).AllowAnonymous(); // [新增]
app.MapGet("/healthz", HealthCheck).AllowAnonymous();
app.MapControllers();

app.Run();

static bool IsApi(HttpRequest r) =>
    r.Path.StartsWithSegments("/api") || r.Path.StartsWithSegments("/internal") || r.Path.StartsWithSegments("/webhooks");

public partial class Program;
