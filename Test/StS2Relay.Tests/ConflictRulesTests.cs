using StS2Relay.Common;
using Xunit;

namespace StS2Relay.Tests;

public sealed class ConflictRulesTests
{
    [Theory]
    [InlineData("DirectConnectIP", true)]
    [InlineData("AutoReconnectMinCore", true)]
    [InlineData("AutoReconnectSomething", true)]
    [InlineData("Author.AutoReconnect.Entry", true)]
    [InlineData("STS2HostCardAuthority", true)]
    [InlineData("sts2relay", false)]
    [InlineData("BaseLib", false)]
    [InlineData("RitsuLib", false)]
    public void DetectsKnownConflicts(string name, bool expected)
    {
        Assert.Equal(expected, ConflictRules.IsConflictName(name));
    }
}
