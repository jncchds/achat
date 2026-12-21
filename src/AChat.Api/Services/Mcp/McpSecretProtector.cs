using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace AChat.Api.Services.Mcp;

/// <summary>
/// An MCP connection's HTTP headers (usually an Authorization bearer) are secrets of the
/// same class as API keys (§7.3): Data Protection, key ring in the database, a purpose of
/// their own. Never returned, never logged — the browser sees header names only.
/// </summary>
public sealed class McpSecretProtector(IDataProtectionProvider dataProtection)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("achat.mcp-headers.v1");

    public byte[]? Protect(IReadOnlyDictionary<string, string>? headers) =>
        headers is not { Count: > 0 }
            ? null
            : _protector.Protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(headers)));

    /// <summary>Throws <see cref="System.Security.Cryptography.CryptographicException"/> when the key ring is gone.</summary>
    public Dictionary<string, string>? Unprotect(byte[]? cipher) =>
        cipher is not { Length: > 0 }
            ? null
            : JsonSerializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(_protector.Unprotect(cipher)));
}
