using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MusicQuiz.Domain;

namespace MusicQuiz.Persistence;

public sealed class GameStore(IDbContextFactory<QuizDbContext> factory)
{
    private static readonly JsonSerializerOptions JsonOptions = new();
    public static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions), JsonOptions)!;

    public async Task<StoredGame> LoadAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        var row = await db.AppState.AsNoTracking().SingleOrDefaultAsync();
        return row is null ? new StoredGame() : JsonSerializer.Deserialize<StoredGame>(row.Json, JsonOptions)
            ?? throw new InvalidDataException("Не удалось прочитать состояние игры.");
    }

    // A single atomic SQLite write replaces the durable snapshot. Catalog and credentials
    // live in separate tables; accepting a buzz never rewrites the entire history as EF rows.
    public async Task SaveAsync(StoredGame state)
    {
        await using var db = await factory.CreateDbContextAsync();
        await WriteSnapshotAsync(db, state);
    }

    internal static async Task WriteSnapshotAsync(QuizDbContext db, StoredGame state, CancellationToken cancellationToken = default)
    {
        var json = JsonSerializer.Serialize(state, JsonOptions);
        await db.Database.ExecuteSqlAsync($"INSERT INTO AppState (Id, Json) VALUES (1, {json}) ON CONFLICT(Id) DO UPDATE SET Json = excluded.Json", cancellationToken);
    }
}
