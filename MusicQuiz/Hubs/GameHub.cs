using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using MusicQuiz.Domain;
using MusicQuiz.Services;

namespace MusicQuiz.Hubs;

public sealed class GameHub(GameStateService game, AdminAccountService accounts) : Hub
{
    public async Task<JoinResult> Join(string name, string? token) => await accounts.IsConfiguredAsync()
        ? await game.JoinAsync(name, token) : new(false, null, null, "Ведущий ещё не настроил сервер.");
    public Task<PlayerView> GetState(string? token) => game.GetPlayerAsync(token);
    public Task<ActionResult> Buzz(string token, Guid roundId, int phase) => game.BuzzAsync(token, roundId, phase);
    [Authorize(Roles = "Admin")]
    public Task<AdminView> GetAdminState() => game.GetAdminAsync();
    [Authorize(Roles = "Admin")]
    public Task<ActionResult> AdminAction(AdminCommand command) => game.ExecuteAdminAsync(command);
    public override async Task OnConnectedAsync()
    {
        if (Context.User?.IsInRole("Admin") == true) await Groups.AddToGroupAsync(Context.ConnectionId, "administrators");
        await base.OnConnectedAsync();
    }
}
public sealed class SignalRGameNotifier(IHubContext<GameHub> hub) : IGameNotifier
{
    public Task ChangedAsync(long version) => hub.Clients.All.SendAsync("GameStateChanged", version);
    public Task PlaybackAsync(PlaybackSnapshot snapshot) => hub.Clients.Group("administrators").SendAsync("PlaybackChanged", snapshot);
}
