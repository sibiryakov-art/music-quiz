namespace MusicQuiz.Services;

public interface ISongAudioService { Stream Open(string songId); }

public sealed class SongAudioService(SongCatalogService catalog, AppStorage storage) : ISongAudioService
{
    public Stream Open(string songId)
    {
        var song = catalog.Get(songId);
        try { return new FileStream(storage.AudioPath(song.AudioFileName), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { throw new InvalidOperationException("Аудиофайл не найден. Загрузите MP3 заново в каталоге."); }
    }
}
