using Gantry.Core.Abstractions;
using Xunit;

namespace Gantry.Tests;

public sealed class SecretLeaseTests
{
    [Fact]
    public void DisposeZerosOwnedBytesAndExistingViews()
    {
        byte[] owned = [25, 17, 42];
        using var lease = new SecretLease(owned);
        var view = lease.Bytes;
        Assert.Equal(owned, view.ToArray());

        lease.Dispose();
        lease.Dispose();

        Assert.Equal(new byte[3], owned);
        Assert.Equal(new byte[3], view.ToArray());
        Assert.Throws<ObjectDisposedException>(() => lease.Bytes);
        Assert.Throws<ObjectDisposedException>(() => lease.ComputeDigest([1]));
    }

    [Fact]
    public void DigestMatchesRfc4231AndDependsOnKeyAndContent()
    {
        using var lease = new SecretLease("Hi There"u8.ToArray());
        var key = Enumerable.Repeat((byte)0x0b, 20).ToArray();
        var expected = Convert.FromHexString("B0344C61D8DB38535CA8AFCEAF0BF12B881DC200C9833DA726E9376C2E32CFF7");
        Assert.Equal(expected, lease.ComputeDigest(key));
        Assert.True(lease.MatchesDigest(key, expected));
        Assert.False(lease.MatchesDigest([1], expected));
        Assert.False(lease.MatchesDigest(key, SecretLease.ComputeDigest(key, "Other"u8)));
        Assert.Throws<ArgumentException>(() => lease.ComputeDigest([]));
    }
}
