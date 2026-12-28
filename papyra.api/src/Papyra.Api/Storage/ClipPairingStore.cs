using System.Security.Cryptography;
using System.Text;

namespace Papyra.Api.Storage;

public sealed class ClipPairingStore(TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int MaxWaiting = 100;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (string Token, int UserId, DateTimeOffset Expires)> _waiting = new(StringComparer.Ordinal);

    public static bool IsChallenge(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigitLower);

    public static string ChallengeOf(string verifier) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(verifier)));

    public bool Put(string challenge, int userId, string token)
    {
        lock (_gate)
        {
            Prune();
            if (_waiting.Count >= MaxWaiting || _waiting.ContainsKey(challenge)) return false;
            _waiting[challenge] = (token, userId, clock.GetUtcNow() + Lifetime);
            return true;
        }
    }

    public bool Has(string challenge)
    {
        lock (_gate)
        {
            Prune();
            return _waiting.ContainsKey(challenge);
        }
    }

    public string? Take(string verifier)
    {
        var challenge = ChallengeOf(verifier);
        lock (_gate)
        {
            Prune();
            return _waiting.Remove(challenge, out var entry) ? entry.Token : null;
        }
    }

    private void Prune()
    {
        var now = clock.GetUtcNow();
        foreach (var key in _waiting.Where(e => e.Value.Expires <= now).Select(e => e.Key).ToList()) _waiting.Remove(key);
    }
}
