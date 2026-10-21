using Microsoft.AspNetCore.Components.Authorization;

namespace MusicQuiz.Services;

public sealed class AdminAccessService : IDisposable
{
    private readonly AuthenticationStateProvider provider;
    private Task<AuthenticationState> current;

    public AdminAccessService(AuthenticationStateProvider provider)
    {
        this.provider = provider;
        provider.AuthenticationStateChanged += OnAuthenticationChanged;
        current = provider.GetAuthenticationStateAsync();
    }

    private void OnAuthenticationChanged(Task<AuthenticationState> next) => current = next;

    public async Task<bool> HasAccessAsync()
    {
        var user = (await current).User;
        return user.IsInRole("Admin") && long.TryParse(user.FindFirst("expires")?.Value, out var expiry)
            && DateTimeOffset.UtcNow.ToUnixTimeSeconds() < expiry;
    }

    public void Dispose() => provider.AuthenticationStateChanged -= OnAuthenticationChanged;
}
