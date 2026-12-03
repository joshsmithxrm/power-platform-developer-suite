using FluentAssertions;
using PPDS.Cli.Commands.Data;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Cli.Tests.Commands;

[Trait("Category", "Unit")]
public class ImportCommandUserMappingTests
{
    // --strip-owner-fields without --user-mapping must not build a mapping: a mapping with the
    // importing user as default rewrote every lookup to a user or a team that is not an owner
    // field (#2038).
    [Fact]
    public async Task StripOwnerFields_WithoutMappingFile_UsesNoUserMapping()
    {
        var mappings = await ImportCommand.LoadUserMappingsAsync(
            userMappingFile: null,
            stripOwnerFields: true,
            IProgressReporter.Silent,
            CancellationToken.None);

        mappings.Should().BeNull();
    }

    [Fact]
    public async Task NoMappingFile_NoStrip_UsesNoUserMapping()
    {
        var mappings = await ImportCommand.LoadUserMappingsAsync(
            userMappingFile: null,
            stripOwnerFields: false,
            IProgressReporter.Silent,
            CancellationToken.None);

        mappings.Should().BeNull();
    }
}
