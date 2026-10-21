using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using MusicQuiz.Domain;
using MusicQuiz.Persistence;

namespace MusicQuiz.Services;

public sealed class SongCatalogService(IDbContextFactory<QuizDbContext> factory, AppStorage storage, ILogger<SongCatalogService> logger)
{
    private IReadOnlyList<Song> songs = Array.Empty<Song>();
    public IReadOnlyList<Song> Songs => Volatile.Read(ref songs);
    public Song Get(string id) => Songs.FirstOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("Трек не найден.");

    public async Task InitializeAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        Volatile.Write(ref songs, await db.Songs.AsNoTracking().OrderBy(x => x.Order).ToArrayAsync());
    }

    // Mutations are serialized by GameStateService together with game actions.
    internal async Task SaveAsync(SongDraft draft, Stream? upload, StoredGame state, CancellationToken cancellationToken = default)
    {
        Validator.ValidateObject(draft, new ValidationContext(draft), true);
        if (string.IsNullOrWhiteSpace(draft.OriginalTitle) || string.IsNullOrWhiteSpace(draft.OriginalArtist))
            throw new InvalidOperationException("Укажите название и исполнителя оригинала.");
        var existing = draft.Id is null ? null : Get(draft.Id);
        if (existing is null && upload is null) throw new InvalidOperationException("Выберите MP3-файл.");
        string? newAudio = null;
        var saved = false;
        try
        {
            if (upload is not null)
            {
                newAudio = Guid.NewGuid().ToString("N") + ".mp3";
                var path = storage.AudioPath(newAudio);
                await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                {
                    var buffer = new byte[65536];
                    long total = 0;
                    int read;
                    while ((read = await upload.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        total += read;
                        if (total > storage.MaxAudioBytes) throw new InvalidOperationException($"MP3 больше {storage.MaxAudioBytes / 1024 / 1024} МБ.");
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                    }
                    if (total < 128) throw new InvalidOperationException("Аудиофайл пуст или повреждён.");
                }
                await ValidateMp3Async(path, cancellationToken);
            }
            var song = new Song { Id = existing?.Id ?? Guid.NewGuid().ToString("N"),
                OriginalTitle = draft.OriginalTitle.Trim(), OriginalArtist = draft.OriginalArtist.Trim(),
                CoverArtist = Clean(draft.CoverArtist), Hint = Clean(draft.Hint), Points = draft.Points,
                AudioFileName = newAudio ?? existing!.AudioFileName, Order = draft.Order };
            var ordered = Songs.Where(x => x.Id != song.Id).ToList();
            ordered.Insert(Math.Min(draft.Order - 1, ordered.Count), song);
            var next = ordered.Select((x, index) => x with { Order = index + 1 }).ToArray();
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            foreach (var entry in next)
            {
                if (entry.Id == song.Id && existing is null) db.Songs.Add(entry);
                else if (Songs.First(x => x.Id == entry.Id) != entry) db.Songs.Update(entry);
            }
            await db.SaveChangesAsync(cancellationToken);
            await GameStore.WriteSnapshotAsync(db, state, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            Volatile.Write(ref songs, next);
            saved = true;
            if (newAudio is not null && existing is not null) DeleteAudio(existing.AudioFileName);
        }
        finally { if (!saved && newAudio is not null) DeleteAudio(newAudio); }
    }

    internal async Task DeleteAsync(string id, StoredGame state)
    {
        var removed = Get(id);
        var next = Songs.Where(x => x.Id != id).Select((x, index) => x with { Order = index + 1 }).ToArray();
        await using var db = await factory.CreateDbContextAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Songs.Where(x => x.Id == id).ExecuteDeleteAsync();
        foreach (var entry in next.Where(x => Songs.First(y => y.Id == x.Id).Order != x.Order)) db.Songs.Update(entry);
        await db.SaveChangesAsync();
        await GameStore.WriteSnapshotAsync(db, state);
        await transaction.CommitAsync();
        Volatile.Write(ref songs, next);
        DeleteAudio(removed.AudioFileName);
    }

    private void DeleteAudio(string filename)
    {
        try { File.Delete(storage.AudioPath(filename)); }
        catch (IOException ex) { logger.LogWarning(ex, "Could not remove an unused audio file."); }
        catch (UnauthorizedAccessException ex) { logger.LogWarning(ex, "Could not remove an unused audio file."); }
    }

    private static string? Clean(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static async Task ValidateMp3Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var header = new byte[10];
        await stream.ReadExactlyAsync(header, cancellationToken);
        long offset = 0;
        if (header[0] == 'I' && header[1] == 'D' && header[2] == '3')
        {
            if (header[3] is < 2 or > 4 || header.AsSpan(6, 4).ContainsAnyInRange((byte)128, byte.MaxValue))
                throw new InvalidOperationException("Некорректный заголовок MP3.");
            offset = 10L + ((header[6] << 21) | (header[7] << 14) | (header[8] << 7) | header[9]);
            if (header[3] == 4 && (header[5] & 0x10) != 0) offset += 10;
        }
        if (offset > stream.Length - 4) throw new InvalidOperationException("В MP3 нет аудиоданных.");
        stream.Position = offset;
        var probe = new byte[(int)Math.Min(4096, stream.Length - offset)];
        await stream.ReadExactlyAsync(probe, cancellationToken);
        for (var i = 0; i < probe.Length - 3; i++)
            if (probe[i] == 0xff && (probe[i + 1] & 0xe0) == 0xe0 && (probe[i + 1] & 0x18) != 0x08
                && (probe[i + 1] & 0x06) == 0x02 && (probe[i + 2] & 0xf0) is not (0x00 or 0xf0) && (probe[i + 2] & 0x0c) != 0x0c)
                return;
        throw new InvalidOperationException("Загрузите MP3 с аудиодорожкой MPEG Layer III.");
    }
}
