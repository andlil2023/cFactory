using System.Security.Cryptography;
using System.Text;

namespace CFactory.Host;

/// <summary>Copies original bytes while validating strict UTF-8 and enforcing a raw-byte allowance.</summary>
internal static class BoundedUtf8Copy
{
    internal const int BufferSize = 4096;

    internal readonly record struct Result(long Length, byte[] Sha256);

    /// <summary>
    /// Neither stream is disposed. On any failure the caller must discard the scratch contents;
    /// only a successful return supplies valid metadata.
    /// </summary>
    internal static Result Copy(Stream input, Stream scratch, long allowance)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(allowance);
        var encoding = new UTF8Encoding(false, true);
        var decoder = encoding.GetDecoder();
        var bytes = new byte[BufferSize];
        var chars = new char[encoding.GetMaxCharCount(BufferSize)];
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long count = 0;

        while (true)
        {
            long remaining = allowance - count;
            // At equality, read one byte to distinguish EOF from an overrun.
            int request = remaining == 0 ? 1 : (int)Math.Min(remaining, bytes.Length);
            int read = input.Read(bytes, 0, request);
            if (read == 0)
            {
                int finalChars = decoder.GetChars(bytes, 0, 0, chars, 0, flush: true);
                if (chars.AsSpan(0, finalChars).Contains('\0'))
                    throw new InvalidDataException("NUL is not permitted in UTF-8 text.");
                return new Result(count, hash.GetHashAndReset());
            }
            if (remaining == 0)
                throw new InvalidDataException("Input exceeds the byte allowance.");

            int decoded = decoder.GetChars(bytes, 0, read, chars, 0, flush: false);
            if (chars.AsSpan(0, decoded).Contains('\0'))
                throw new InvalidDataException("NUL is not permitted in UTF-8 text.");
            scratch.Write(bytes, 0, read);
            hash.AppendData(bytes, 0, read);
            count += read;
        }
    }
}
