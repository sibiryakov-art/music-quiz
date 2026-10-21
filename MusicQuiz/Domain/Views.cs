namespace MusicQuiz.Domain;

public sealed record ScoreboardRow(int Rank, Guid PlayerId, string Name, PlayerStatistics Statistics, bool HasActiveSession);
public sealed record QueueRow(int Position, Guid PlayerId, string Name, long SequenceNumber);
public sealed record RevealedAnswer(string Title, string Artist, string? CoverArtist);
// This projection deliberately has no song ID, resource name, unrevealed answer or private hint.
public sealed record PublicRound(Guid RoundId, int Number, RoundState State, int Points, bool AcceptingBuzzes,
    int Phase, bool HintUsed, string? Hint, IReadOnlyList<QueueRow> Queue, RevealedAnswer? Answer, string? WinnerName);
public sealed record PublicGame(long Version, GameStatus Status, int MaxPlayers, int ActivePlayers,
    int SongsCount, int PlayedCount, PublicRound? Round, IReadOnlyList<ScoreboardRow> Scoreboard, string Notice);
public sealed record PlayerView(PublicGame Game, Guid? PlayerId, bool HasAttempted, string? Error);
public sealed record JoinResult(bool Success, string? Token, PlayerView? View, string? Error);
public sealed record ActionResult(bool Success, string? Error = null);
public sealed record AdminView(PublicGame Game, Song? CurrentSong, IReadOnlyList<Song> Songs,
    IReadOnlyList<string> PlayedSongIds, bool CanUndo, IReadOnlyList<RoundHistory> History,
    IReadOnlyList<AnswerAttempt> Attempts, IReadOnlyList<ScoreChange> ScoreChanges, PlaybackSnapshot Playback);
public sealed record PlaybackSnapshot(Guid? RoundId, long Version, bool HasStarted, bool ShouldPlay, bool CanPlay);
public sealed record AdminCommand(string Action, string? SongId = null, Guid? PlayerId = null, int Value = 0,
    Guid? ExpectedRoundId = null, Guid? ExpectedAnswererId = null, int? ExpectedPhase = null);
public sealed class GameOptions
{
    public int MaxPlayers { get; set; } = 15;
    public int Port { get; set; } = 5000;
}
