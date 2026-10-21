using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicQuiz.Domain;
using MusicQuiz.Persistence;
using MusicQuiz.Services;

namespace MusicQuiz.Tests;

public sealed class TestFactory(DbContextOptions<QuizDbContext> options) : IDbContextFactory<QuizDbContext>
{
    public QuizDbContext CreateDbContext() => new(options);
}

public sealed class TestNotifier : IGameNotifier
{
    public List<PlaybackSnapshot> Playback { get; } = [];
    public Task ChangedAsync(long version) => Task.CompletedTask;
    public Task PlaybackAsync(PlaybackSnapshot snapshot) { Playback.Add(snapshot); return Task.CompletedTask; }
}

public sealed class GameStateTests : IAsyncLifetime
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "MusicQuiz-tests-" + Guid.NewGuid().ToString("N"));
    private TestFactory factory = null!;
    private AppStorage storage = null!;
    private SongCatalogService catalog = null!;
    private GameStore store = null!;
    private GameStateService game = null!;
    private string songId = "";
    private readonly TestNotifier notifier = new();
    private Song Song => catalog.Get(songId);
    private GameStateService NewService() => new(store, catalog, new PlayerSessionService(), Options.Create(new GameOptions()), notifier, NullLogger<GameStateService>.Instance);

    public async Task InitializeAsync()
    {
        storage = new(folder, 8192);
        factory = new(new DbContextOptionsBuilder<QuizDbContext>().UseSqlite(new SqliteConnectionStringBuilder { DataSource = storage.DatabasePath }.ToString()).Options);
        store = new(factory);
        catalog = new(factory, storage, NullLogger<SongCatalogService>.Instance);
        await catalog.InitializeAsync(); game = NewService(); await game.InitializeAsync();
        await game.SaveSongAsync(Draft(), Audio()); songId = catalog.Songs.Single().Id;
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (!Path.GetFullPath(folder).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(folder).StartsWith("MusicQuiz-tests-")) throw new InvalidOperationException("Unsafe test cleanup");
        Directory.Delete(folder, true); return Task.CompletedTask;
    }

    private static MemoryStream Audio()
    {
        // Synthetic MPEG frame headers generated in memory; no music or personal fixtures.
        var bytes = new byte[417 * 4];
        for (var i = 0; i < bytes.Length; i += 417) { bytes[i] = 0xff; bytes[i + 1] = 0xfb; bytes[i + 2] = 0x90; bytes[i + 3] = 0xc4; }
        return new(bytes);
    }
    private static SongDraft Draft(int points = 300, int order = 1) => new() { OriginalTitle = "Тестовый трек", OriginalArtist = "Исполнитель теста", CoverArtist = "Тестовая версия", Hint = "Подсказка для теста", Points = points, Order = order };
    private SongDraft Edit(int? points = null, int? order = null) => new() { Id = Song.Id, OriginalTitle = Song.OriginalTitle, OriginalArtist = Song.OriginalArtist, CoverArtist = Song.CoverArtist, Hint = Song.Hint, Points = points ?? Song.Points, Order = order ?? Song.Order };
    private async Task<JoinResult> Join(string name) { var r = await game.JoinAsync(name, null); Assert.True(r.Success, r.Error); return r; }
    private async Task<ActionResult> Admin(string action, Guid? id = null, int value = 0, string? selected = null)
    {
        var r = (await game.GetAdminAsync()).Game.Round;
        return await game.ExecuteAdminAsync(new(action, selected, id, value, r?.RoundId, r?.Queue.FirstOrDefault()?.PlayerId, r?.Phase));
    }
    private async Task Prepare(bool play = true)
    {
        Assert.True((await Admin("start")).Success); Assert.True((await Admin("prepare", selected: songId)).Success);
        if (play) Assert.True((await Admin("play")).Success);
    }
    private async Task<ActionResult> Buzz(JoinResult p) { var r = (await game.GetAdminAsync()).Game.Round!; return await game.BuzzAsync(p.Token, r.RoundId, r.Phase); }
    private async Task<ScoreboardRow> Player(JoinResult p) => (await game.GetPlayerAsync(p.Token)).Game.Scoreboard.Single(x => x.PlayerId == p.View!.PlayerId);

    [Fact] public async Task EmptyCatalogueStartsCleanAndCannotStartAGame()
    { await game.DeleteSongAsync(songId); Assert.Empty(catalog.Songs); Assert.False((await Admin("start")).Success); }

    [Fact] public async Task UploadEditReorderReplaceAndDeletePersistAtRuntime()
    {
        var oldAudio = Song.AudioFileName;
        await game.SaveSongAsync(Draft(500, 1), Audio());
        Assert.Equal(2, Song.Order);
        var edit = Edit(700, 1); edit.Hint = "Новая подсказка";
        await game.SaveSongAsync(edit, Audio());
        Assert.Equal(1, Song.Order); Assert.Equal(700, Song.Points); Assert.Equal("Новая подсказка", Song.Hint);
        Assert.NotEqual(oldAudio, Song.AudioFileName); Assert.False(File.Exists(storage.AudioPath(oldAudio)));
        await catalog.InitializeAsync(); Assert.Equal(700, Song.Points);
        var audio = new SongAudioService(catalog, storage); using (var stream = audio.Open(songId)) Assert.True(stream.CanSeek);
        var removedAudio = Song.AudioFileName; await game.DeleteSongAsync(songId);
        Assert.False(File.Exists(storage.AudioPath(removedAudio))); Assert.Single(catalog.Songs); Assert.Equal(1, catalog.Songs[0].Order);
    }
    [Fact] public async Task MetadataEditRetainsExistingAudio()
    { var name = Song.AudioFileName; await game.SaveSongAsync(Edit(401), null); Assert.Equal(name, Song.AudioFileName); Assert.Equal(401, Song.Points); }
    [Fact] public async Task CatalogueAndSnapshotRollbackTogetherWhenDatabaseWriteFails()
    {
        var version = (await game.GetAdminAsync()).Game.Version;
        var files = Directory.GetFiles(storage.AudioDirectory);
        await using (var db = factory.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER RejectState BEFORE UPDATE ON AppState BEGIN SELECT RAISE(ABORT, 'simulated failure'); END;");
        await Assert.ThrowsAsync<SqliteException>(() => game.SaveSongAsync(Draft(), Audio()));
        Assert.Single(catalog.Songs); Assert.Equal(files, Directory.GetFiles(storage.AudioDirectory));
        Assert.Equal(version, (await game.GetAdminAsync()).Game.Version);
        Assert.Equal(version, (await store.LoadAsync()).Version);
        await using var check = factory.CreateDbContext(); Assert.Equal(1, await check.Songs.CountAsync());
    }
    [Theory] [InlineData(0)] [InlineData(-1)] [InlineData(1000001)]
    public async Task InvalidPricesAreRejected(int price)
    { await Assert.ThrowsAsync<System.ComponentModel.DataAnnotations.ValidationException>(() => game.SaveSongAsync(Edit(price), null)); }
    [Fact] public async Task InvalidAudioIsRejectedWithoutLeavingOrphans()
    {
        var files = Directory.GetFiles(storage.AudioDirectory);
        await Assert.ThrowsAsync<InvalidOperationException>(() => game.SaveSongAsync(Draft(), new MemoryStream(new byte[1024])));
        Assert.Equal(files, Directory.GetFiles(storage.AudioDirectory)); Assert.Single(catalog.Songs);
    }
    [Fact] public async Task OversizedUploadIsRejectedBeforePersistence()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => game.SaveSongAsync(Draft(), new MemoryStream(new byte[8193])));
        Assert.Single(Directory.GetFiles(storage.AudioDirectory)); Assert.Single(catalog.Songs);
    }
    [Theory] [InlineData("../secret.mp3")] [InlineData("file.mp3")] [InlineData("C:\\test.mp3")]
    public void AudioPathsCannotEscapeStorage(string name) => Assert.Throws<InvalidOperationException>(() => storage.AudioPath(name));
    [Fact] public async Task CatalogueCannotChangeDuringAnActiveGame()
    {
        await Prepare(); await Assert.ThrowsAsync<InvalidOperationException>(() => game.SaveSongAsync(Edit(), null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => game.DeleteSongAsync(songId));
        await Admin("new-game"); await game.DeleteSongAsync(songId); Assert.Empty(catalog.Songs);
    }
    [Fact] public async Task FirstPlaybackAutomaticallyOpensAnswers()
    {
        var p = await Join("Игрок"); await Prepare(false); Assert.False((await Buzz(p)).Success);
        Assert.False((await game.GetAdminAsync()).Playback.HasStarted);
        await Admin("play"); var view = await game.GetAdminAsync(); Assert.True(view.Game.Round!.AcceptingBuzzes); Assert.True(view.Playback.ShouldPlay);
        Assert.True((await Buzz(p)).Success); Assert.False((await game.GetAdminAsync()).Playback.ShouldPlay);
    }
    [Fact] public async Task ManualPauseDoesNotDisableAnswers()
    { var p = await Join("Игрок"); await Prepare(); await Admin("pause"); Assert.True((await Buzz(p)).Success); }
    [Fact] public async Task WrongAnswerAdvancesWithoutMusicThenResumesWhenQueueEmpties()
    {
        var a = await Join("Первый"); var b = await Join("Второй"); await Prepare(); await Buzz(a); await Buzz(b);
        var phase = (await game.GetAdminAsync()).Game.Round!.Phase;
        await Admin("incorrect"); var next = await game.GetAdminAsync(); Assert.False(next.Playback.ShouldPlay);
        Assert.Equal(b.View!.PlayerId, next.Game.Round!.Queue[0].PlayerId); Assert.Equal(-300, (await Player(a)).Statistics.Score);
        await Admin("incorrect"); next = await game.GetAdminAsync(); Assert.True(next.Playback.ShouldPlay); Assert.Empty(next.Game.Round!.Queue);
        Assert.True(next.Game.Round.Phase > phase); Assert.True((await Buzz(a)).Success);
        Assert.False((await game.GetAdminAsync()).Playback.ShouldPlay);
    }
    [Fact] public async Task PlaybackCannotBeStartedOverAnAnswerer()
    { var p = await Join("Игрок"); await Prepare(); await Buzz(p); Assert.False((await Admin("play")).Success); Assert.False((await game.GetAdminAsync()).Playback.CanPlay); }
    [Fact] public async Task CorrectAnswerStopsMusicAndEndsAcceptance()
    {
        var a = await Join("Первый"); var b = await Join("Второй"); await Prepare(); await Buzz(a); await Buzz(b); await Admin("correct");
        var view = await game.GetAdminAsync(); Assert.False(view.Playback.ShouldPlay); Assert.False(view.Playback.CanPlay); Assert.False(view.Game.Round!.AcceptingBuzzes);
        Assert.Equal(Song.OriginalTitle, view.Game.Round.Answer!.Title); Assert.Equal(300, (await Player(a)).Statistics.Score); Assert.Equal(0, (await Player(b)).Statistics.Score);
        Assert.False((await Buzz(b)).Success);
    }
    [Fact] public async Task SkippingTrackStopsMusicAndRevealsAnswer()
    { await Prepare(); await Admin("complete"); var v = await game.GetAdminAsync(); Assert.False(v.Playback.ShouldPlay); Assert.NotNull(v.Game.Round!.Answer); }
    [Fact] public async Task RemovingLastAnswererAutomaticallyResumesMusic()
    { var p = await Join("Игрок"); await Prepare(); await Buzz(p); await Admin("remove-player", p.View!.PlayerId); Assert.True((await game.GetAdminAsync()).Playback.ShouldPlay); }
    [Fact] public async Task SkipAnswererDoesNotChargePointsAndResumesMusic()
    { var p = await Join("Игрок"); await Prepare(); await Buzz(p); await Admin("skip"); Assert.True((await game.GetAdminAsync()).Playback.ShouldPlay); Assert.Equal(0, (await Player(p)).Statistics.Score); }
    [Fact] public async Task FifteenConcurrentBuzzesHaveUniqueMonotonicSequenceNumbers()
    {
        var players = new List<JoinResult>(); for (var i = 0; i < 15; i++) players.Add(await Join("Игрок " + i));
        await Prepare(); var r = (await game.GetAdminAsync()).Game.Round!;
        var results = await Task.WhenAll(players.Select(p => Task.Run(() => game.BuzzAsync(p.Token, r.RoundId, r.Phase))));
        Assert.All(results, x => Assert.True(x.Success)); var queue = (await game.GetAdminAsync()).Game.Round!.Queue;
        Assert.Equal(15, queue.Count); Assert.Equal(15, queue.Select(x => x.SequenceNumber).Distinct().Count());
        Assert.Equal(Enumerable.Range(1, 15).Select(x => (long)x), queue.Select(x => x.SequenceNumber)); Assert.False(notifier.Playback.Last().ShouldPlay);
    }
    [Fact] public async Task ConcurrentRepeatedBuzzIsAcceptedOnlyOnce()
    {
        var p = await Join("Игрок"); await Prepare(); var r = (await game.GetAdminAsync()).Game.Round!;
        var results = await Task.WhenAll(Enumerable.Range(0, 15).Select(_ => Task.Run(() => game.BuzzAsync(p.Token, r.RoundId, r.Phase))));
        Assert.Single(results, x => x.Success); Assert.Equal(1, (await Player(p)).Statistics.QueueEntries);
    }
    [Theory] [InlineData("anton")] [InlineData("ANTON")] [InlineData("  Anton  ")]
    public async Task DuplicateNameIsReservedBySession(string name)
    { await Join("Anton"); Assert.False((await game.JoinAsync(name, null)).Success); }
    [Fact] public async Task CapacityReleaseAndReconnectWork()
    {
        var players = new List<JoinResult>(); for (var i = 0; i < 15; i++) players.Add(await Join("Игрок " + i));
        Assert.False((await game.JoinAsync("Лишний", null)).Success);
        var same = await game.JoinAsync("Игрок 0", players[0].Token); Assert.Equal(players[0].View!.PlayerId, same.View!.PlayerId);
        await Admin("release", same.View.PlayerId); Assert.Null((await game.GetPlayerAsync(players[0].Token)).PlayerId);
        var replacement = await Join("Игрок 0"); Assert.NotEqual(players[0].Token, replacement.Token);
    }
    [Fact] public async Task HintHalvesPriceClearsQueueAndReopensAttemptsAutomatically()
    {
        var p = await Join("Игрок"); await Prepare(); await Buzz(p); await Admin("incorrect"); await Admin("hint");
        var r = (await game.GetAdminAsync()).Game.Round!; Assert.Equal(150, r.Points); Assert.Equal(Song.Hint, r.Hint);
        Assert.False((await Admin("hint")).Success); Assert.True((await Buzz(p)).Success); await Admin("correct"); Assert.Equal(-150, (await Player(p)).Statistics.Score);
    }
    [Fact] public async Task HintBeforePlaybackIsRejected()
    { await Prepare(false); Assert.False((await Admin("hint")).Success); }
    [Fact] public async Task OddPriceRoundsDown()
    { await game.SaveSongAsync(Edit(301), null); await Prepare(); await Admin("hint"); Assert.Equal(150, (await game.GetAdminAsync()).Game.Round!.Points); }
    [Fact] public async Task OldPhaseAndOldRoundRequestsAreRejected()
    {
        var p = await Join("Игрок"); await Prepare(); var r = (await game.GetAdminAsync()).Game.Round!;
        await Admin("hint"); Assert.False((await game.BuzzAsync(p.Token, r.RoundId, r.Phase)).Success);
        await Admin("reset-round"); Assert.False((await game.BuzzAsync(p.Token, r.RoundId, r.Phase + 1)).Success);
    }
    [Fact] public async Task PublicDtoContainsNoUnrevealedMetadataHintOrAudio()
    {
        await Prepare(); var view = await game.GetPlayerAsync(null); var json = JsonSerializer.Serialize(view);
        Assert.DoesNotContain(Song.Id, json); Assert.DoesNotContain(Song.OriginalTitle, json); Assert.DoesNotContain(Song.OriginalArtist, json);
        Assert.DoesNotContain(Song.Hint!, json); Assert.DoesNotContain(Song.AudioFileName, json); Assert.Null(view.Game.Round!.Answer);
    }
    [Fact] public async Task StaleGradingCannotChargeTheNextPlayer()
    {
        var a = await Join("Первый"); var b = await Join("Второй"); await Prepare(); await Buzz(a); await Buzz(b);
        var r = (await game.GetAdminAsync()).Game.Round!;
        var command = new AdminCommand("incorrect", ExpectedRoundId: r.RoundId, ExpectedAnswererId: a.View!.PlayerId, ExpectedPhase: r.Phase);
        Assert.True((await game.ExecuteAdminAsync(command)).Success); Assert.False((await game.ExecuteAdminAsync(command)).Success); Assert.Equal(0, (await Player(b)).Statistics.Score);
    }
    [Fact] public async Task UndoWrongAfterAutomaticResumeRestoresAnswererAndPauses()
    {
        var p = await Join("Игрок"); await Prepare(); await Buzz(p); await Admin("incorrect"); await Buzz(p); await Admin("undo");
        var v = await game.GetAdminAsync(); Assert.Single(v.Game.Round!.Queue); Assert.False(v.Playback.ShouldPlay); Assert.Equal(0, (await Player(p)).Statistics.Score); Assert.Empty(v.Attempts);
    }
    [Fact] public async Task UndoCorrectRestoresQueueAndStatistics()
    {
        var p = await Join("Игрок"); await Prepare(); await Buzz(p); await Admin("correct"); await Admin("undo");
        var v = await game.GetAdminAsync(); Assert.Single(v.Game.Round!.Queue); Assert.Null(v.Game.Round.Answer); Assert.False(v.Playback.ShouldPlay);
        Assert.Equal(0, (await Player(p)).Statistics.Score); Assert.Empty(v.PlayedSongIds); Assert.Null(v.History[0].CompletedAt);
    }
    [Fact] public async Task FullRoundResetRevertsPenaltiesAndWaitsForPlayback()
    {
        var p = await Join("Игрок"); await Prepare(); await Buzz(p); await Admin("incorrect"); await Admin("hint"); await Buzz(p); await Admin("correct"); await Admin("reset-round");
        var v = await game.GetAdminAsync(); Assert.Equal(300, v.Game.Round!.Points); Assert.False(v.Game.Round.AcceptingBuzzes); Assert.False(v.Playback.HasStarted);
        Assert.Equal(0, (await Player(p)).Statistics.Score); Assert.Empty(v.Attempts); Assert.Equal(0, (await Player(p)).Statistics.QueueEntries);
    }
    [Fact] public async Task RestartPreservesSessionQueueScoreAndCatalog()
    {
        var p = await Join("Игрок"); await Admin("adjust", p.View!.PlayerId, 50); await Prepare(); await Buzz(p);
        await catalog.InitializeAsync(); game = NewService(); await game.InitializeAsync();
        Assert.Single((await game.GetAdminAsync()).Game.Round!.Queue); Assert.Equal(50, (await Player(p)).Statistics.Score); Assert.False((await game.GetAdminAsync()).Playback.ShouldPlay);
    }
    [Fact] public async Task RestartWithEmptyQueueRequiresManualAudioResume()
    { await Prepare(); game = NewService(); await game.InitializeAsync(); Assert.False((await game.GetAdminAsync()).Playback.ShouldPlay); Assert.True((await game.GetAdminAsync()).Game.Round!.AcceptingBuzzes); }
    [Fact] public async Task ScoreAdjustmentUndoAndArchiveSurviveNewGames()
    {
        var p = await Join("Игрок"); await Admin("adjust", p.View!.PlayerId, -50); await Admin("undo"); Assert.Equal(0, (await Player(p)).Statistics.Score);
        await Prepare(); await Buzz(p); await Admin("correct"); await Admin("finish"); await Admin("new-game");
        Assert.Equal(0, (await Player(p)).Statistics.Score); Assert.Single((await game.GetAdminAsync()).History);
        await game.DeleteSongAsync(songId); Assert.Equal("Тестовый трек", (await game.GetAdminAsync()).History[0].SongTitle);
        await Admin("clear-statistics"); Assert.Empty((await game.GetAdminAsync()).History);
    }
    [Fact] public async Task AdministratorIsCreatedOnceWithAHashAndPersistentLogin()
    {
        var service = new AdminAccountService(factory); Assert.False(await service.IsConfiguredAsync());
        var secret = Guid.NewGuid().ToString("N"); await service.CreateAsync("Ведущий", secret, secret);
        Assert.True(await service.IsConfiguredAsync()); Assert.NotNull(await service.VerifyAsync("ВЕДУЩИЙ", secret));
        Assert.Null(await service.VerifyAsync("другой", secret)); Assert.Null(await service.VerifyAsync("Ведущий", "wrong"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync("Другой", secret, secret));
        await using var db = factory.CreateDbContext(); Assert.DoesNotContain(secret, (await db.AdminAccounts.SingleAsync()).PasswordHash);
    }
    [Fact] public async Task ConcurrentInitialSetupCreatesOnlyOneAccount()
    {
        var service = new AdminAccountService(factory); var secret = Guid.NewGuid().ToString("N");
        async Task<bool> Create(string name) { try { await service.CreateAsync(name, secret, secret); return true; } catch (InvalidOperationException) { return false; } }
        var results = await Task.WhenAll(Create("Первый"), Create("Второй")); Assert.Single(results, x => x);
    }
    [Theory] [InlineData("short", "short")] [InlineData("long-enough-password", "different-password")]
    public async Task InvalidSetupPasswordsAreRejected(string password, string confirmation)
    { await Assert.ThrowsAsync<InvalidOperationException>(() => new AdminAccountService(factory).CreateAsync("Ведущий", password, confirmation)); }
    [Theory] [InlineData("127.0.0.1", "localhost", true)] [InlineData("::1", "[::1]", true)] [InlineData("192.168.1.10", "localhost", false)] [InlineData("127.0.0.1", "external.example", false)]
    public void InitialSetupRequiresLoopbackAddressAndHost(string remote, string host, bool expected)
    {
        var context = new DefaultHttpContext(); context.Connection.RemoteIpAddress = IPAddress.Parse(remote); context.Request.Host = new HostString(host);
        Assert.Equal(expected, AdminAccountService.CanConfigure(context));
    }
}
