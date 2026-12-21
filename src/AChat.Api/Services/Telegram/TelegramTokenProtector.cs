using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace AChat.Api.Services.Telegram;

/// <summary>
/// BotFather tokens are secrets of the same class as API keys (§7.3): Data Protection,
/// key ring in the database, a purpose string of their own. Never returned, never logged.
/// </summary>
public sealed class TelegramTokenProtector(IDataProtectionProvider dataProtection)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("achat.telegram-bot-token.v1");

    public byte[] Protect(string token) => _protector.Protect(Encoding.UTF8.GetBytes(token));

    /// <summary>Throws <see cref="CryptographicException"/> when the key ring is gone — the owner re-enters the token.</summary>
    public string Unprotect(byte[] cipher) => Encoding.UTF8.GetString(_protector.Unprotect(cipher));

    /// <summary>A BotFather token: "&lt;digits&gt;:&lt;35+ url-safe chars&gt;".</summary>
    public static bool LooksValid(string token) =>
        System.Text.RegularExpressions.Regex.IsMatch(token, @"^\d{5,}:[A-Za-z0-9_-]{30,}$");

    /// <summary>A fresh account-link token (128 bits, base64url) and its stored hash.</summary>
    public static (string Token, string Hash) NewLinkToken()
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(16));
        return (token, Hash(token));
    }

    public static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] b) =>
        Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
