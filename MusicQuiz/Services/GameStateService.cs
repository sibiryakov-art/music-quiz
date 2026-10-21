using Microsoft.Extensions.Options;
using MusicQuiz.Domain;
using MusicQuiz.Persistence;

namespace MusicQuiz.Services;

public interface IGameNotifier
{
    Task ChangedAsync(long version);
    Task PlaybackAsync(PlaybackSnapshot snapshot) => Task.CompletedTask;
}

public sealed class GameStateService(GameStore store, SongCatalogService catalog, PlayerSessionService sessions,
    IOptions<GameOptions> options, IGameNotifier notifier, ILogger<GameStateService> logger)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private StoredGame state = new();
    public event Action? Changed;

    public async Task InitializeAsync()
    {
        await gate.WaitAsync();
        try
        {
            state = await store.LoadAsync();
            if (state.Round is not null) catalog.Get(state.Round.SongId);
            foreach (var id in state.PlayedSongIds) catalog.Get(id);
            if (state.Round is { PlaybackPlaying: true } savedRound)
            { savedRound.PlaybackPlaying = false; await store.SaveAsync(state); }
        }
        finally { gate.Release(); }
    }

    public async Task<JoinResult> JoinAsync(string name, string? token)
    {
        await gate.WaitAsync();
        var before = GameStore.Copy(state);
        try
        {
            name = sessions.ValidateName(name);
            var normalized = sessions.NormalizeName(name);
            var owner = Resolve(token);
            if (owner is not null && owner.NormalizedName == normalized)
                return new(true, token, PlayerProjection(owner), null);
            var existing = state.Players.FirstOrDefault(x => x.NormalizedName == normalized);
            if (existing is not null && Active(existing.Id))
            {
                logger.LogInformation("Duplicate login rejected: {Name}", name);
                return new(false, null, null, "Игрок с таким именем уже находится в игре.");
            }
            if (state.Sessions.Count(x => x.IsActive) >= options.Value.MaxPlayers)
                return new(false, null, null, "Игра заполнена.");
            if (owner is not null) return new(false, null, null, "У вас уже есть сессия. Используйте свое имя.");
            var player = existing ?? new Player { Name = name, NormalizedName = normalized };
            if (existing is null) state.Players.Add(player);
            token = sessions.CreateToken();
            state.Sessions.Add(new PlayerSession { PlayerId = player.Id, TokenHash = sessions.Hash(token) });
            state.Notice = $"{player.Name} в игре";
            await CommitAsync();
            logger.LogInformation("Player joined: {Name}", player.Name);
            return new(true, token, PlayerProjection(player), null);
        }
        catch (InvalidOperationException e) { state = before; return new(false, null, null, e.Message); }
        catch { state = before; throw; }
        finally { gate.Release(); }
    }

    public async Task<PlayerView> GetPlayerAsync(string? token)
    {
        await gate.WaitAsync();
        try { return PlayerProjection(Resolve(token), !string.IsNullOrEmpty(token) && Resolve(token) is null
            ? "Сессия освобождена администратором. Войдите снова." : null); }
        finally { gate.Release(); }
    }

    public async Task<AdminView> GetAdminAsync()
    {
        await gate.WaitAsync();
        try { return new(PublicProjection(), state.Round is null ? null : catalog.Get(state.Round.SongId),
            catalog.Songs, state.PlayedSongIds.ToArray(), state.Undo is not null,
            GameStore.Copy(state.History), GameStore.Copy(state.Attempts), GameStore.Copy(state.ScoreChanges), Playback()); }
        finally { gate.Release(); }
    }

    public async Task<ActionResult> BuzzAsync(string? token, Guid roundId, int phase)
    {
        await gate.WaitAsync();
        var before = GameStore.Copy(state);
        try
        {
            var player = Resolve(token) ?? throw new InvalidOperationException("Войдите в игру заново.");
            var round = RequireRound();
            Require(round.Id == roundId && round.Phase == phase, "Фаза ответов изменилась. Попробуйте снова.");
            Require(round.AcceptingBuzzes, "Прием ответов закрыт.");
            Require(!round.UsedAttempts.Contains(player.Id), "Вы уже использовали попытку в этой фазе.");
            var accepted = DateTimeOffset.UtcNow;
            var reaction = accepted - round.BuzzingOpenedAt!.Value;
            if (reaction < TimeSpan.Zero) reaction = TimeSpan.Zero;
            round.Queue.Add(new BuzzQueueEntry { PlayerId = player.Id, AcceptedAt = accepted,
                ReactionTime = reaction, SequenceNumber = ++state.NextSequence, InitialPosition = round.Queue.Count + 1 });
            round.UsedAttempts.Add(player.Id); round.State = RoundState.ResolvingQueue;
            round.PlaybackPlaying = false;
            StatisticsService.RecordBuzz(player.Statistics, reaction);
            state.Buzzes.Add(new BuzzRecord { GameId = state.GameId, RoundId = round.Id, PlayerId = player.Id,
                Phase = round.Phase, SequenceNumber = state.NextSequence, AcceptedAt = accepted,
                ReactionMilliseconds = reaction.TotalMilliseconds });
            state.Notice = $"{player.Name} встал в очередь · место {round.Queue.Count}";
            await CommitAsync();
            logger.LogInformation("Player queued: {Name}, position {Position}", player.Name, round.Queue.Count);
            return new(true);
        }
        catch (InvalidOperationException e) { state = before; return new(false, e.Message); }
        catch { state = before; throw; }
        finally { gate.Release(); }
    }

    public async Task<ActionResult> ExecuteAdminAsync(AdminCommand command)
    {
        await gate.WaitAsync();
        var before = GameStore.Copy(state);
        try
        {
            if (command.Action is "correct" or "incorrect" or "skip" or "hint" or "play" or "pause"
                or "complete" or "reset-round" or "clear-queue" or "remove-queue" or "make-current")
            {
                var current = command.Action == "reset-round" ? state.Round : RequireRound();
                Require(current is not null && command.ExpectedRoundId == current.Id && command.ExpectedPhase == current.Phase,
                    "Раунд уже изменился. Дождитесь обновления экрана.");
                if (command.Action is "correct" or "incorrect" or "skip")
                    Require(command.ExpectedAnswererId == current!.Queue.FirstOrDefault()?.PlayerId,
                        "Отвечающий уже изменился. Дождитесь обновления экрана.");
            }
            switch (command.Action)
            {
                case "start":
                    Require(state.Status == GameStatus.Lobby, "Игра уже началась.");
                    Require(catalog.Songs.Count > 0, "Сначала добавьте треки в каталог.");
                    state.Status = GameStatus.Playing; state.Notice = "Игра началась. Приготовьтесь!"; break;
                case "prepare": Prepare(catalog.Get(command.SongId ?? "")); break;
                case "next":
                    var next = catalog.Songs.FirstOrDefault(x => !state.PlayedSongIds.Contains(x.Id) && x.Id != state.Round?.SongId);
                    Require(next is not null, "Все треки сыграны. Завершите игру или начните новую."); Prepare(next!); break;
                case "play":
                    var playing = RequireRound();
                    Require(playing.Queue.Count == 0, "Сначала разберите очередь ответов.");
                    playing.HasStartedPlayback = true;
                    if (playing.Phase == 0) NewPhase(playing);
                    playing.PlaybackPlaying = true;
                    state.Notice = "Музыка играет. Можно отвечать!"; break;
                case "pause":
                    var paused = RequireRound(); paused.PlaybackPlaying = false;
                    state.Notice = paused.HasStartedPlayback ? "Музыка на паузе. Ответы по-прежнему принимаются." : "Музыка на паузе."; break;
                case "hint": ActivateHint(); break;
                case "correct": Grade(true); break;
                case "incorrect": Grade(false); break;
                case "complete": CompleteRound(null); state.Undo = null; break;
                case "skip":
                    var skipped = RequireRound(); Require(skipped.Queue.Count > 0, "Очередь пуста.");
                    var skipPlayer = PlayerById(skipped.Queue[0].PlayerId);
                    skipped.Queue.RemoveAt(0); UpdateRoundState(skipped); state.Undo = null;
                    state.Notice = $"{skipPlayer.Name} пропущен без штрафа"; break;
                case "remove-queue":
                    RequireRound().Queue.RemoveAll(x => x.PlayerId == command.PlayerId);
                    UpdateRoundState(RequireRound()); state.Undo = null; state.Notice = "Очередь обновлена"; break;
                case "make-current":
                    var reordered = RequireRound(); var entry = reordered.Queue.FirstOrDefault(x => x.PlayerId == command.PlayerId);
                    Require(entry is not null, "Игрока нет в очереди.");
                    reordered.Queue.Remove(entry!); reordered.Queue.Insert(0, entry!);
                    state.Undo = null; state.Notice = $"Сейчас отвечает {PlayerById(entry!.PlayerId).Name}"; break;
                case "clear-queue":
                    RequireRound().Queue.Clear(); UpdateRoundState(RequireRound()); state.Undo = null;
                    state.Notice = "Очередь очищена. Можно отвечать снова."; break;
                case "reset-round": ResetRound(); break;
                case "adjust":
                    var player = PlayerById(command.PlayerId ?? Guid.Empty);
                    Require(command.Value is >= -1_000_000 and <= 1_000_000, "Изменение счета должно быть в пределах ±1000000.");
                    var change = ChangeScore(player, command.Value, "Ручное изменение счета");
                    state.Undo = new UndoAction { Kind = "adjust", PlayerId = player.Id,
                        BeforeScore = player.Statistics.Score, ScoreChangeId = change.Id };
                    player.Statistics.Score = checked(player.Statistics.Score + command.Value);
                    state.Notice = $"{player.Name}: {command.Value:+0;-0;0} баллов"; break;
                case "release":
                case "remove-player":
                    var removed = PlayerById(command.PlayerId ?? Guid.Empty);
                    foreach (var s in state.Sessions.Where(x => x.PlayerId == removed.Id)) s.IsActive = false;
                    if (command.Action == "remove-player")
                    { state.Players.Remove(removed); state.Sessions.RemoveAll(x => x.PlayerId == removed.Id); }
                    state.Round?.Queue.RemoveAll(x => x.PlayerId == removed.Id);
                    if (state.Round is { State: not RoundState.Completed } r) UpdateRoundState(r);
                    state.Undo = null; state.Notice = command.Action == "release"
                        ? $"Имя {removed.Name} освобождено" : $"Игрок {removed.Name} удален"; break;
                case "finish":
                    if (state.Round is { State: not RoundState.Completed }) CompleteRound(null);
                    state.Status = GameStatus.Finished; state.Undo = null; state.Notice = "Игра завершена. Спасибо за игру!"; break;
                case "new-game":
                case "clear-statistics":
                    if (state.Round is { State: not RoundState.Completed }) CompleteRound(null);
                    state.GameId = Guid.NewGuid(); state.Status = GameStatus.Lobby; state.Round = null;
                    state.PlayedSongIds.Clear(); state.Undo = null;
                    foreach (var p in state.Players) p.Statistics = new();
                    if (command.Action == "clear-statistics")
                    { state.Attempts.Clear(); state.History.Clear(); state.ScoreChanges.Clear(); state.Buzzes.Clear(); }
                    state.Notice = "Новая игра. Ждем игроков!"; break;
                case "undo": Undo(); break;
                default: throw new InvalidOperationException("Неизвестная команда.");
            }
            await CommitAsync();
            logger.LogInformation("Admin action: {Action}. {Notice}", command.Action, state.Notice);
            return new(true);
        }
        catch (InvalidOperationException e) { state = before; return new(false, e.Message); }
        catch (OverflowException) { state = before; return new(false, "Слишком большое значение счета."); }
        catch { state = before; throw; }
        finally { gate.Release(); }
    }

    private void Prepare(Song song)
    {
        Require(state.Status == GameStatus.Playing, "Сначала начните игру.");
        Require(state.Round is null || state.Round.State == RoundState.Completed, "Завершите или сбросьте текущий раунд.");
        Require(!state.PlayedSongIds.Contains(song.Id), "Этот трек уже сыгран.");
        state.Round = new GameRound { SongId = song.Id, CurrentPoints = song.Points };
        state.History.Add(new RoundHistory { Id = state.Round.Id, GameId = state.GameId, SongId = song.Id,
            SongTitle = song.OriginalTitle, StartedAt = state.Round.StartedAt, OriginalPoints = song.Points, FinalPoints = song.Points });
        state.Undo = null; state.Notice = $"Трек №{song.Order}. Приготовьтесь!";
    }

    private void ActivateHint()
    {
        var round = RequireRound(); var song = catalog.Get(round.SongId);
        Require(round.HasStartedPlayback, "Сначала включите трек.");
        Require(!round.HintUsed, "Подсказка уже использована.");
        Require(!string.IsNullOrWhiteSpace(song.Hint), "У этого трека нет подсказки.");
        round.HintUsed = true; round.CurrentPoints = song.Points / 2; NewPhase(round);
        var history = state.History.Single(x => x.Id == round.Id);
        history.HintUsed = true; history.FinalPoints = round.CurrentPoints;
        state.Undo = null; state.Notice = $"Подсказка открыта. Цена трека: {round.CurrentPoints}";
    }

    private static void NewPhase(GameRound r)
    {
        r.Queue.Clear(); r.UsedAttempts.Clear(); r.Phase++;
        r.BuzzingOpenedAt = DateTimeOffset.UtcNow; r.AcceptingBuzzes = true; r.State = RoundState.BuzzingOpen;
        r.PlaybackPlaying = r.HasStartedPlayback;
    }

    private void Grade(bool correct)
    {
        var round = RequireRound(); Require(round.Queue.Count > 0, "Очередь пуста.");
        var entry = round.Queue[0]; var player = PlayerById(entry.PlayerId);
        var attempt = new AnswerAttempt { GameId = state.GameId, RoundId = round.Id, PlayerId = player.Id,
            PlayerName = player.Name, SongId = round.SongId, Phase = round.Phase, QueuePosition = entry.InitialPosition,
            BuzzedAt = entry.AcceptedAt, ReactionMilliseconds = entry.ReactionTime.TotalMilliseconds,
            IsCorrect = correct, PointsDelta = correct ? round.CurrentPoints : -round.CurrentPoints };
        var change = ChangeScore(player, attempt.PointsDelta, correct ? "Правильный ответ" : "Неправильный ответ", round.Id);
        state.Undo = new UndoAction { Kind = correct ? "correct" : "incorrect", PlayerId = player.Id,
            BeforeStatistics = GameStore.Copy(player.Statistics), Entry = entry,
            BeforeRound = GameStore.Copy(round), AttemptId = attempt.Id, ScoreChangeId = change.Id };
        StatisticsService.RecordAnswer(player.Statistics, correct, round.CurrentPoints); state.Attempts.Add(attempt);
        if (correct) CompleteRound(player);
        else
        {
            round.Queue.RemoveAt(0); UpdateRoundState(round);
            state.Notice = $"Неправильно: {player.Name}, −{round.CurrentPoints}";
            if (round.Queue.Count > 0) state.Notice += $" · сейчас отвечает {PlayerById(round.Queue[0].PlayerId).Name}";
        }
    }

    private void CompleteRound(Player? winner)
    {
        var r = RequireRound(); r.State = RoundState.Completed; r.AcceptingBuzzes = false;
        r.PlaybackPlaying = false;
        r.WinnerPlayerId = winner?.Id; r.WinnerName = winner?.Name; r.Queue.Clear(); state.PlayedSongIds.Add(r.SongId);
        var h = state.History.Single(x => x.Id == r.Id);
        h.CompletedAt = DateTimeOffset.UtcNow; h.WinnerPlayerId = winner?.Id;
        h.FinalPoints = r.CurrentPoints; h.HintUsed = r.HintUsed;
        state.Notice = winner is null ? "Раунд завершен без победителя" : $"Правильно: {winner.Name}, +{r.CurrentPoints}";
    }

    private void ResetRound()
    {
        Require(state.Status == GameStatus.Playing && state.Round is not null, "Нет текущего раунда.");
        var r = state.Round!;
        foreach (var a in state.Attempts.Where(x => x.RoundId == r.Id))
        {
            var p = state.Players.FirstOrDefault(x => x.Id == a.PlayerId);
            if (p is null) continue;
            p.Statistics.Score -= a.PointsDelta;
            if (a.IsCorrect) { p.Statistics.CorrectAnswers--; p.Statistics.TotalPointsWon -= a.PointsDelta; }
            else { p.Statistics.IncorrectAnswers--; p.Statistics.TotalPointsLost += a.PointsDelta; }
        }
        state.Attempts.RemoveAll(x => x.RoundId == r.Id); state.Buzzes.RemoveAll(x => x.RoundId == r.Id);
        foreach (var p in state.Players)
        {
            var buzzes = state.Buzzes.Where(x => x.GameId == state.GameId && x.PlayerId == p.Id).ToArray();
            p.Statistics.QueueEntries = buzzes.Length;
            p.Statistics.TotalReactionMilliseconds = buzzes.Sum(x => x.ReactionMilliseconds);
            p.Statistics.MinReactionMilliseconds = buzzes.Length == 0 ? null : buzzes.Min(x => x.ReactionMilliseconds);
        }
        state.History.RemoveAll(x => x.Id == r.Id); state.ScoreChanges.RemoveAll(x => x.RoundId == r.Id);
        state.PlayedSongIds.Remove(r.SongId); state.Round = null; Prepare(catalog.Get(r.SongId));
    }

    private void Undo()
    {
        var u = state.Undo ?? throw new InvalidOperationException("Нет действия для отмены.");
        var p = PlayerById(u.PlayerId);
        if (u.Kind == "adjust") p.Statistics.Score = u.BeforeScore;
        else
        {
            p.Statistics.Score = u.BeforeStatistics.Score; p.Statistics.CorrectAnswers = u.BeforeStatistics.CorrectAnswers;
            p.Statistics.IncorrectAnswers = u.BeforeStatistics.IncorrectAnswers;
            p.Statistics.TotalPointsWon = u.BeforeStatistics.TotalPointsWon; p.Statistics.TotalPointsLost = u.BeforeStatistics.TotalPointsLost;
            if (u.Kind == "correct")
            {
                state.Round = u.BeforeRound!; state.PlayedSongIds.Remove(state.Round.SongId);
                var h = state.History.Single(x => x.Id == state.Round.Id); h.CompletedAt = null; h.WinnerPlayerId = null;
            }
            else
            {
                var r = RequireRound();
                if (r.Phase != u.BeforeRound!.Phase)
                { r.Phase++; r.UsedAttempts.UnionWith(u.BeforeRound.UsedAttempts); }
                r.Queue.RemoveAll(x => x.PlayerId == u.Entry!.PlayerId);
                r.Queue.Insert(0, u.Entry!); UpdateRoundState(r);
            }
            state.Attempts.RemoveAll(x => x.Id == u.AttemptId);
        }
        state.ScoreChanges.RemoveAll(x => x.Id == u.ScoreChangeId); state.Undo = null; state.Notice = "Последнее действие отменено";
    }

    private ScoreChange ChangeScore(Player p, int delta, string reason, Guid? roundId = null)
    {
        var c = new ScoreChange { GameId = state.GameId, PlayerId = p.Id, PlayerName = p.Name, Delta = delta, Reason = reason, RoundId = roundId };
        state.ScoreChanges.Add(c); return c;
    }
    private static void UpdateRoundState(GameRound r)
    {
        if (r.Queue.Count > 0) { r.State = RoundState.ResolvingQueue; r.PlaybackPlaying = false; }
        else if (r.HasStartedPlayback) NewPhase(r);
        else r.State = RoundState.Prepared;
    }
    private GameRound RequireRound()
    {
        Require(state.Status == GameStatus.Playing && state.Round is { State: not RoundState.Completed }, "Нет активного раунда.");
        return state.Round!;
    }
    private Player PlayerById(Guid id) => state.Players.FirstOrDefault(x => x.Id == id) ?? throw new InvalidOperationException("Игрок не найден.");
    private bool Active(Guid id) => state.Sessions.Any(x => x.PlayerId == id && x.IsActive);
    private Player? Resolve(string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Length != 64) return null;
        var hash = sessions.Hash(token);
        var s = state.Sessions.FirstOrDefault(x => x.IsActive && x.TokenHash == hash);
        return s is null ? null : state.Players.FirstOrDefault(x => x.Id == s.PlayerId);
    }
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private PlayerView PlayerProjection(Player? p, string? error = null) => new(PublicProjection(), p?.Id,
        p is not null && state.Round?.UsedAttempts.Contains(p.Id) == true, error);
    private PublicGame PublicProjection()
    {
        var scores = state.Players.OrderByDescending(x => x.Statistics.Score).ThenByDescending(x => x.Statistics.CorrectAnswers)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).Select((p, index) =>
                new ScoreboardRow(index + 1, p.Id, p.Name, GameStore.Copy(p.Statistics), Active(p.Id))).ToArray();
        PublicRound? round = null;
        if (state.Round is { } r)
        {
            var song = catalog.Get(r.SongId);
            round = new(r.Id, song.Order, r.State, r.CurrentPoints, r.AcceptingBuzzes, r.Phase, r.HintUsed,
                r.HintUsed ? song.Hint : null, r.Queue.Select((e, i) =>
                    new QueueRow(i + 1, e.PlayerId, PlayerById(e.PlayerId).Name, e.SequenceNumber)).ToArray(),
                r.State == RoundState.Completed ? new(song.OriginalTitle, song.OriginalArtist, song.CoverArtist) : null, r.WinnerName);
        }
        return new(state.Version, state.Status, options.Value.MaxPlayers, state.Sessions.Count(x => x.IsActive),
            catalog.Songs.Count, state.PlayedSongIds.Count, round, scores, state.Notice);
    }
    private async Task CommitAsync()
    {
        state.Version++; await store.SaveAsync(state);
        await NotifyAsync();
    }
    private async Task NotifyAsync()
    {
        try { await notifier.PlaybackAsync(Playback()); await notifier.ChangedAsync(state.Version); }
        catch (Exception ex) { logger.LogWarning(ex, "Realtime notification failed; clients can resynchronize."); }
        if (Changed is { } listeners)
            foreach (Action listener in listeners.GetInvocationList())
                try { listener(); } catch (Exception ex) { logger.LogWarning(ex, "UI listener failed."); }
    }

    private PlaybackSnapshot Playback() => new(state.Round?.Id, state.Version, state.Round?.HasStartedPlayback == true,
        state.Status == GameStatus.Playing && state.Round is { PlaybackPlaying: true, State: not RoundState.Completed, Queue.Count: 0 },
        state.Status == GameStatus.Playing && state.Round is { State: not RoundState.Completed, Queue.Count: 0 });

    public async Task SaveSongAsync(SongDraft draft, Stream? upload, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken);
        var previousVersion = state.Version;
        try
        {
            Require(state.Status == GameStatus.Lobby && state.Round is null, "Каталог можно менять в лобби. Сначала начните новую игру.");
            state.Version++;
            await catalog.SaveAsync(draft, upload, state, cancellationToken);
            await NotifyAsync();
        }
        catch { state.Version = previousVersion; throw; }
        finally { gate.Release(); }
    }

    public async Task DeleteSongAsync(string id)
    {
        await gate.WaitAsync();
        var previousVersion = state.Version;
        try
        {
            Require(state.Status == GameStatus.Lobby && state.Round is null, "Каталог можно менять в лобби. Сначала начните новую игру.");
            state.Version++;
            await catalog.DeleteAsync(id, state);
            await NotifyAsync();
        }
        catch { state.Version = previousVersion; throw; }
        finally { gate.Release(); }
    }
}
