namespace MusicQuiz.Services;

public sealed class AppStorage
{
    public string Root { get; }
    public string AudioDirectory => Path.Combine(Root, "audio");
    public string KeysDirectory => Path.Combine(Root, "keys");
    public string DatabasePath => Path.Combine(Root, "quiz.db");
    public long MaxAudioBytes { get; }

    public AppStorage(string root, long maxAudioBytes = 100 * 1024 * 1024)
    {
        Root = Path.GetFullPath(root);
        MaxAudioBytes = maxAudioBytes;
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(AudioDirectory);
    }

    public string AudioPath(string filename)
    {
        if (filename != Path.GetFileName(filename) || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(filename), "N", out _)
            || Path.GetExtension(filename) != ".mp3")
            throw new InvalidOperationException("Некорректное имя аудиофайла.");
        return Path.Combine(AudioDirectory, filename);
    }
}
