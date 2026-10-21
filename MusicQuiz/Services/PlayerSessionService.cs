using System.Security.Cryptography;
using System.Text;

namespace MusicQuiz.Services;

public sealed class PlayerSessionService
{
    public string CreateToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public string NormalizeName(string name) => name.Normalize(NormalizationForm.FormKC).Trim().ToUpperInvariant();
    public string ValidateName(string? name)
    {
        var trimmed = (name ?? "").Normalize(NormalizationForm.FormKC).Trim();
        if (trimmed.Length is < 1 or > 30 || trimmed.Any(char.IsControl))
            throw new InvalidOperationException("Введите имя от 1 до 30 символов.");
        return trimmed;
    }
}
