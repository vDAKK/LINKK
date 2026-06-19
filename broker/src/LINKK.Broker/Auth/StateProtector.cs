using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LINKK.Broker.Auth;

public sealed class StateProtector : IStateProtector
{
    private readonly byte[] _key;

    public StateProtector(string base64HmacKey) => _key = Convert.FromBase64String(base64HmacKey);

    public string Protect(ConsentState state)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(state);
        var payloadB64 = Base64Url(payload);
        var sig = Sign(payloadB64);
        return $"{payloadB64}.{sig}";
    }

    public bool TryUnprotect(string token, TimeSpan maxAge, long nowUnix, out ConsentState? state)
    {
        state = null;
        if (string.IsNullOrEmpty(token)) return false;

        var dot = token.IndexOf('.');
        if (dot <= 0 || dot == token.Length - 1) return false;

        var payloadB64 = token[..dot];
        var sig = token[(dot + 1)..];

        var expected = Sign(payloadB64);
        if (!CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(sig), Encoding.ASCII.GetBytes(expected)))
            return false;

        ConsentState? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<ConsentState>(FromBase64Url(payloadB64));
        }
        catch (JsonException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
        if (parsed is null) return false;

        var age = nowUnix - parsed.IssuedAtUnix;
        if (age < 0 || age > (long)maxAge.TotalSeconds) return false;

        state = parsed;
        return true;
    }

    private string Sign(string payloadB64)
    {
        using var hmac = new HMACSHA256(_key);
        var mac = hmac.ComputeHash(Encoding.ASCII.GetBytes(payloadB64));
        return Base64Url(mac);
    }

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };
        return Convert.FromBase64String(padded);
    }
}
