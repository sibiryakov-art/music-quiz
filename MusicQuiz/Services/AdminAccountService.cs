using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MusicQuiz.Persistence;

namespace MusicQuiz.Services;

public sealed class AdminAccountService(IDbContextFactory<QuizDbContext> factory)
{
    private readonly SemaphoreSlim setupGate = new(1, 1);
    private readonly PasswordHasher<AdminAccount> hasher = new(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 }));

    public async Task<bool> IsConfiguredAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.AdminAccounts.AnyAsync();
    }

    public async Task<AdminAccount> CreateAsync(string userName, string password, string confirmation)
    {
        userName = userName.Trim();
        if (userName.Length is < 3 or > 64 || userName.Any(char.IsControl))
            throw new InvalidOperationException("Логин должен содержать от 3 до 64 символов.");
        if (password.Length is < 12 or > 256)
            throw new InvalidOperationException("Пароль должен содержать от 12 до 256 символов.");
        if (password != confirmation) throw new InvalidOperationException("Пароли не совпадают.");
        await setupGate.WaitAsync();
        try
        {
            await using var db = await factory.CreateDbContextAsync();
            if (await db.AdminAccounts.AnyAsync()) throw new InvalidOperationException("Сервер уже настроен.");
            var account = new AdminAccount { UserName = userName, NormalizedUserName = Normalize(userName) };
            account.PasswordHash = hasher.HashPassword(account, password);
            db.AdminAccounts.Add(account);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
            { throw new InvalidOperationException("Сервер уже настроен другим запросом."); }
            return account;
        }
        finally { setupGate.Release(); }
    }

    public async Task<AdminAccount?> VerifyAsync(string userName, string password)
    {
        if (userName.Length > 64 || password.Length > 256) return null;
        await using var db = await factory.CreateDbContextAsync();
        var account = await db.AdminAccounts.SingleOrDefaultAsync();
        if (account is null) return null;
        var verification = hasher.VerifyHashedPassword(account, account.PasswordHash, password);
        if (verification == PasswordVerificationResult.Failed || Normalize(userName.Trim()) != account.NormalizedUserName) return null;
        if (verification == PasswordVerificationResult.SuccessRehashNeeded)
        {
            account.PasswordHash = hasher.HashPassword(account, password);
            await db.SaveChangesAsync();
        }
        return account;
    }

    private static string Normalize(string name) => name.Normalize(NormalizationForm.FormKC).ToUpperInvariant();
    public static bool CanConfigure(HttpContext? context) => context?.Connection.RemoteIpAddress is { } remote
        && System.Net.IPAddress.IsLoopback(remote) && (context.Request.Host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || System.Net.IPAddress.TryParse(context.Request.Host.Host, out var host) && System.Net.IPAddress.IsLoopback(host));
}
