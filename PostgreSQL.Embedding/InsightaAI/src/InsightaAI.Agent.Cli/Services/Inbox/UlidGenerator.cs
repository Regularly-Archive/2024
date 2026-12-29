using System.Security.Cryptography;

namespace InsightaAI.Agent.Cli.Services.Inbox;

/// <summary>
/// ULID (Universally Unique Lexicographically Sortable Identifier) generator,
/// per the spec at github.com/ulid/spec: 48-bit big-endian millisecond UTC
/// timestamp + 80 bits of CSPRNG randomness, Crockford Base32-encoded to a
/// fixed 26 characters. The leading two zero bits pin the first character to
/// [0-7], which keeps string order identical to time order.
/// </summary>
internal static class UlidGenerator
{
    /// <summary>Fixed character count of every generated id.</summary>
    public const int Length = 26;

    // Crockford Base32: I, L, O and U are excluded (transcription ambiguity /
    // profanity-avoidance per the Crockford encoding).
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    public static string NewId()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        var time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = 5; i >= 0; i--)
        {
            bytes[i] = (byte)time;
            time >>= 8;
        }

        Span<char> result = stackalloc char[Length];
        for (var i = 0; i < result.Length; i++)
        {
            // ULID starts with two zero bits, followed by the 128 timestamp/random bits.
            var value = 0;
            for (var j = 0; j < 5; j++)
            {
                var bit = i * 5 + j - 2;
                value = (value << 1) | (bit < 0 ? 0 : (bytes[bit / 8] >> (7 - bit % 8)) & 1);
            }
            result[i] = Alphabet[value];
        }
        return new string(result);
    }
}
