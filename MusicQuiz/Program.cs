using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MusicQuiz.Components;
using MusicQuiz.Domain;
using MusicQuiz.Hubs;
using MusicQuiz.Persistence;
using MusicQuiz.Services;
using QRCoder;

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.WebHost.UseStaticWebAssets();
var gameOptions = builder.Configuration.GetSection("Game").Get<GameOptions>() ?? new();
if (gameOptions.MaxPlayers is < 1 or > 100 || gameOptions.Port is < 1 or > 65535)
    throw new InvalidDataException("Проверьте Game.MaxPlayers (1–100) и Game.Port (1–65535).");
var maxAudioMegabytes = builder.Configuration.GetValue("Storage:MaxAudioMegabytes", 100);
if (maxAudioMegabytes is < 1 or > 500) throw new InvalidDataException("Storage.MaxAudioMegabytes: от 1 до 500.");
var dataPath = builder.Configuration["Storage:DataDirectory"] ?? "data";
var storage = new AppStorage(Path.GetFullPath(dataPath, AppContext.BaseDirectory), maxAudioMegabytes * 1024L * 1024);
builder.WebHost.UseUrls($"http://0.0.0.0:{gameOptions.Port}");
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = storage.MaxAudioBytes + 1024 * 1024);
builder.Services.Configure<FormOptions>(o => { o.MultipartBodyLengthLimit = storage.MaxAudioBytes + 1024 * 1024; o.ValueLengthLimit = 8192; });
builder.Services.AddSingleton(storage);
builder.Services.Configure<GameOptions>(builder.Configuration.GetSection("Game"));
builder.Services.AddRazorComponents().AddInteractiveServerComponents(o => o.DisconnectedCircuitRetentionPeriod = TimeSpan.FromMinutes(10));
builder.Services.AddCascadingAuthenticationState();
builder.Services.AddHttpContextAccessor();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
{
    o.LoginPath = "/admin/login"; o.AccessDeniedPath = "/admin/login";
    o.Cookie.Name = "MusicQuiz.Admin"; o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Strict;
    o.ExpireTimeSpan = TimeSpan.FromHours(12); o.SlidingExpiration = false;
    o.Events.OnRedirectToLogin = c =>
    {
        if (c.Request.Path.StartsWithSegments("/api")) c.Response.StatusCode = 401;
        else c.Response.Redirect(c.RedirectUri);
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", c => RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});
builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(storage.KeysDirectory));
builder.Services.AddSignalR(o => { o.MaximumReceiveMessageSize = 8192; o.EnableDetailedErrors = false; });
var connectionString = new SqliteConnectionStringBuilder { DataSource = storage.DatabasePath, ForeignKeys = true }.ToString();
builder.Services.AddPooledDbContextFactory<QuizDbContext>(o => o.UseSqlite(connectionString));
builder.Services.AddSingleton<GameStore>();
builder.Services.AddSingleton<SongCatalogService>();
builder.Services.AddSingleton<AdminAccountService>();
builder.Services.AddSingleton<ISongAudioService, SongAudioService>();
builder.Services.AddSingleton<PlayerSessionService>();
builder.Services.AddSingleton<LanAddressService>();
builder.Services.AddSingleton<IGameNotifier, SignalRGameNotifier>();
builder.Services.AddSingleton<GameStateService>();
builder.Services.AddScoped<AdminAccessService>();

var app = builder.Build();
app.UseExceptionHandler("/Error", createScopeForErrors: true);
app.UseAuthentication(); app.UseAuthorization(); app.UseRateLimiter(); app.UseAntiforgery();
app.UseStaticFiles(); app.MapStaticAssets();

app.MapPost("/auth/admin/setup", async (HttpContext context, IAntiforgery antiforgery, AdminAccountService accounts) =>
{
    if (!AdminAccountService.CanConfigure(context)) return Results.StatusCode(403);
    try { await antiforgery.ValidateRequestAsync(context); }
    catch (AntiforgeryValidationException) { return Results.BadRequest("Обновите страницу настройки."); }
    var form = await context.Request.ReadFormAsync();
    try
    {
        var account = await accounts.CreateAsync(form["username"].ToString(), form["password"].ToString(), form["confirmation"].ToString());
        await SignInAsync(context, account);
        return Results.LocalRedirect("/admin");
    }
    catch (InvalidOperationException ex) { return Results.LocalRedirect("/admin/setup?error=" + Uri.EscapeDataString(ex.Message)); }
}).RequireRateLimiting("auth");

app.MapPost("/auth/admin/login", async (HttpContext context, IAntiforgery antiforgery, AdminAccountService accounts) =>
{
    if (!await accounts.IsConfiguredAsync()) return Results.LocalRedirect("/admin/setup");
    try { await antiforgery.ValidateRequestAsync(context); }
    catch (AntiforgeryValidationException) { return Results.BadRequest("Обновите страницу входа."); }
    var form = await context.Request.ReadFormAsync();
    var account = await accounts.VerifyAsync(form["username"].ToString(), form["password"].ToString());
    if (account is null) return Results.LocalRedirect("/admin/login?error=1");
    await SignInAsync(context, account);
    return Results.LocalRedirect("/admin");
}).RequireRateLimiting("auth");

app.MapPost("/auth/admin/logout", async (HttpContext context, IAntiforgery antiforgery) =>
{
    try { await antiforgery.ValidateRequestAsync(context); }
    catch (AntiforgeryValidationException) { return Results.BadRequest("Обновите страницу."); }
    await context.SignOutAsync(); return Results.LocalRedirect("/admin/login");
}).RequireAuthorization();

app.MapPost("/api/admin/catalog", async (HttpContext context, IAntiforgery antiforgery, GameStateService game) =>
{
    try
    {
        await antiforgery.ValidateRequestAsync(context);
        var form = await context.Request.ReadFormAsync();
        if (!int.TryParse(form["points"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var points)
            || !int.TryParse(form["order"], NumberStyles.Integer, CultureInfo.InvariantCulture, out var order))
            throw new InvalidOperationException("Цена и номер должны быть целыми числами.");
        var draft = new SongDraft { Id = string.IsNullOrEmpty(form["id"]) ? null : form["id"].ToString(),
            OriginalTitle = form["title"].ToString(), OriginalArtist = form["artist"].ToString(),
            CoverArtist = form["cover"].ToString(), Points = points, Order = order, Hint = form["hint"].ToString() };
        var file = form.Files.GetFile("audio");
        if (file is { Length: > 0 } && (!file.FileName.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase) || file.Length > storage.MaxAudioBytes))
            throw new InvalidOperationException($"Выберите MP3 до {maxAudioMegabytes} МБ.");
        await using var upload = file is { Length: > 0 } ? file.OpenReadStream() : null;
        await game.SaveSongAsync(draft, upload, context.RequestAborted);
        return Results.LocalRedirect("/admin/catalog?saved=1");
    }
    catch (AntiforgeryValidationException) { return Results.BadRequest("Обновите страницу каталога."); }
    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.DataAnnotations.ValidationException or InvalidDataException)
    { return Results.LocalRedirect("/admin/catalog?error=" + Uri.EscapeDataString(ex.Message)); }
}).RequireAuthorization(p => p.RequireRole("Admin"));

app.MapPost("/api/admin/catalog/delete", async (HttpContext context, IAntiforgery antiforgery, GameStateService game) =>
{
    try
    {
        await antiforgery.ValidateRequestAsync(context);
        var form = await context.Request.ReadFormAsync();
        await game.DeleteSongAsync(form["id"].ToString());
        return Results.LocalRedirect("/admin/catalog?saved=1");
    }
    catch (AntiforgeryValidationException) { return Results.BadRequest("Обновите страницу каталога."); }
    catch (InvalidOperationException ex) { return Results.LocalRedirect("/admin/catalog?error=" + Uri.EscapeDataString(ex.Message)); }
}).RequireAuthorization(p => p.RequireRole("Admin"));

app.MapGet("/api/admin/songs/{songId}/audio", (string songId, ISongAudioService audio) =>
{
    try { return Results.Stream(audio.Open(songId), "audio/mpeg", enableRangeProcessing: true); }
    catch (InvalidOperationException) { return Results.NotFound(); }
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapGet("/api/admin/qr", (string? url, LanAddressService lan) =>
{
    var address = lan.GetAddresses().Contains(url) ? url! : lan.PrimaryAddress;
    using var generator = new QRCodeGenerator();
    using var data = generator.CreateQrCode(address, QRCodeGenerator.ECCLevel.Q);
    using var code = new PngByteQRCode(data);
    return Results.File(code.GetGraphic(8), "image/png");
}).RequireAuthorization(p => p.RequireRole("Admin"));
app.MapHub<GameHub>("/hubs/game", o => o.CloseOnAuthenticationExpiration = true);
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
await app.Services.GetRequiredService<SongCatalogService>().InitializeAsync();
await app.Services.GetRequiredService<GameStateService>().InitializeAsync();
app.Lifetime.ApplicationStarted.Register(() =>
{
    Console.WriteLine($"\nMusic Quiz\nВедущий: http://localhost:{gameOptions.Port}/admin\nДанные: {storage.Root}\nLAN:");
    foreach (var address in app.Services.GetRequiredService<LanAddressService>().GetAddresses()) Console.WriteLine(address);
});
await app.RunAsync();

static Task SignInAsync(HttpContext context, AdminAccount account)
{
    var expiry = DateTimeOffset.UtcNow.AddHours(12);
    var identity = new ClaimsIdentity([new(ClaimTypes.Name, account.UserName), new(ClaimTypes.NameIdentifier, account.Id.ToString(CultureInfo.InvariantCulture)),
        new(ClaimTypes.Role, "Admin"), new("expires", expiry.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture))], CookieAuthenticationDefaults.AuthenticationScheme);
    return context.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { IsPersistent = true, ExpiresUtc = expiry });
}
public partial class Program;
