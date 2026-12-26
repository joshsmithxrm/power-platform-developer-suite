using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Roles;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Services.Roles;
using PPDS.Cli.Services.Users;
using PPDS.Cli.Tests.Services.Shared;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using Xunit;
using RolesShowCommand = PPDS.Cli.Commands.Roles.ShowCommand;
using UsersRolesCommand = PPDS.Cli.Commands.Users.RolesCommand;
using UsersShowCommand = PPDS.Cli.Commands.Users.ShowCommand;

namespace PPDS.Cli.Tests.Commands.Roles;

/// <summary>
/// <c>roles assign</c> and <c>roles remove</c> end to end over an in-memory Dataverse: a role name or a domain name
/// that matches more than one record is refused before any write, and a name resolves in the scope the platform uses
/// (#1937). The fake answers each query from its conditions, so the same tests run against any query shape.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class RoleAssignmentLookupTests
{
    private static readonly Guid Contoso = Guid.Parse("b0000000-0000-0000-0000-000000000001");
    private static readonly Guid East = Guid.Parse("b0000000-0000-0000-0000-000000000002");
    private static readonly Guid West = Guid.Parse("b0000000-0000-0000-0000-000000000003");

    // "Salesperson" is a root role of Contoso (copied into East and West) and also a root role created in East,
    // so business unit East holds two roles of that name.
    private static readonly Guid SalesContoso = Guid.Parse("a0000000-0000-0000-0000-000000000001");
    private static readonly Guid SalesContosoInEast = Guid.Parse("a0000000-0000-0000-0000-000000000002");
    private static readonly Guid SalesContosoInWest = Guid.Parse("a0000000-0000-0000-0000-000000000003");
    private static readonly Guid SalesEast = Guid.Parse("a0000000-0000-0000-0000-000000000004");

    // "Planner" is a root role created in West and another created in East (West's is stored first).
    private static readonly Guid PlannerWest = Guid.Parse("a0000000-0000-0000-0000-000000000011");
    private static readonly Guid PlannerEast = Guid.Parse("a0000000-0000-0000-0000-000000000012");

    // "Auditor" is one root role of Contoso, copied into East and West.
    private static readonly Guid AuditorContoso = Guid.Parse("a0000000-0000-0000-0000-000000000021");
    private static readonly Guid AuditorInEast = Guid.Parse("a0000000-0000-0000-0000-000000000022");
    private static readonly Guid AuditorInWest = Guid.Parse("a0000000-0000-0000-0000-000000000023");

    // Two business units named "North", one under East and one under West: the platform makes a business unit name
    // unique only within its parent (BusinessUnitAlreadyExists, 0x80048d32).
    private static readonly Guid NorthUnderEast = Guid.Parse("b0000000-0000-0000-0000-000000000004");
    private static readonly Guid NorthUnderWest = Guid.Parse("b0000000-0000-0000-0000-000000000005");

    // "Clerk" exists only in the North under East; "Reviewer" exists in both Norths.
    private static readonly Guid ClerkNorthEast = Guid.Parse("a0000000-0000-0000-0000-000000000031");
    private static readonly Guid ReviewerNorthEast = Guid.Parse("a0000000-0000-0000-0000-000000000032");
    private static readonly Guid ReviewerNorthWest = Guid.Parse("a0000000-0000-0000-0000-000000000033");

    private static readonly Guid Ann = Guid.Parse("c0000000-0000-0000-0000-000000000001"); // in East
    private static readonly Guid Ben = Guid.Parse("c0000000-0000-0000-0000-000000000002"); // in Contoso
    private static readonly Guid Dup1 = Guid.Parse("c0000000-0000-0000-0000-000000000003");
    private static readonly Guid Dup2 = Guid.Parse("c0000000-0000-0000-0000-000000000004");
    private static readonly Guid Cal = Guid.Parse("c0000000-0000-0000-0000-000000000005"); // in East

    private static readonly Regex GuidPattern = new(
        "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    private readonly FakeDataverse _dataverse = new();

    public RoleAssignmentLookupTests()
    {
        _dataverse.BusinessUnit(Contoso, "Contoso", parent: null);
        _dataverse.BusinessUnit(East, "East", parent: Contoso);
        _dataverse.BusinessUnit(West, "West", parent: Contoso);
        _dataverse.BusinessUnit(NorthUnderEast, "North", parent: East);
        _dataverse.BusinessUnit(NorthUnderWest, "North", parent: West);

        _dataverse.Role(SalesContoso, "Salesperson", Contoso, parent: null);
        _dataverse.Role(SalesContosoInEast, "Salesperson", East, parent: SalesContoso);
        _dataverse.Role(SalesContosoInWest, "Salesperson", West, parent: SalesContoso);
        _dataverse.Role(SalesEast, "Salesperson", East, parent: null);
        _dataverse.Role(PlannerWest, "Planner", West, parent: null);
        _dataverse.Role(PlannerEast, "Planner", East, parent: null);
        _dataverse.Role(AuditorContoso, "Auditor", Contoso, parent: null);
        _dataverse.Role(AuditorInEast, "Auditor", East, parent: AuditorContoso);
        _dataverse.Role(AuditorInWest, "Auditor", West, parent: AuditorContoso);
        _dataverse.Role(ClerkNorthEast, "Clerk", NorthUnderEast, parent: null);
        _dataverse.Role(ReviewerNorthEast, "Reviewer", NorthUnderEast, parent: null);
        _dataverse.Role(ReviewerNorthWest, "Reviewer", NorthUnderWest, parent: null);

        _dataverse.User(Ann, "ann@contoso.example", "Ann Example", East);
        _dataverse.User(Ben, "ben@contoso.example", "Ben Example", Contoso);
        _dataverse.User(Dup1, "dup@contoso.example", "Dup One", East);
        _dataverse.User(Dup2, "dup@contoso.example", "Dup Two", West);

        _dataverse.Holds(Ann, SalesEast);
        _dataverse.Holds(Ann, SalesContosoInEast);
        _dataverse.Holds(Ann, AuditorInEast);
        _dataverse.Holds(Ann, ReviewerNorthEast);

        _dataverse.User(Cal, "cal@contoso.example", "Cal Example", East);
        _dataverse.Holds(Cal, ReviewerNorthEast);
        _dataverse.Holds(Cal, ReviewerNorthWest);
    }

    #region Several roles match: refused, nothing written

    [Fact]
    public async Task Assign_NameMatchesTwoRolesInTheUsersBusinessUnit_RefusedAndNothingWritten()
    {
        var (exit, output) = await Run(AssignCommand.Create, "Salesperson", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal("Validation.NameMatchesMultipleRecords", error.GetProperty("code").GetString());
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Remove_NameMatchesTwoRolesTheUserHolds_RefusedAndNothingWritten()
    {
        var (exit, output) = await Run(RemoveCommand.Create, "Salesperson", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal("Validation.NameMatchesMultipleRecords",
            output.RootElement.GetProperty("error").GetProperty("code").GetString());
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Refusal_MessageListsEachMatchWithItsBusinessUnit_AndHowToNameOne_WithoutIds()
    {
        var (_, output) = await Run(AssignCommand.Create, "Salesperson", "--user", "ann@contoso.example");

        var message = output.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("'Salesperson' matches 2 roles", message);
        Assert.Contains("business unit 'East'", message);
        Assert.Contains("inherited", message);
        Assert.Contains("--business-unit", message);
        Assert.Contains("role id", message);
        Assert.Contains("Nothing was changed", message);
        Assert.DoesNotMatch(GuidPattern, message);
    }

    [Fact]
    public async Task Refusal_DetailsCarryTheIdOfEachMatch()
    {
        var (_, output) = await Run(AssignCommand.Create, "Salesperson", "--user", "ann@contoso.example");

        var details = output.RootElement.GetProperty("error").GetProperty("details").GetString()!;
        Assert.Contains(SalesEast.ToString("D"), details);
        Assert.Contains(SalesContosoInEast.ToString("D"), details);
        Assert.DoesNotContain(SalesContoso.ToString("D"), details);
    }

    [Fact]
    public async Task Assign_DomainNameMatchesTwoUsers_RefusedAndNothingWritten()
    {
        var (exit, output) = await Run(AssignCommand.Create, "Auditor", "--user", "dup@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal("Validation.NameMatchesMultipleRecords", error.GetProperty("code").GetString());
        Assert.DoesNotMatch(GuidPattern, error.GetProperty("message").GetString()!);
        Assert.Contains(Dup1.ToString("D"), error.GetProperty("details").GetString()!);
        Assert.Contains(Dup2.ToString("D"), error.GetProperty("details").GetString()!);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Remove_DomainNameMatchesTwoUsers_RefusedAndNothingWritten()
    {
        var (exit, _) = await Run(RemoveCommand.Create, "Auditor", "--user", "dup@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        _dataverse.AssertNoWrites();
    }

    #endregion

    #region One role named exactly: resolved

    /// <summary>
    /// The lookups read 250 rows a page, and a role has a copy in every business unit. Without an order Dataverse
    /// promises none, so a page could repeat one row and leave out another: a lost row can hide a second role of the
    /// name, a repeated one can look like two.
    /// </summary>
    [Fact]
    public async Task NameLookups_ReadTheirPagesInTheOrderOfThePrimaryId()
    {
        var (exit, _) = await Run(AssignCommand.Create, "Planner", "--user", "ben@contoso.example", "--business-unit", "West");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.All(NotEmpty(_dataverse.OrdersOfLookups("role", "name")), o => Assert.Equal(["roleid"], o));
        Assert.All(NotEmpty(_dataverse.OrdersOfLookups("businessunit", "name")), o => Assert.Equal(["businessunitid"], o));
        Assert.All(NotEmpty(_dataverse.OrdersOfLookups("systemuser", "domainname")), o => Assert.Equal(["systemuserid"], o));

        static List<string[]> NotEmpty(List<string[]> orders)
        {
            Assert.NotEmpty(orders);
            return orders;
        }
    }

    [Fact]
    public async Task Assign_UniqueName_ForAUserOfTheRootBusinessUnit_AssignsThatRole()
    {
        var (exit, _) = await Run(AssignCommand.Create, "Auditor", "--user", "ben@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ben, AuditorContoso)], _dataverse.Writes);
    }

    [Fact]
    public async Task Assign_UniqueName_ForAUserOfAChildBusinessUnit_AssignsTheRoleOfTheUsersBusinessUnit()
    {
        var (exit, _) = await Run(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ann, AuditorInEast)], _dataverse.Writes);
    }

    [Fact]
    public async Task Assign_SettingOff_NameOfTwoDifferentRootRolesInTwoUnits_RefusedListingBoth_NothingWritten()
    {
        // East's Planner is in Ann's business unit, but West's Planner is a different role, not a copy of it: the
        // name is refused whatever the setting says, so a misread setting can never pick one of them silently.
        _dataverse.OwnershipAcrossBusinessUnits(false);

        var (exit, output) = await Run(AssignCommand.Create, "Planner", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal("Validation.NameMatchesMultipleRecords", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("'Planner' matches 2 roles in different business units, and they are not all copies of one role", message);
        Assert.Contains("business unit 'East'", message);
        Assert.Contains("business unit 'West'", message);
        Assert.Contains("--business-unit", message);
        Assert.DoesNotMatch(GuidPattern, message);
        var details = error.GetProperty("details").GetString()!;
        Assert.Contains(PlannerEast.ToString("D"), details);
        Assert.Contains(PlannerWest.ToString("D"), details);
        _dataverse.AssertNoWrites();
    }

    [Theory]
    [InlineData("<OrgSettings xmlns=\"urn:x\"><EnableOwnershipAcrossBusinessUnits>true</EnableOwnershipAcrossBusinessUnits></OrgSettings>")]
    [InlineData("<OrgSettings><enableownershipacrossbusinessunits>true</enableownershipacrossbusinessunits></OrgSettings>")]
    [InlineData("<OrgSettings><Features><EnableOwnershipAcrossBusinessUnits>true</EnableOwnershipAcrossBusinessUnits></Features></OrgSettings>")]
    [InlineData("<OrgSettings><EnableRecordOwnershipAcrossBusinessUnits>true</EnableRecordOwnershipAcrossBusinessUnits></OrgSettings>")]
    public async Task Assign_SettingStoredInAShapeNotRead_NameOfTwoDifferentRoles_StillRefused_NothingWritten(string settings)
    {
        // Each shape is read as "off" (the setting's name and storage are unverified offline); with a different role of
        // the same name in another business unit, assign must refuse rather than pick the user's business unit's one.
        _dataverse.OrgDbOrgSettings(settings);

        var (exit, output) = await Run(AssignCommand.Create, "Planner", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal("Validation.NameMatchesMultipleRecords",
            output.RootElement.GetProperty("error").GetProperty("code").GetString());
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_Success_OutputNamesTheBusinessUnitOfTheRoleAssigned()
    {
        var (exit, output) = await Run(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        var data = output.RootElement.GetProperty("data");
        Assert.Equal(AuditorInEast, data.GetProperty("roleId").GetGuid());
        Assert.Equal("East", data.GetProperty("roleBusinessUnit").GetString());
    }

    [Fact]
    public async Task Remove_Success_OutputNamesTheBusinessUnitOfTheRoleRemoved()
    {
        var (exit, output) = await Run(RemoveCommand.Create, "Reviewer", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        var data = output.RootElement.GetProperty("data");
        Assert.Equal(ReviewerNorthEast, data.GetProperty("roleId").GetGuid());
        Assert.Equal("North", data.GetProperty("roleBusinessUnit").GetString());
    }

    [Fact]
    public async Task Assign_Success_TextOutputNamesTheBusinessUnitOfTheRoleAssigned()
    {
        var (exit, stderr) = await RunText(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Assigning role 'Auditor' of business unit 'East' to user 'Ann Example'", stderr);
    }

    [Fact]
    public async Task Remove_Success_TextOutputNamesTheBusinessUnitOfTheRoleRemoved()
    {
        var (exit, stderr) = await RunText(RemoveCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("Removing role 'Auditor' of business unit 'East' from user 'Ann Example'", stderr);
    }

    [Fact]
    public async Task DomainNameRefusal_UsersWithTheSameFullNameAndUnit_AreToldApart_AndDisabledIsMarked()
    {
        _dataverse.User(Guid.Parse("c0000000-0000-0000-0000-000000000011"), "twin@contoso.example", "Twin", East, email: "twin1@contoso.example");
        _dataverse.User(Guid.Parse("c0000000-0000-0000-0000-000000000012"), "twin@contoso.example", "Twin", East, email: "twin2@contoso.example", disabled: true);

        var (exit, output) = await Run(AssignCommand.Create, "Auditor", "--user", "twin@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = output.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("1. 'Twin' <twin1@contoso.example> in business unit 'East'; ", message);
        Assert.Contains("2. 'Twin' <twin2@contoso.example> in business unit 'East' (disabled)", message);
        Assert.DoesNotMatch(GuidPattern, message);
        var details = output.RootElement.GetProperty("error").GetProperty("details").GetString()!;
        Assert.Contains("c0000000-0000-0000-0000-000000000012 2. 'Twin'", details);
        _dataverse.AssertNoWrites();
    }

    [Theory]
    [InlineData("role")]
    [InlineData("user")]
    public async Task Assign_PageWithNoProgress_RefusedAndNothingWritten(string which)
    {
        _dataverse.PageSize = 1;
        _dataverse.StallAfterFirstPage = true;

        var (exit, output) = which == "role"
            ? await Run(AssignCommand.Create, "Auditor", "--user", Ann.ToString("D"))
            : await Run(AssignCommand.Create, AuditorInEast.ToString("D"), "--user", "dup@contoso.example");

        Assert.NotEqual(ExitCodes.Success, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal(ErrorCodes.Operation.Dependency, error.GetProperty("code").GetString());
        Assert.Contains("Nothing was changed", error.GetProperty("message").GetString()!);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_NameNotInTheUsersBusinessUnit_NotFoundAndNothingWritten()
    {
        var (exit, output) = await Run(AssignCommand.Create, "Planner", "--user", "ben@contoso.example");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        var message = output.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("business unit 'Contoso', the user's business unit", message);
        Assert.Contains("record ownership across business units is off", message);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_ById_AssignsExactlyThatRole()
    {
        var (exit, _) = await Run(AssignCommand.Create, SalesEast.ToString("D"), "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ann, SalesEast)], _dataverse.Writes);
    }

    [Fact]
    public async Task Assign_NamePlusBusinessUnit_AssignsTheRightOneOfTwo()
    {
        var (exit, _) = await Run(AssignCommand.Create, "Planner", "--user", "ben@contoso.example", "--business-unit", "West");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ben, PlannerWest)], _dataverse.Writes);
    }

    [Fact]
    public async Task Assign_NamePlusBusinessUnitId_AssignsTheRightOneOfTwo()
    {
        var (exit, _) = await Run(AssignCommand.Create, "Planner", "--user", "ben@contoso.example", "--business-unit", East.ToString("D"));

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ben, PlannerEast)], _dataverse.Writes);
    }

    [Fact]
    public async Task Assign_NamePlusBusinessUnit_OutsideTheUsersBusinessUnit_AssignsTheRoleOfThatBusinessUnit()
    {
        var (exit, _) = await Run(AssignCommand.Create, "Salesperson", "--user", "ann@contoso.example", "--business-unit", "Contoso");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ann, SalesContoso)], _dataverse.Writes);
    }

    [Fact]
    public async Task Assign_IdPlusBusinessUnit_RefusedAndNothingWritten()
    {
        var (exit, _) = await Run(AssignCommand.Create, SalesEast.ToString("D"), "--user", "ann@contoso.example", "--business-unit", "East");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Remove_UniqueNameTheUserHolds_RemovesTheHeldRole()
    {
        var (exit, _) = await Run(RemoveCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("disassociate", Ann, AuditorInEast)], _dataverse.Writes);
    }

    [Fact]
    public async Task Remove_NameTheUserDoesNotHold_NotFoundAndNothingWritten()
    {
        var (exit, _) = await Run(RemoveCommand.Create, "Auditor", "--user", "ben@contoso.example");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Remove_ById_RemovesExactlyThatRole()
    {
        var (exit, _) = await Run(RemoveCommand.Create, SalesContosoInEast.ToString("D"), "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("disassociate", Ann, SalesContosoInEast)], _dataverse.Writes);
    }

    #endregion

    #region A business unit name is resolved to one business unit before any role is looked up

    [Fact]
    public async Task Assign_BusinessUnitNameOfTwoUnits_RoleInOnlyOne_RefusedAndNothingWritten()
    {
        var (exit, output) = await Run(AssignCommand.Create, "Clerk", "--user", "ben@contoso.example", "--business-unit", "North");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal("Validation.NameMatchesMultipleRecords", error.GetProperty("code").GetString());
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Remove_BusinessUnitNameOfTwoUnits_UserHoldsTheRoleInOnlyOne_RefusedAndNothingWritten()
    {
        var (exit, output) = await Run(RemoveCommand.Create, "Reviewer", "--user", "ann@contoso.example", "--business-unit", "North");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal("Validation.NameMatchesMultipleRecords",
            output.RootElement.GetProperty("error").GetProperty("code").GetString());
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Show_BusinessUnitNameOfTwoUnits_RoleInOnlyOne_Refused()
    {
        var service = new RoleService(_dataverse.Pool, new InactiveFakeShakedownGuard(), NullLogger<RoleService>.Instance);

        var ex = await Assert.ThrowsAsync<PpdsException>(() => service.ResolveAsync("Clerk", "North"));

        Assert.Equal(ErrorCodes.Validation.NameMatchesMultipleRecords, ex.ErrorCode);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task BusinessUnitRefusal_ListsEachUnitWithItsParent_IdsOnlyInTheDetails()
    {
        var (_, output) = await Run(AssignCommand.Create, "Clerk", "--user", "ben@contoso.example", "--business-unit", "North");

        var error = output.RootElement.GetProperty("error");
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("'North' matches 2 business units", message);
        Assert.Contains("parent business unit 'East'", message);
        Assert.Contains("parent business unit 'West'", message);
        Assert.Contains("Nothing was changed", message);
        Assert.DoesNotMatch(GuidPattern, message);
        var details = error.GetProperty("details").GetString()!;
        Assert.Contains(NorthUnderEast.ToString("D"), details);
        Assert.Contains(NorthUnderWest.ToString("D"), details);
    }

    [Fact]
    public async Task Assign_BusinessUnitNameNotFound_NotFoundAndNothingWritten()
    {
        var (exit, output) = await Run(AssignCommand.Create, "Auditor", "--user", "ben@contoso.example", "--business-unit", "Nowhere");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Contains("Business unit 'Nowhere' not found",
            output.RootElement.GetProperty("error").GetProperty("message").GetString()!);
        _dataverse.AssertNoWrites();
    }

    [Theory]
    [InlineData("b0000000-0000-0000-0000-000000000004", "a0000000-0000-0000-0000-000000000032")]
    [InlineData("b0000000-0000-0000-0000-000000000005", "a0000000-0000-0000-0000-000000000033")]
    public async Task Assign_BusinessUnitIdOfEitherSameNamedUnit_AssignsThatUnitsRole(string businessUnitId, string expectedRoleId)
    {
        var (exit, _) = await Run(AssignCommand.Create, "Reviewer", "--user", "ben@contoso.example", "--business-unit", businessUnitId);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ben, Guid.Parse(expectedRoleId))], _dataverse.Writes);
    }

    [Theory]
    [InlineData("b0000000-0000-0000-0000-000000000004", "a0000000-0000-0000-0000-000000000032")]
    [InlineData("b0000000-0000-0000-0000-000000000005", "a0000000-0000-0000-0000-000000000033")]
    public async Task Remove_BusinessUnitIdOfEitherSameNamedUnit_RemovesThatUnitsRole(string businessUnitId, string expectedRoleId)
    {
        var (exit, _) = await Run(RemoveCommand.Create, "Reviewer", "--user", "cal@contoso.example", "--business-unit", businessUnitId);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("disassociate", Cal, Guid.Parse(expectedRoleId))], _dataverse.Writes);
    }

    [Fact]
    public async Task Remove_NamePlusUniqueBusinessUnitName_RemovesTheHeldRoleOfThatUnit()
    {
        var (exit, _) = await Run(RemoveCommand.Create, "Auditor", "--user", "ann@contoso.example", "--business-unit", "East");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("disassociate", Ann, AuditorInEast)], _dataverse.Writes);
    }

    #endregion

    #region One page is not proof of one match

    [Fact]
    public async Task Assign_RoleMatchesOnTwoPages_RefusedAndNothingWritten()
    {
        _dataverse.PageSize = 1;

        var (exit, output) = await Run(AssignCommand.Create, "Salesperson", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var message = output.RootElement.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("'Salesperson' matches 2 roles", message);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_DomainNameMatchesOnTwoPages_RefusedAndNothingWritten()
    {
        _dataverse.PageSize = 1;

        var (exit, output) = await Run(AssignCommand.Create, "Auditor", "--user", "dup@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("matches 2 users", output.RootElement.GetProperty("error").GetProperty("message").GetString()!);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_BusinessUnitNameMatchesOnTwoPages_RefusedAndNothingWritten()
    {
        _dataverse.PageSize = 1;

        var (exit, output) = await Run(AssignCommand.Create, "Reviewer", "--user", "ben@contoso.example", "--business-unit", "North");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Contains("matches 2 business units", output.RootElement.GetProperty("error").GetProperty("message").GetString()!);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_OneRowPerPage_UniqueNameStillResolves()
    {
        _dataverse.PageSize = 1;

        var (exit, _) = await Run(AssignCommand.Create, "Auditor", "--user", "ben@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ben, AuditorContoso)], _dataverse.Writes);
    }

    #endregion

    #region roles assign: the user's business unit only where the platform requires it

    [Fact]
    public async Task Assign_SettingOff_NameOfARoleCopiedIntoEveryUnit_AssignsTheUsersBusinessUnitsCopy()
    {
        _dataverse.OwnershipAcrossBusinessUnits(false);

        var (exit, _) = await Run(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ann, AuditorInEast)], _dataverse.Writes);
        Assert.Equal(1, _dataverse.QueriesOf("organization"));
    }

    [Fact]
    public async Task Assign_SettingOn_NameOfARoleCopiedIntoEveryUnit_RefusedListingEachUnit_NothingWritten()
    {
        _dataverse.OwnershipAcrossBusinessUnits(true);

        var (exit, output) = await Run(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal("Validation.NameMatchesMultipleRecords", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("'Auditor' matches 3 roles in any business unit", message);
        Assert.Contains("business unit 'Contoso'", message);
        Assert.Contains("business unit 'East'", message);
        Assert.Contains("business unit 'West'", message);
        Assert.Contains("--business-unit", message);
        Assert.DoesNotMatch(GuidPattern, message);
        var details = error.GetProperty("details").GetString()!;
        Assert.Contains(AuditorContoso.ToString("D"), details);
        Assert.Contains(AuditorInEast.ToString("D"), details);
        Assert.Contains(AuditorInWest.ToString("D"), details);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_SettingOn_NameOfRootRolesInTwoUnits_RefusedEvenThoughOneIsInTheUsersUnit()
    {
        _dataverse.OwnershipAcrossBusinessUnits(true);

        var (exit, _) = await Run(AssignCommand.Create, "Planner", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_SettingOn_NameOfOneRoleInAnotherUnit_AssignsIt()
    {
        _dataverse.OwnershipAcrossBusinessUnits(true);

        var (exit, _) = await Run(AssignCommand.Create, "Clerk", "--user", "ben@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ben, ClerkNorthEast)], _dataverse.Writes);
    }

    [Fact]
    public async Task Assign_SettingOn_UnknownName_NotFoundInAnyUnit_NothingWritten()
    {
        _dataverse.OwnershipAcrossBusinessUnits(true);

        var (exit, output) = await Run(AssignCommand.Create, "Nobody", "--user", "ben@contoso.example");

        Assert.Equal(ExitCodes.NotFoundError, exit);
        Assert.Contains("Role 'Nobody' not found in any business unit",
            output.RootElement.GetProperty("error").GetProperty("message").GetString()!);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Assign_SettingOn_NamePlusBusinessUnit_AssignsThatUnitsRole_WithoutReadingTheSetting()
    {
        _dataverse.OwnershipAcrossBusinessUnits(true);

        var (exit, _) = await Run(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example", "--business-unit", "West");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ann, AuditorInWest)], _dataverse.Writes);
        Assert.Equal(0, _dataverse.QueriesOf("organization"));
    }

    [Fact]
    public async Task Assign_ById_DoesNotReadTheSetting()
    {
        _dataverse.NoOrganizationRow();

        var (exit, _) = await Run(AssignCommand.Create, AuditorInWest.ToString("D"), "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ann, AuditorInWest)], _dataverse.Writes);
        Assert.Equal(0, _dataverse.QueriesOf("organization"));
    }

    [Theory]
    [InlineData("<OrgSettings><EnableOwnershipAcrossBusinessUnits>yes</EnableOwnershipAcrossBusinessUnits></OrgSettings>")]
    [InlineData("<OrgSettings><EnableOwnershipAcrossBusinessUnits>true</EnableOwnershipAcrossBusinessUnits><EnableOwnershipAcrossBusinessUnits>false</EnableOwnershipAcrossBusinessUnits></OrgSettings>")]
    [InlineData("<OrgSettings><EnableOwnershipAcrossBusinessUnits>true")]
    [InlineData(null)]
    public async Task Assign_SettingUnreadable_RefusedAndNothingWritten(string? settings)
    {
        if (settings is null)
        {
            _dataverse.NoOrganizationRow();
        }
        else
        {
            _dataverse.OrgDbOrgSettings(settings);
        }

        var (exit, output) = await Run(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.NotEqual(ExitCodes.Success, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal(ErrorCodes.Operation.Dependency, error.GetProperty("code").GetString());
        Assert.Contains("Nothing was changed", error.GetProperty("message").GetString()!);
        _dataverse.AssertNoWrites();
    }

    [Theory]
    [InlineData("")]
    [InlineData("<OrgSettings><IsMRUEnabled>true</IsMRUEnabled></OrgSettings>")]
    public async Task Assign_SettingAbsent_IsThePlatformDefault_TheUsersBusinessUnit(string settings)
    {
        _dataverse.OrgDbOrgSettings(settings);

        var (exit, _) = await Run(AssignCommand.Create, "Auditor", "--user", "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal([("associate", Ann, AuditorInEast)], _dataverse.Writes);
    }

    #endregion

    #region Every command that resolves a role or a user by name, through the command: zero, one, several

    [Fact]
    public async Task ShowCommand_NameOfTwoRootRoles_Refused()
    {
        var (exit, output) = await Run(RolesShowCommand.Create, "Salesperson");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        Assert.Equal("Validation.NameMatchesMultipleRecords",
            output.RootElement.GetProperty("error").GetProperty("code").GetString());
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task ShowCommand_UniqueRootRoleName_ShowsThatRole()
    {
        var (exit, output) = await Run(RolesShowCommand.Create, "Auditor");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(AuditorContoso, output.RootElement.GetProperty("data").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task ShowCommand_UnknownName_NotFound()
    {
        var (exit, _) = await Run(RolesShowCommand.Create, "Nobody");

        Assert.Equal(ExitCodes.NotFoundError, exit);
    }

    [Fact]
    public async Task ShowCommand_NamePlusBusinessUnit_ShowsThatUnitsRole()
    {
        var (exit, output) = await Run(RolesShowCommand.Create, "Salesperson", "--business-unit", "Contoso");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(SalesContoso, output.RootElement.GetProperty("data").GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData("show")]
    [InlineData("roles")]
    public async Task UsersCommands_DomainNameOfTwoUsers_Refused(string command)
    {
        var (exit, output) = await Run(command == "show" ? UsersShowCommand.Create : UsersRolesCommand.Create, "dup@contoso.example");

        Assert.Equal(ExitCodes.InvalidArguments, exit);
        var error = output.RootElement.GetProperty("error");
        Assert.Equal("Validation.NameMatchesMultipleRecords", error.GetProperty("code").GetString());
        var message = error.GetProperty("message").GetString()!;
        Assert.Contains("1. 'Dup One' <no email> in business unit 'East'", message);
        Assert.Contains("2. 'Dup Two' <no email> in business unit 'West'", message);
        Assert.DoesNotMatch(GuidPattern, message);
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task UsersShow_UniqueDomainName_ShowsThatUser()
    {
        var (exit, output) = await Run(UsersShowCommand.Create, "ann@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal(Ann, output.RootElement.GetProperty("data").GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task UsersRoles_UniqueDomainName_ListsThatUsersRoles()
    {
        var (exit, output) = await Run(UsersRolesCommand.Create, "cal@contoso.example");

        Assert.Equal(ExitCodes.Success, exit);
        var ids = output.RootElement.GetProperty("data").EnumerateArray().Select(r => r.GetProperty("id").GetGuid()).ToHashSet();
        Assert.Equal([ReviewerNorthEast, ReviewerNorthWest], ids);
    }

    [Theory]
    [InlineData("show")]
    [InlineData("roles")]
    public async Task UsersCommands_UnknownDomainName_NotFound(string command)
    {
        var (exit, _) = await Run(command == "show" ? UsersShowCommand.Create : UsersRolesCommand.Create, "nobody@contoso.example");

        Assert.Equal(ExitCodes.NotFoundError, exit);
    }

    #endregion

    #region roles show: the same lookup, read only

    [Fact]
    public async Task Show_NameOfTwoRootRoles_Refused()
    {
        var service = new RoleService(_dataverse.Pool, new InactiveFakeShakedownGuard(), NullLogger<RoleService>.Instance);

        var act = () => service.ResolveAsync("Salesperson");

        var ex = (await Assert.ThrowsAsync<PpdsException>(act));
        Assert.Equal(ErrorCodes.Validation.NameMatchesMultipleRecords, ex.ErrorCode);
        Assert.Contains("among root roles", ex.UserMessage);
        Assert.Contains("business unit 'Contoso'", ex.UserMessage);
        Assert.Contains("business unit 'East'", ex.UserMessage);
        Assert.DoesNotMatch(GuidPattern, ex.UserMessage);
        Assert.Equal(ExitCodes.InvalidArguments, ExceptionMapper.ToExitCode(ex));
        _dataverse.AssertNoWrites();
    }

    [Fact]
    public async Task Show_NamePlusBusinessUnit_ResolvesThatBusinessUnitsRole()
    {
        var service = new RoleService(_dataverse.Pool, new InactiveFakeShakedownGuard(), NullLogger<RoleService>.Instance);

        var role = await service.ResolveAsync("Salesperson", "Contoso");

        Assert.Equal(SalesContoso, role!.Id);
        Assert.Equal("Contoso", role.BusinessUnitName);
    }

    [Fact]
    public async Task Show_UniqueRootRoleName_Resolves()
    {
        var service = new RoleService(_dataverse.Pool, new InactiveFakeShakedownGuard(), NullLogger<RoleService>.Instance);

        var role = await service.ResolveAsync("Auditor");

        Assert.Equal(AuditorContoso, role!.Id);
    }

    [Fact]
    public void Mapper_PutsTheMatchesIntoTheDetails_AfterTheCommandContext()
    {
        var ex = new PpdsException(
            ErrorCodes.Validation.NameMatchesMultipleRecords,
            "The role name 'X' matches 2 roles.",
            new Dictionary<string, object> { [ExceptionMapper.MatchesContextKey] = "id1 'X'; id2 'X'" });

        var error = ExceptionMapper.Map(ex, context: "assigning role 'X' to user 'u'");

        Assert.Equal(ErrorCodes.Validation.NameMatchesMultipleRecords, error.Code);
        Assert.Equal("The role name 'X' matches 2 roles.", error.Message);
        Assert.Equal("assigning role 'X' to user 'u'\nMatches: id1 'X'; id2 'X'", error.Details);
    }

    #endregion

    private async Task<(int Exit, JsonDocument Output)> Run(
        Func<Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>?, System.CommandLine.Command> create,
        params string[] args)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var parsed = create(Provider).Parse([.. args, "--output-format", "json"]);
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync();
            return (exit, JsonDocument.Parse(stdout.ToString()));
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private async Task<(int Exit, string Stderr)> RunText(
        Func<Func<string?, string?, GlobalOptionValues, CancellationToken, Task<ServiceProvider>>?, System.CommandLine.Command> create,
        params string[] args)
    {
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var parsed = create(Provider).Parse(args);
            Assert.Empty(parsed.Errors);
            var exit = await parsed.InvokeAsync();
            return (exit, stderr.ToString());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
    }

    private Task<ServiceProvider> Provider(string? profile, string? environment, GlobalOptionValues options, CancellationToken ct)
    {
        var pool = _dataverse.Pool;
        return Task.FromResult(new ServiceCollection().AddEnvironmentConfirmation()
            .AddSingleton<IRoleService>(new RoleService(pool, new InactiveFakeShakedownGuard(), NullLogger<RoleService>.Instance))
            .AddSingleton<IUserService>(new UserService(pool, NullLogger<UserService>.Instance))
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile(), EnvironmentUrl = "https://contoso.example" })
            .BuildServiceProvider());
    }

    /// <summary>
    /// An in-memory Dataverse for the role, systemuser, businessunit and systemuserroles tables. It answers
    /// <see cref="QueryExpression"/> by evaluating its conditions and inner links, and records every
    /// associate and disassociate. Any other client call fails the test.
    /// </summary>
    private sealed class FakeDataverse
    {
        private readonly Dictionary<string, List<Entity>> _tables = new(StringComparer.Ordinal)
        {
            ["role"] = [],
            ["systemuser"] = [],
            ["businessunit"] = [],
            ["systemuserroles"] = [],
            // One organization row with no orgdborgsettings: record ownership across business units is off.
            ["organization"] = [new Entity("organization", Guid.Parse("d0000000-0000-0000-0000-000000000001"))]
        };

        /// <summary>Sets the organization's <c>orgdborgsettings</c> XML (null clears it).</summary>
        public void OrgDbOrgSettings(string? settings) =>
            _tables["organization"][0]["orgdborgsettings"] = settings;

        /// <summary>Turns record ownership across business units on or off, as the platform's setting stores it.</summary>
        public void OwnershipAcrossBusinessUnits(bool enabled) => OrgDbOrgSettings(
            $"<OrgSettings><IsMRUEnabled>true</IsMRUEnabled><EnableOwnershipAcrossBusinessUnits>{(enabled ? "true" : "false")}</EnableOwnershipAcrossBusinessUnits></OrgSettings>");

        /// <summary>Removes the organization row, so the setting cannot be read at all.</summary>
        public void NoOrganizationRow() => _tables["organization"].Clear();

        /// <summary>The orders of each query that looks a record of <paramref name="table"/> up by <paramref name="nameColumn"/>.</summary>
        public List<string[]> OrdersOfLookups(string table, string nameColumn) => _client.Invocations
            .Where(i => i.Method.Name == nameof(IPooledClient.RetrieveMultipleAsync))
            .Select(i => i.Arguments[0]).OfType<QueryExpression>()
            .Where(q => q.EntityName == table && q.Criteria.Conditions.Any(c => c.AttributeName == nameColumn))
            .Select(q => q.Orders.Select(o => o.AttributeName).ToArray())
            .ToList();

        /// <summary>The number of queries sent for <paramref name="table"/>.</summary>
        public int QueriesOf(string table) => _client.Invocations
            .Where(i => i.Method.Name == nameof(IPooledClient.RetrieveMultipleAsync))
            .Count(i => i.Arguments[0] is QueryExpression q && q.EntityName == table);

        private readonly Dictionary<Guid, string> _businessUnitNames = [];
        private readonly Mock<IPooledClient> _client = new(MockBehavior.Strict);
        private readonly Mock<IDataverseConnectionPool> _pool = new(MockBehavior.Strict);

        public List<(string Kind, Guid UserId, Guid RoleId)> Writes { get; } = [];

        public IDataverseConnectionPool Pool => _pool.Object;

        public FakeDataverse()
        {
            _pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(_client.Object);
            _client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            _client.Setup(c => c.Dispose());
            _client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .Returns<QueryBase, CancellationToken>((q, _) => Task.FromResult(Evaluate((QueryExpression)q)));
            _client.Setup(c => c.RetrieveAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<ColumnSet>(), It.IsAny<CancellationToken>()))
                .Returns<string, Guid, ColumnSet, CancellationToken>((table, id, _, _) =>
                {
                    var row = _tables[table].FirstOrDefault(e => e.Id == id)
                        ?? throw new System.ServiceModel.FaultException<OrganizationServiceFault>(
                            new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040217) }, $"Entity '{table}' With Id = {id} Does Not Exist");
                    return Task.FromResult(row);
                });
            _client.Setup(c => c.AssociateAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Relationship>(),
                    It.IsAny<EntityReferenceCollection>(), It.IsAny<CancellationToken>()))
                .Returns<string, Guid, Relationship, EntityReferenceCollection, CancellationToken>((_, userId, _, refs, _) =>
                {
                    Writes.AddRange(refs.Select(r => ("associate", userId, r.Id)));
                    return Task.CompletedTask;
                });
            _client.Setup(c => c.DisassociateAsync(It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<Relationship>(),
                    It.IsAny<EntityReferenceCollection>(), It.IsAny<CancellationToken>()))
                .Returns<string, Guid, Relationship, EntityReferenceCollection, CancellationToken>((_, userId, _, refs, _) =>
                {
                    Writes.AddRange(refs.Select(r => ("disassociate", userId, r.Id)));
                    return Task.CompletedTask;
                });
        }

        /// <summary>No associate, disassociate or any other request but reads reached the client.</summary>
        public void AssertNoWrites()
        {
            Assert.Empty(Writes);
            var calls = _client.Invocations.Select(i => i.Method.Name).Distinct().ToList();
            Assert.All(calls, name => Assert.Contains(name, new[]
            {
                nameof(IPooledClient.RetrieveMultipleAsync), nameof(IPooledClient.RetrieveAsync),
                nameof(IPooledClient.DisposeAsync), nameof(IPooledClient.Dispose)
            }));
        }

        /// <summary>
        /// When set, every query is answered this many rows per page, whatever page size it asks for, with
        /// <c>MoreRecords</c> and a paging cookie while rows remain: a caller that reads one page sees one row.
        /// </summary>
        public int? PageSize { get; set; }

        public void BusinessUnit(Guid id, string name, Guid? parent)
        {
            _businessUnitNames[id] = name;
            var unit = new Entity("businessunit", id) { ["businessunitid"] = id, ["name"] = name };
            if (parent is { } parentId)
            {
                unit["parentbusinessunitid"] = BusinessUnitReference(parentId);
            }

            _tables["businessunit"].Add(unit);
        }

        public void Role(Guid id, string name, Guid businessUnitId, Guid? parent)
        {
            var role = new Entity("role", id)
            {
                ["roleid"] = id,
                ["name"] = name,
                ["businessunitid"] = BusinessUnitReference(businessUnitId),
                ["parentrootroleid"] = new EntityReference("role", parent ?? id) { Name = name }
            };
            if (parent is { } parentId)
            {
                role["parentroleid"] = new EntityReference("role", parentId) { Name = name };
            }

            _tables["role"].Add(role);
        }

        public void User(Guid id, string domainName, string fullName, Guid businessUnitId, string? email = null, bool disabled = false) =>
            _tables["systemuser"].Add(new Entity("systemuser", id)
            {
                ["systemuserid"] = id,
                ["domainname"] = domainName,
                ["fullname"] = fullName,
                ["businessunitid"] = BusinessUnitReference(businessUnitId),
                ["internalemailaddress"] = email,
                ["isdisabled"] = disabled
            });

        /// <summary>
        /// When set, every page after the first is empty but still says more records follow, as a stalled server would.
        /// </summary>
        public bool StallAfterFirstPage { get; set; }

        public void Holds(Guid userId, Guid roleId) =>
            _tables["systemuserroles"].Add(new Entity("systemuserroles", Guid.NewGuid())
            {
                ["systemuserid"] = userId,
                ["roleid"] = roleId
            });

        private EntityReference BusinessUnitReference(Guid id) =>
            new("businessunit", id) { Name = _businessUnitNames[id] };

        private EntityCollection Evaluate(QueryExpression query)
        {
            var rows = _tables[query.EntityName]
                .Where(row => Matches(row, query.Criteria))
                .Where(row => query.LinkEntities.All(link => LinkMatches(row, link)));
            if (query.TopCount is { } top)
            {
                rows = rows.Take(top);
            }

            var all = rows.ToList();
            var asked = query.PageInfo is { Count: > 0 } info ? info.Count : all.Count;
            var size = Math.Max(1, PageSize ?? asked);
            var page = query.PageInfo is { PageNumber: > 1 } paging ? paging.PageNumber : 1;
            var slice = all.Skip((page - 1) * size).Take(size).ToList();
            var more = all.Count > page * size;
            if (StallAfterFirstPage && page > 1)
            {
                return new EntityCollection([]) { EntityName = query.EntityName, MoreRecords = true, PagingCookie = $"<cookie page=\"{page}\" />" };
            }
            return new EntityCollection(slice)
            {
                EntityName = query.EntityName,
                MoreRecords = more,
                PagingCookie = more ? $"<cookie page=\"{page}\" />" : null
            };
        }

        private bool LinkMatches(Entity row, LinkEntity link)
        {
            Assert.Equal(JoinOperator.Inner, link.JoinOperator);
            var key = Value(row, link.LinkFromAttributeName);
            return _tables[link.LinkToEntityName].Any(other =>
                Same(Value(other, link.LinkToAttributeName), key) &&
                Matches(other, link.LinkCriteria) &&
                link.LinkEntities.All(nested => LinkMatches(other, nested)));
        }

        private static bool Matches(Entity row, FilterExpression filter)
        {
            var results = filter.Conditions.Select(c => Matches(row, c))
                .Concat(filter.Filters.Select(f => Matches(row, f)))
                .ToList();
            return filter.FilterOperator == LogicalOperator.And ? results.All(r => r) : results.Count == 0 || results.Any(r => r);
        }

        private static bool Matches(Entity row, ConditionExpression condition)
        {
            var value = Value(row, condition.AttributeName);
            return condition.Operator switch
            {
                ConditionOperator.Equal => Same(value, condition.Values.Single()),
                ConditionOperator.Null => value is null,
                ConditionOperator.NotNull => value is not null,
                _ => throw new NotSupportedException($"The fake does not evaluate {condition.Operator}.")
            };
        }

        private static object? Value(Entity row, string attribute) =>
            row.Attributes.TryGetValue(attribute, out var value) ? value : null;

        private static bool Same(object? stored, object? given)
        {
            if (stored is null || given is null)
            {
                return false;
            }

            static object Key(object v) => v switch
            {
                EntityReference r => r.Id,
                string s => s.ToUpperInvariant(),
                _ => v
            };

            return Key(stored).Equals(Key(given));
        }
    }
}
