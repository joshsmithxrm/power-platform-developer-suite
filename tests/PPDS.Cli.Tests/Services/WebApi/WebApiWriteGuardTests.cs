using PPDS.Cli.Services.WebApi;
using Xunit;

namespace PPDS.Cli.Tests.Services.WebApi;

public class WebApiWriteGuardTests
{
    [Theory]
    [InlineData("POST")]
    [InlineData("PATCH")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public void IsMutating_MutatingMethods_ReturnsTrue(string methodName)
    {
        var method = new HttpMethod(methodName);
        Assert.True(WebApiWriteGuard.IsMutating(method));
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    [InlineData("OPTIONS")]
    public void IsMutating_SafeMethods_ReturnsFalse(string methodName)
    {
        var method = new HttpMethod(methodName);
        Assert.False(WebApiWriteGuard.IsMutating(method));
    }
}
