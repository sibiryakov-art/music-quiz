using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace MusicQuiz.Services;
public sealed class LanAddressService(IOptions<Domain.GameOptions> options)
{
    public IReadOnlyList<string> GetAddresses() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
        .OrderBy(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork) ? 0 : 1)
        .ThenBy(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 1)
        .SelectMany(n => n.GetIPProperties().UnicastAddresses)
        .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."))
        .Select(a => $"http://{a.Address}:{options.Value.Port}").Distinct().ToArray();
    public string PrimaryAddress => GetAddresses().FirstOrDefault() ?? $"http://localhost:{options.Value.Port}";
}
