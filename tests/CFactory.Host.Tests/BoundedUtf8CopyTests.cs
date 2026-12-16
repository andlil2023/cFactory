using System.Security.Cryptography;
using System.Text;
using CFactory.Host;

namespace CFactory.Host.Tests;

public class BoundedUtf8CopyTests
{
    private static void AssertResult(byte[] expected, MemoryStream scratch, BoundedUtf8Copy.Result result)
    {
        Assert.Equal(expected, scratch.ToArray());
        Assert.Equal((long)expected.Length, result.Length);
        Assert.Equal(SHA256.HashData(expected), result.Sha256);
    }

    [Fact]
    public void CopiesRealFileWithoutChangingBomOrLineEndings()
    {
        byte[] fixture = [0xef, 0xbb, 0xbf, .. Encoding.UTF8.GetBytes("héllo\r\n🌍\n")];
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, fixture);
            using var input = File.OpenRead(path);
            using var scratch = new MemoryStream();
            AssertResult(fixture, scratch, BoundedUtf8Copy.Copy(input, scratch, fixture.Length));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void EmptyInputAtZeroAllowanceSucceedsAndLeavesStreamsOpen()
    {
        using var input = new Source([]);
        using var scratch = new Scratch(input);
        AssertResult([], scratch, BoundedUtf8Copy.Copy(input, scratch, 0));
        Assert.False(input.Disposed);
        Assert.False(scratch.Disposed);
    }

    [Theory]
    [InlineData(new byte[] { 65, 0, 66 }, true)]
    [InlineData(new byte[] { 0xc2, 0x41 }, false)]
    [InlineData(new byte[] { 0xf0, 0x9f, 0x8c }, false)]
    public void InvalidTextFails(byte[] bytes, bool nul)
    {
        using var input = new Source(bytes);
        using var scratch = new Scratch(input);
        if (nul)
            Assert.Throws<InvalidDataException>(() => BoundedUtf8Copy.Copy(input, scratch, bytes.Length));
        else
            Assert.Throws<DecoderFallbackException>(() => BoundedUtf8Copy.Copy(input, scratch, bytes.Length));
        Assert.False(input.Disposed);
        Assert.False(scratch.Disposed);
    }

    [Fact]
    public void SplitScalarThenFullReadPreservesBytes()
    {
        byte[] bytes = [0xf0, 0x9f, 0x8c, 0x8d, .. Enumerable.Repeat((byte)'a', BoundedUtf8Copy.BufferSize - 1)];
        using var input = new Source(bytes) { FirstReadLimit = 3 };
        using var scratch = new Scratch(input);
        var result = BoundedUtf8Copy.Copy(input, scratch, bytes.Length + BoundedUtf8Copy.BufferSize);
        Assert.Equal(3, input.Returned[0]);
        Assert.Equal(BoundedUtf8Copy.BufferSize, input.Requests[1]);
        Assert.Equal(BoundedUtf8Copy.BufferSize, input.Returned[1]);
        AssertResult(bytes, scratch, result);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(10000, 10001)]
    [InlineData(10000, 20000)]
    [InlineData(10000, 10000)]
    public void NonSeekableInputEnforcesRawByteLimit(int allowance, int length)
    {
        byte[] bytes = Enumerable.Repeat((byte)'x', length).ToArray();
        using var input = new Source(bytes);
        using var scratch = new Scratch(input);
        if (length == allowance)
        {
            AssertResult(bytes, scratch, BoundedUtf8Copy.Copy(input, scratch, allowance));
            Assert.True(scratch.WroteBeforeEof);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => BoundedUtf8Copy.Copy(input, scratch, allowance));
            Assert.True(scratch.Length <= allowance);
            Assert.Equal(allowance + 1, input.TotalRead);
        }
        Assert.All(input.Requests, n => Assert.InRange(n, 1, BoundedUtf8Copy.BufferSize));
        Assert.All(scratch.WriteEnds, end => Assert.True(end <= allowance));
    }

    [Fact]
    public void NegativeAllowanceFailsBeforeIo()
    {
        using var input = new Source([65]);
        using var scratch = new Scratch(input);
        Assert.Throws<ArgumentOutOfRangeException>(() => BoundedUtf8Copy.Copy(input, scratch, -1));
        Assert.Empty(input.Requests);
        Assert.Empty(scratch.WriteEnds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IoFailureAfterProgressLeavesBothStreamsOpen(bool readFailure)
    {
        using var input = new Source(Enumerable.Repeat((byte)'a', 10000).ToArray()) { FailAfterFirstRead = readFailure };
        using var scratch = new Scratch(input) { FailAfterFirstWrite = !readFailure };
        Assert.Throws<IOException>(() => BoundedUtf8Copy.Copy(input, scratch, 10000));
        Assert.NotEmpty(scratch.WriteEnds);
        Assert.False(input.Disposed);
        Assert.False(scratch.Disposed);
    }

    private sealed class Source(byte[] data) : Stream
    {
        private int offset;
        public int FirstReadLimit { get; init; } = int.MaxValue;
        public bool FailAfterFirstRead { get; init; }
        public bool Disposed { get; private set; }
        public int TotalRead => offset;
        public List<int> Requests { get; } = [];
        public List<int> Returned { get; } = [];
        public bool EofObserved { get; private set; }
        public override int Read(byte[] buffer, int bufferOffset, int count)
        {
            Requests.Add(count);
            if (FailAfterFirstRead && Requests.Count > 1) throw new IOException("read failure");
            int n = Math.Min(count, data.Length - offset);
            if (Requests.Count == 1) n = Math.Min(n, FirstReadLimit);
            Array.Copy(data, offset, buffer, bufferOffset, n);
            offset += n;
            Returned.Add(n);
            if (n == 0) EofObserved = true;
            return n;
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class Scratch(Source input) : MemoryStream
    {
        public bool Disposed { get; private set; }
        public bool FailAfterFirstWrite { get; init; }
        public bool WroteBeforeEof { get; private set; }
        public List<long> WriteEnds { get; } = [];
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailAfterFirstWrite && WriteEnds.Count > 0) throw new IOException("write failure");
            base.Write(buffer, offset, count);
            WriteEnds.Add(Position);
            if (!input.EofObserved) WroteBeforeEof = true;
        }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
