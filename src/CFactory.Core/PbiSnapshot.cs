using System.Security.Cryptography;
using System.Text;

namespace CFactory.Core;

public sealed record PbiSnapshot(string Text, string Sha256)
{
    public static PbiSnapshot Create(string text) => new(text, Hash(text));

    public bool IsIntact() => string.Equals(Hash(Text), Sha256, StringComparison.Ordinal);

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
