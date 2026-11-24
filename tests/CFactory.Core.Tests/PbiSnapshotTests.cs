using System.Security.Cryptography;
using System.Text;
using CFactory.Core;

namespace CFactory.Core.Tests;

public class PbiSnapshotTests
{
    [Fact]
    public void Create_hashes_utf8_bytes()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", PbiSnapshot.Create("abc").Sha256);
    }

    [Fact]
    public void Create_preserves_text_exactly()
    {
        const string text = "<div>Åtgärd \"x\"</div>\r\n\tline2";
        var snapshot = PbiSnapshot.Create(text);
        Assert.Equal(text, snapshot.Text, StringComparer.Ordinal);
        Assert.True(snapshot.IsIntact());
    }

    [Fact]
    public void IsIntact_false_when_text_differs()
    {
        var hashOfAbc = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("abc")));
        Assert.False(new PbiSnapshot("abd", hashOfAbc).IsIntact());
    }
}
