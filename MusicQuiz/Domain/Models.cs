namespace MusicQuiz.Domain;

public enum RoundState { Idle, Prepared, BuzzingOpen, ResolvingQueue, Completed }
public enum GameStatus { Lobby, Playing, Finished }

public sealed record Song
{
    public required string Id { get; init; }
    public required string OriginalTitle { get; init; }
    public required string OriginalArtist { get; init; }
    public string? CoverArtist { get; init; }
    public required string AudioFileName { get; init; }
    public int Points { get; init; }
    public int Order { get; init; }
    public string? Hint { get; init; }
}

public sealed class PlayerStatistics
{
    public int Score { get; set; }
    public int CorrectAnswers { get; set; }
    public int IncorrectAnswers { get; set; }
    public int QueueEntries { get; set; }
    public int TotalPointsWon { get; set; }
    public int TotalPointsLost { get; set; }
    public double TotalReactionMilliseconds { get; set; }
    public double? MinReactionMilliseconds { get; set; }
    public double? AverageReactionMilliseconds => QueueEntries == 0 ? null : TotalReactionMilliseconds / QueueEntries;
}

public sealed class Player
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string NormalizedName { get; set; } = "";
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;
    public PlayerStatistics Statistics { get; set; } = new();
}

public sealed class PlayerSession
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PlayerId { get; set; }
    public string TokenHash { get; set; } = "";
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class BuzzQueueEntry
{
    public required Guid PlayerId { get; init; }
    public required DateTimeOffset AcceptedAt { get; init; }
    public required TimeSpan ReactionTime { get; init; }
    public required long SequenceNumber { get; init; }
    public int InitialPosition { get; init; }
}

public sealed class GameRound
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string SongId { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? BuzzingOpenedAt { get; set; }
    public RoundState State { get; set; } = RoundState.Prepared;
    public bool AcceptingBuzzes { get; set; }
    public bool HasStartedPlayback { get; set; }
    public bool PlaybackPlaying { get; set; }
    public int Phase { get; set; }
    public int CurrentPoints { get; set; }
    public bool HintUsed { get; set; }
    public Guid? WinnerPlayerId { get; set; }
    public string? WinnerName { get; set; }
    public List<BuzzQueueEntry> Queue { get; set; } = [];
    public HashSet<Guid> UsedAttempts { get; set; } = [];
}

public sealed class RoundHistory
{
    public Guid Id { get; set; }
    public Guid GameId { get; set; }
    public string SongId { get; set; } = "";
    public string SongTitle { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public Guid? WinnerPlayerId { get; set; }
    public int OriginalPoints { get; set; }
    public int FinalPoints { get; set; }
    public bool HintUsed { get; set; }
}

public sealed class AnswerAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GameId { get; set; }
    public Guid RoundId { get; set; }
    public Guid PlayerId { get; set; }
    public string PlayerName { get; set; } = "";
    public string SongId { get; set; } = "";
    public int Phase { get; set; }
    public int QueuePosition { get; set; }
    public DateTimeOffset BuzzedAt { get; set; }
    public double ReactionMilliseconds { get; set; }
    public bool IsCorrect { get; set; }
    public int PointsDelta { get; set; }
}

public sealed class ScoreChange
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GameId { get; set; }
    public Guid PlayerId { get; set; }
    public string PlayerName { get; set; } = "";
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public int Delta { get; set; }
    public string Reason { get; set; } = "";
    public Guid? RoundId { get; set; }
}

public sealed class BuzzRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid GameId { get; set; }
    public Guid RoundId { get; set; }
    public Guid PlayerId { get; set; }
    public int Phase { get; set; }
    public long SequenceNumber { get; set; }
    public DateTimeOffset AcceptedAt { get; set; }
    public double ReactionMilliseconds { get; set; }
}

public sealed class UndoAction
{
    public string Kind { get; set; } = "";
    public Guid PlayerId { get; set; }
    public PlayerStatistics BeforeStatistics { get; set; } = new();
    public int BeforeScore { get; set; }
    public BuzzQueueEntry? Entry { get; set; }
    public GameRound? BeforeRound { get; set; }
    public Guid? AttemptId { get; set; }
    public Guid? ScoreChangeId { get; set; }
}

public sealed class StoredGame
{
    public Guid GameId { get; set; } = Guid.NewGuid();
    public long Version { get; set; }
    public long NextSequence { get; set; }
    public GameStatus Status { get; set; } = GameStatus.Lobby;
    public List<Player> Players { get; set; } = [];
    public List<PlayerSession> Sessions { get; set; } = [];
    public GameRound? Round { get; set; }
    public HashSet<string> PlayedSongIds { get; set; } = [];
    public List<RoundHistory> History { get; set; } = [];
    public List<AnswerAttempt> Attempts { get; set; } = [];
    public List<ScoreChange> ScoreChanges { get; set; } = [];
    public List<BuzzRecord> Buzzes { get; set; } = [];
    public UndoAction? Undo { get; set; }
    public string Notice { get; set; } = "Ждем игроков. Подключайтесь!";
}
