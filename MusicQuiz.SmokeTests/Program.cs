using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using MusicQuiz.Domain;

if (args.Length != 1 || !File.Exists(args[0]))
{
    Console.Error.WriteLine("Usage: dotnet run --project MusicQuiz.SmokeTests -- <published executable>"); return 2;
}
var source = Path.GetDirectoryName(Path.GetFullPath(args[0]))!;
var folder = Path.Combine(Path.GetTempPath(), "MusicQuiz-smoke-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(folder);
var logs = new System.Collections.Concurrent.ConcurrentQueue<string>();
var clients = new List<HubConnection>();
Process? server = null;
var count = 0;
void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException("FAILED: " + message); count++; Console.WriteLine("PASS " + message); }
void Copy(string from, string to)
{
    Directory.CreateDirectory(to);
    foreach (var file in Directory.GetFiles(from))
        if (!Path.GetFileName(file).StartsWith("quiz.db", StringComparison.OrdinalIgnoreCase)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
    foreach (var child in Directory.GetDirectories(from))
        if (Path.GetFileName(child) is not ("data" or "DataProtectionKeys" or "logs")) Copy(child, Path.Combine(to, Path.GetFileName(child)));
}
var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop();
var url = $"http://127.0.0.1:{port}";
var cookies = new CookieContainer();
using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies, AllowAutoRedirect = false }) { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(20) };
using var anon = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(url), Timeout = TimeSpan.FromSeconds(20) };
var username = "host-" + Guid.NewGuid().ToString("N")[..10];
var password = Guid.NewGuid().ToString("N");
Process Start()
{
    var exe = Path.GetFileName(args[0]);
    var info = new ProcessStartInfo(Path.Combine(folder, exe)) { UseShellExecute = false, CreateNoWindow = true,
        WorkingDirectory = Path.GetTempPath(), RedirectStandardOutput = true, RedirectStandardError = true };
    info.ArgumentList.Add($"--Game:Port={port}");
    info.Environment["DOTNET_ROOT"] = Path.Combine(folder, "no-external-runtime"); info.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
    var p = new Process { StartInfo = info };
    p.OutputDataReceived += (_, e) => { if (e.Data is not null) logs.Enqueue(e.Data); };
    p.ErrorDataReceived += (_, e) => { if (e.Data is not null) logs.Enqueue(e.Data); };
    p.Start(); p.BeginOutputReadLine(); p.BeginErrorReadLine(); return p;
}
async Task Wait()
{
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    while (true)
    {
        if (server!.HasExited) throw new InvalidOperationException("Server exited");
        try { using var r = await anon.GetAsync("/", cts.Token); if (r.IsSuccessStatusCode) return; } catch (HttpRequestException) { }
        await Task.Delay(100, cts.Token);
    }
}
async Task Stop()
{
    foreach (var client in clients) await client.DisposeAsync(); clients.Clear();
    if (server is null) return;
    if (!server.HasExited) server.Kill(true);
    await server.WaitForExitAsync(); server.Dispose(); server = null;
}
HubConnection Hub(bool admin = false)
{
    var connection = new HubConnectionBuilder().WithUrl(url + "/hubs/game", o => { if (admin) o.Cookies = cookies; }).Build();
    clients.Add(connection); return connection;
}
async Task<string> Token(string path)
{
    var html = await http.GetStringAsync(path);
    var match = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
    if (!match.Success) throw new InvalidOperationException("No antiforgery token at " + path);
    return WebUtility.HtmlDecode(match.Groups[1].Value);
}
static byte[] Audio(int frames = 16)
{
    var bytes = new byte[417 * frames];
    for (var i = 0; i < bytes.Length; i += 417) { bytes[i] = 0xff; bytes[i + 1] = 0xfb; bytes[i + 2] = 0x90; bytes[i + 3] = 0xc4; }
    return bytes;
}
async Task<HttpResponseMessage> Upload(string? id, int order, int points = 300, byte[]? bytes = null, bool csrf = true, string hint = "Synthetic private hint")
{
    using var form = new MultipartFormDataContent();
    foreach (var item in new Dictionary<string, string> { ["id"] = id ?? "", ["title"] = "Synthetic track", ["artist"] = "Synthetic artist", ["cover"] = "Test version",
        ["order"] = order.ToString(), ["points"] = points.ToString(), ["hint"] = hint }) form.Add(new StringContent(item.Value), item.Key);
    if (csrf) form.Add(new StringContent(await Token("/admin")), "__RequestVerificationToken");
    if (bytes is not null) { var content = new ByteArrayContent(bytes); content.Headers.ContentType = new("audio/mpeg"); form.Add(content, "audio", "test.mp3"); }
    return await http.PostAsync("/api/admin/catalog", form);
}
try
{
    Copy(source, folder); server = Start(); await Wait();
    Check(!server.HasExited, "Self-contained application starts without an external runtime, from another working directory");
    using (var r = await anon.GetAsync("/admin")) Check(r.StatusCode == HttpStatusCode.Redirect, "Admin page requires authentication");
    using (var r = await anon.GetAsync("/admin/login")) Check(r.Headers.Location is not null && new Uri(http.BaseAddress!, r.Headers.Location).AbsolutePath == "/admin/setup", "First launch redirects to account setup");
    var outside = Hub(); await outside.StartAsync();
    Check(!(await outside.InvokeAsync<JoinResult>("Join", "Before setup", (string?)null)).Success, "Players cannot join before initial setup");
    using (var request = new HttpRequestMessage(HttpMethod.Post, "/auth/admin/setup"))
    { request.Headers.Host = "external.example"; using var r = await anon.SendAsync(request); Check(r.StatusCode == HttpStatusCode.Forbidden, "Setup rejects a non-local Host even over loopback"); }
    using (var r = await anon.PostAsync("/auth/admin/setup", new FormUrlEncodedContent(new Dictionary<string, string>())))
        Check(r.StatusCode == HttpStatusCode.BadRequest, "Initial setup requires antiforgery");
    var token = await Token("/admin/setup");
    using (var r = await http.PostAsync("/auth/admin/setup", new FormUrlEncodedContent(new Dictionary<string, string>
    { ["username"] = username, ["password"] = password, ["confirmation"] = password, ["__RequestVerificationToken"] = token })))
        Check(r.StatusCode == HttpStatusCode.Redirect && r.Headers.Location?.ToString() == "/admin", "User-chosen credentials create an authenticated owner account");
    var admin = Hub(true); await admin.StartAsync();
    async Task<AdminView> State() => await admin.InvokeAsync<AdminView>("GetAdminState");
    var initial = await State();
    Check(initial.Songs.Count == 0 && initial.Game.Scoreboard.Count == 0 && initial.Game.Status == GameStatus.Lobby && initial.History.Count == 0,
        "New server contains no music, hints, players or history");
    token = await Token("/admin/catalog");
    using (var r = await http.PostAsync("/auth/admin/setup", new FormUrlEncodedContent(new Dictionary<string, string>
    { ["username"] = "replacement", ["password"] = password, ["confirmation"] = password, ["__RequestVerificationToken"] = token })))
        Check(r.StatusCode == HttpStatusCode.Redirect && r.Headers.Location!.ToString().Contains("error="), "Initial setup cannot replace an existing account");
    token = await Token("/admin/catalog");
    using (var r = await http.PostAsync("/auth/admin/logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token })))
        Check(r.StatusCode == HttpStatusCode.Redirect, "Administrator can sign out");
    token = await Token("/admin/login");
    using (var r = await http.PostAsync("/auth/admin/login", new FormUrlEncodedContent(new Dictionary<string, string>
    { ["username"] = username, ["password"] = "incorrect", ["__RequestVerificationToken"] = token })))
        Check(r.Headers.Location?.ToString() == "/admin/login?error=1", "Incorrect credentials are rejected");
    using (var r = await http.PostAsync("/auth/admin/login", new FormUrlEncodedContent(new Dictionary<string, string>
    { ["username"] = username.ToUpperInvariant(), ["password"] = password, ["__RequestVerificationToken"] = token })))
        Check(r.Headers.Location?.ToString() == "/admin", "Login accepts the configured username and password");
    await admin.DisposeAsync(); admin = Hub(true); await admin.StartAsync();
    try { await outside.InvokeAsync<AdminView>("GetAdminState"); Check(false, "Private hub access must fail"); }
    catch (HubException) { Check(true, "SignalR rejects unauthorized administrator methods"); }
    using (var r = await anon.PostAsync("/api/admin/catalog", new StringContent(""))) Check(r.StatusCode == HttpStatusCode.Unauthorized, "Anonymous users cannot upload audio");
    using (var r = await Upload(null, 1, bytes: Audio(), csrf: false)) Check(r.StatusCode == HttpStatusCode.BadRequest, "Upload requires antiforgery");
    using (var r = await Upload(null, 1, bytes: new byte[1024])) Check(r.Headers.Location!.ToString().Contains("error="), "Non-MP3 content is rejected");
    Check((await State()).Songs.Count == 0 && Directory.GetFiles(Path.Combine(folder, "data", "audio")).Length == 0, "Failed upload leaves no catalogue entry or orphan audio");
    using (var r = await Upload(null, 1, bytes: Audio())) Check(r.Headers.Location?.ToString() == "/admin/catalog?saved=1", "Track can be added through the server interface");
    var first = (await State()).Songs.Single();
    using (var r = await Upload(null, 2, 500, Audio())) Check(r.Headers.Location?.ToString() == "/admin/catalog?saved=1", "Second runtime track is added");
    using (var r = await Upload(first.Id, 2, 301, hint: "Edited private hint")) Check(r.Headers.Location?.ToString() == "/admin/catalog?saved=1", "Track hint, points and order can be edited without replacing audio");
    var edited = (await State()).Songs.Single(x => x.Id == first.Id);
    Check(edited.Order == 2 && edited.Points == 301 && edited.Hint == "Edited private hint" && edited.AudioFileName == first.AudioFileName, "Metadata edit and reorder persist correctly");
    using (var r = await Upload(first.Id, 1, 300, Audio(20))) Check(r.Headers.Location?.ToString() == "/admin/catalog?saved=1", "Track audio can be replaced without rebuilding");
    edited = (await State()).Songs.Single(x => x.Id == first.Id);
    Check(edited.AudioFileName != first.AudioFileName && !File.Exists(Path.Combine(folder, "data", "audio", first.AudioFileName)), "Replacement removes the unused private file");
    var second = (await State()).Songs.Single(x => x.Id != first.Id);
    token = await Token("/admin/catalog");
    using (var r = await http.PostAsync("/api/admin/catalog/delete", new FormUrlEncodedContent(new Dictionary<string, string> { ["id"] = second.Id, ["__RequestVerificationToken"] = token })))
        Check(r.Headers.Location?.ToString() == "/admin/catalog?saved=1", "Track can be deleted through the interface");
    Check((await State()).Songs.Count == 1 && !File.Exists(Path.Combine(folder, "data", "audio", second.AudioFileName)), "Deletion removes metadata and private MP3");
    using (var request = new HttpRequestMessage(HttpMethod.Get, $"/api/admin/songs/{first.Id}/audio"))
    {
        request.Headers.Range = new RangeHeaderValue(0, 1023); using var r = await http.SendAsync(request);
        Check(r.StatusCode == HttpStatusCode.PartialContent && r.Content.Headers.ContentRange?.Length == Audio(20).Length
            && (await r.Content.ReadAsByteArrayAsync()).SequenceEqual(Audio(20).Take(1024)), "Runtime MP3 supports authorized HTTP Range and exact uploaded bytes");
    }
    using (var r = await anon.GetAsync($"/api/admin/songs/{first.Id}/audio")) Check(r.StatusCode == HttpStatusCode.Unauthorized, "Player cannot fetch admin audio");
    using (var r = await anon.GetAsync($"/data/audio/{edited.AudioFileName}")) Check(r.StatusCode == HttpStatusCode.NotFound, "Uploaded audio is never exposed as a public static file");
    using (var r = await http.GetAsync("/api/admin/qr")) Check(r.IsSuccessStatusCode && (await r.Content.ReadAsByteArrayAsync()).Take(8).SequenceEqual(new byte[] {137,80,78,71,13,10,26,10}), "Local QR endpoint returns PNG");
    var html = await anon.GetStringAsync("/");
    foreach (Match match in Regex.Matches(html, "(?:href|src)=\"([^\"]+\\.(?:css|js))\""))
    { using var r = await anon.GetAsync("/" + match.Groups[1].Value.TrimStart('/')); Check(r.IsSuccessStatusCode, "Local asset loads: " + match.Groups[1].Value); }
    var players = Enumerable.Range(0, 15).Select(_ => Hub()).ToArray(); await Task.WhenAll(players.Select(x => x.StartAsync()));
    var joined = await Task.WhenAll(players.Select((p, index) => p.InvokeAsync<JoinResult>("Join", "Player " + index, (string?)null)));
    Check(joined.All(x => x.Success) && joined.Select(x => x.View!.PlayerId).Distinct().Count() == 15, "15 real clients join with distinct persistent sessions");
    Check(!(await outside.InvokeAsync<JoinResult>("Join", "PLAYER 0", (string?)null)).Success, "Duplicate names are rejected case-insensitively");
    Check(!(await outside.InvokeAsync<JoinResult>("Join", "Extra", (string?)null)).Success, "Player capacity is enforced");
    async Task Command(string action, Guid? player = null, int value = 0)
    {
        var r = (await State()).Game.Round;
        var result = await admin.InvokeAsync<ActionResult>("AdminAction", new AdminCommand(action, PlayerId: player, Value: value,
            ExpectedRoundId: r?.RoundId, ExpectedAnswererId: r?.Queue.FirstOrDefault()?.PlayerId, ExpectedPhase: r?.Phase));
        Check(result.Success, "Admin action: " + action + (result.Error is null ? "" : " " + result.Error));
    }
    await Command("start"); await Command("next");
    var round = (await State()).Game.Round!;
    Check(!(await players[0].InvokeAsync<ActionResult>("Buzz", joined[0].Token, round.RoundId, round.Phase)).Success, "Prepared track rejects buzz before first playback");
    await Command("play"); var view = await State(); round = view.Game.Round!;
    Check(view.Playback.ShouldPlay && round.AcceptingBuzzes && round.Phase == 1, "First playback automatically enables answers");
    var publicView = await players[0].InvokeAsync<PlayerView>("GetState", joined[0].Token);
    var json = JsonSerializer.Serialize(publicView);
    Check(publicView.Game.Round!.Answer is null && publicView.Game.Round.Hint is null && !json.Contains(first.Id)
        && !json.Contains("Synthetic track") && !json.Contains(edited.AudioFileName) && !json.Contains("Synthetic private hint"), "Public state contains no secret song metadata or unrevealed hint");
    var paused = new TaskCompletionSource<PlaybackSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
    admin.On<PlaybackSnapshot>("PlaybackChanged", p => { if (p.HasStarted && !p.ShouldPlay) paused.TrySetResult(p); });
    var buzzes = await Task.WhenAll(players.Select((p, i) => p.InvokeAsync<ActionResult>("Buzz", joined[i].Token, round.RoundId, round.Phase)));
    var queue = (await State()).Game.Round!.Queue;
    Check(buzzes.All(x => x.Success) && queue.Count == 15 && queue.Select(x => x.SequenceNumber).Distinct().Count() == 15, "15 concurrent buzzes form one ordered queue");
    Check(!(await paused.Task.WaitAsync(TimeSpan.FromSeconds(5))).ShouldPlay, "Accepted buzz immediately sends private pause state over SignalR");
    Check(!(await players[0].InvokeAsync<ActionResult>("Buzz", joined[0].Token, round.RoundId, round.Phase)).Success, "Duplicate buzz is rejected");
    await players[0].DisposeAsync(); players[0] = Hub(); await players[0].StartAsync();
    var restored = await players[0].InvokeAsync<PlayerView>("GetState", joined[0].Token);
    Check(restored.PlayerId == joined[0].View!.PlayerId && restored.HasAttempted && restored.Game.Round!.Queue.Count == 15, "Reconnect restores identity and queue position");
    using (var r = await Upload(first.Id, 1, 999)) Check(r.Headers.Location!.ToString().Contains("error="), "Catalogue is locked during a game");
    Check((await State()).CurrentSong!.Points == 300, "Rejected in-game edit cannot change the answer price");
    await Command("reset-round"); await Command("play"); round = (await State()).Game.Round!;
    for (var i = 0; i < 2; i++) Check((await players[i].InvokeAsync<ActionResult>("Buzz", joined[i].Token, round.RoundId, round.Phase)).Success, "Scenario buzz " + i);
    await Command("incorrect"); view = await State();
    Check(view.Game.Round!.Queue[0].PlayerId == joined[1].View!.PlayerId && !view.Playback.ShouldPlay, "Incorrect answer passes directly to the next player without music");
    await Command("incorrect"); view = await State();
    Check(view.Game.Round!.Queue.Count == 0 && view.Playback.ShouldPlay && view.Game.Round.Phase > round.Phase, "Empty queue automatically resumes music and renews attempts");
    await Command("hint"); round = (await State()).Game.Round!;
    Check(round.Points == 150 && round.HintUsed && round.Hint is not null, "Hint publishes at half price");
    Check((await players[2].InvokeAsync<ActionResult>("Buzz", joined[2].Token, round.RoundId, round.Phase)).Success, "Player buzzes after hint");
    await Command("correct"); view = await State();
    Check(view.Game.Round!.Answer!.Title == "Synthetic track" && !view.Game.Round.AcceptingBuzzes && !view.Playback.ShouldPlay, "Correct answer reveals the answer, stops music and closes the round");
    Check(view.Game.Scoreboard.Single(x => x.PlayerId == joined[0].View!.PlayerId).Statistics.Score == -300
        && view.Game.Scoreboard.Single(x => x.PlayerId == joined[2].View!.PlayerId).Statistics.Score == 150, "Full-price penalties remain while winner receives half price");
    await Command("undo"); Check((await State()).Game.Round!.Queue.Count == 1 && !(await State()).Playback.ShouldPlay, "Undo restores the answerer with music paused");
    await Command("correct"); await Command("adjust", joined[2].View!.PlayerId, 50); await Command("undo"); await Command("finish");
    await Stop(); server = Start(); await Wait();
    var resumed = Hub(); await resumed.StartAsync(); var saved = await resumed.InvokeAsync<PlayerView>("GetState", joined[2].Token);
    Check(saved.PlayerId == joined[2].View!.PlayerId && saved.Game.Status == GameStatus.Finished
        && saved.Game.Scoreboard.Single(x => x.PlayerId == saved.PlayerId).Statistics.Score == 150, "Full restart restores sessions and completed scores");
    admin = Hub(true); await admin.StartAsync();
    Check((await State()).Songs.Single().Id == first.Id && !(await State()).Playback.ShouldPlay, "Runtime catalogue and admin cookie survive restart; audio stays paused");
    Check(!logs.Any(x => x.StartsWith("fail:", StringComparison.Ordinal)), "No server error logs");
    Console.WriteLine($"\nAll {count} smoke checks passed."); return 0;
}
catch (Exception ex) { Console.Error.WriteLine(ex); Console.Error.WriteLine(string.Join('\n', logs)); return 1; }
finally
{
    await Stop();
    var full = Path.GetFullPath(folder);
    if (!full.StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("MusicQuiz-smoke-"))
        throw new InvalidOperationException("Unsafe smoke cleanup");
    for (var retry = 0; retry < 3; retry++)
    {
        try { Directory.Delete(full, true); break; }
        catch (IOException) when (retry < 2) { await Task.Delay(150); }
        catch (UnauthorizedAccessException) when (retry < 2) { await Task.Delay(150); }
    }
}
