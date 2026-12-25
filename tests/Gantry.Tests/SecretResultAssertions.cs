using Gantry.Core.Abstractions;
using Xunit;

namespace Gantry.Tests;

internal static class SecretResultAssertions
{
    internal static SecretResolveResult.Failure AssertFailure(SecretFailureKind kind, SecretResolveResult result)
    {
        if (result is SecretResolveResult.Ok ok)
            ok.Lease.Dispose();
        var failure = Assert.IsType<SecretResolveResult.Failure>(result);
        Assert.Equal(kind, failure.Kind);
        return failure;
    }

    internal static string FailureText(SecretResolveResult.Failure failure) =>
        $"{failure.Code} {failure.SafeMessage} {failure.Suggestion}";
}
