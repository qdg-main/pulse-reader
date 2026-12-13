using System.Security.Cryptography;
using System.Text;

namespace PulseReader.Monitoring;

internal sealed class WindowTextFingerprinter : IDisposable
{
    private readonly byte[] _salt = RandomNumberGenerator.GetBytes(32);
    private bool _disposed;

    public WindowTextFingerprint Create(string text)
    {
        var hash = CreateTextHash(text);
        var words = Tokenize(text);
        return new WindowTextFingerprint(
            hash,
            words.Select(word => Hash(word.Value.ToLowerInvariant())).ToArray(),
            words.Count);
    }

    internal string CreateTextHash(string text)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return Hash(Normalize(text));
    }

    public IReadOnlyList<TextToken> Tokenize(string text)
    {
        var tokens = new List<TextToken>();
        var start = -1;
        for (var index = 0; index <= text.Length; index++)
        {
            var tokenCharacter = index < text.Length
                                 && (char.IsLetterOrDigit(text[index])
                                     || text[index] is '\'' or '\u2019');
            if (tokenCharacter && start < 0)
            {
                start = index;
            }
            else if (!tokenCharacter && start >= 0)
            {
                tokens.Add(new TextToken(text[start..index], start));
                start = -1;
            }
        }

        return tokens;
    }

    private string Hash(string value)
    {
        var valueBytes = Encoding.UTF8.GetBytes(value);
        var input = new byte[_salt.Length + valueBytes.Length];
        _salt.CopyTo(input, 0);
        valueBytes.CopyTo(input, _salt.Length);
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static string Normalize(string value) =>
        string.Join(
                ' ',
                value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CryptographicOperations.ZeroMemory(_salt);
    }

    internal readonly record struct TextToken(string Value, int Start);
}
