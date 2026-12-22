using PPDS.Cli.Commands.CustomApis;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

/// <summary>`custom-apis remove-parameter` and `update-parameter` act on the parameter the user means.</summary>
[Trait("Category", "Unit")]
public class CustomApiParameterSelectorTests
{
    private static readonly CustomApiInfo Api = new()
    {
        UniqueName = "contoso_Api",
        RequestParameters = [new() { Id = Guid.NewGuid(), UniqueName = "Value" }, new() { Id = Guid.NewGuid(), UniqueName = "In" }],
        ResponseProperties = [new() { Id = Guid.NewGuid(), UniqueName = "Value" }, new() { Id = Guid.NewGuid(), UniqueName = "Out" }]
    };

    [Fact]
    public void SharedName_NeedsADirection()
    {
        var error = Assert.Throws<PpdsException>(() => CustomApiParameterSelector.Find(Api, "value", null));

        Assert.Equal(ErrorCodes.Validation.InvalidArguments, error.ErrorCode);
        Assert.Contains("--direction", error.UserMessage);
        Assert.Same(Api.RequestParameters[0], CustomApiParameterSelector.Find(Api, "value", "input"));
        Assert.Same(Api.ResponseProperties[0], CustomApiParameterSelector.Find(Api, "value", "output"));
    }

    [Fact]
    public void UniqueName_NeedsNoDirection()
    {
        Assert.Same(Api.RequestParameters[1], CustomApiParameterSelector.Find(Api, "In", null));
        Assert.Same(Api.ResponseProperties[1], CustomApiParameterSelector.Find(Api, "Out", null));
        Assert.Null(CustomApiParameterSelector.Find(Api, "In", "output"));
        Assert.Null(CustomApiParameterSelector.Find(Api, "Other", null));
    }

    [Theory]
    [InlineData("remove-parameter")]
    [InlineData("update-parameter")]
    public void Command_TakesADirection(string name)
    {
        var command = CustomApisCommandGroup.Create().Subcommands.Single(c => c.Name == name);

        Assert.Empty(command.Parse(["contoso_Api", "Value", "--direction", "output"]).Errors);
        Assert.NotEmpty(command.Parse(["contoso_Api", "Value", "--direction", "sideways"]).Errors);
    }
}
