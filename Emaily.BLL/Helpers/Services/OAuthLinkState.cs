using Emaily.BLL.DTOs;
using Emaily.BLL.Helpers.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Caching.Memory;
using System;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Emaily.BLL.Helpers.Services;

public class OAuthLinkState(IDataProtectionProvider provider, IMemoryCache cache) : IOAuthLinkState
{
    private const string Purpose = "OAuthLink";
    private readonly IMemoryCache _cache = cache;

    private readonly ITimeLimitedDataProtector _protector =
        provider.CreateProtector(Purpose).ToTimeLimitedDataProtector();

    public string Protect(OAuthIntent intent, TimeSpan lifetime) =>
        _protector.Protect(JsonSerializer.Serialize(intent), lifetime);

    public OAuthIntent? Unprotect(string state)
    {
        if (string.IsNullOrWhiteSpace(state) || state.Length > 2000)
            return null;

        try
        {
            var json = _protector.Unprotect(state);
            return JsonSerializer.Deserialize<OAuthIntent>(json);
        }
        catch (CryptographicException) { return null; }
        catch (JsonException) { return null; }
    }

    private static string GetOAuthLinkStateKey(string state)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(state));
        return $"oauth_link_state:{Convert.ToHexString(hash)}";
    }

    public bool IsOAuthLinkStateRevoked(string state)
    {
        if (string.IsNullOrWhiteSpace(state)) return true;
        return _cache.TryGetValue(GetOAuthLinkStateKey(state), out _);
    }

    public void RevokeOAuthLinkState(string state, TimeSpan lifetime)
    {
        if (string.IsNullOrWhiteSpace(state) || lifetime <= TimeSpan.Zero) return;
        _cache.Set(GetOAuthLinkStateKey(state), true, lifetime);
    }
}
