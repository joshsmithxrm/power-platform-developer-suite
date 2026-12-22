using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Moq;
using PPDS.Auth.Profiles;
using PPDS.Cli.Commands.Metadata;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Safety;
using PPDS.Cli.Services.Metadata.Authoring;
using PPDS.Cli.Tests.TestHelpers;
using PPDS.Dataverse.Metadata.Authoring;
using PPDS.Dataverse.Pooling;
using Xunit;

namespace PPDS.Cli.Tests.Services.Metadata.Authoring;

/// <summary>
/// #1919, review round 2: required-level and format text that names nothing PPDS knows is refused before anything is
/// read; it is never read as a default (a typo used to send a required level of None, making a required column
/// optional, or a default format).
/// </summary>
[Trait("Category", "Unit")]
[Trait("Issue", "1919")]
[Collection(nameof(ConsoleCaptureCollection))]
public sealed class ColumnRequiredLevelAndFormatTextTests
{
    public static TheoryData<string, bool> RequiredLevelTextThatNamesNoLevel()
    {
        var data = new TheoryData<string, bool>();
        foreach (var text in new[] { "Requird", "Mandatory", "", "   ", "2", "Required,None", "Application Required", "required." })
            foreach (var dryRun in new[] { false, true })
                data.Add(text, dryRun);
        return data;
    }

    [Theory]
    [MemberData(nameof(RequiredLevelTextThatNamesNoLevel))]
    public async Task Update_RequiredLevelTextThatNamesNoLevel_IsRefusedBeforeAnyRead(string text, bool dryRun)
    {
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.ApplicationRequired));

        var ex = await Assert.ThrowsAsync<MetadataValidationException>(() => env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = text, dryRun)));

        Assert.Equal(MetadataErrorCodes.InvalidConstraint, ex.ErrorCode);
        Assert.Equal("RequiredLevel", ex.Field);
        Assert.Contains("None, Recommended, Required, ApplicationRequired or SystemRequired", ex.Message);
        Assert.Contains("Nothing was changed", ex.Message);
        Assert.Empty(env.Requests);
    }

    [Theory]
    [InlineData("Required", AttributeRequiredLevel.ApplicationRequired)]
    [InlineData(" required ", AttributeRequiredLevel.ApplicationRequired)]
    [InlineData("ApplicationRequired", AttributeRequiredLevel.ApplicationRequired)]
    [InlineData("RECOMMENDED", AttributeRequiredLevel.Recommended)]
    [InlineData("none", AttributeRequiredLevel.None)]
    [InlineData("SystemRequired", AttributeRequiredLevel.SystemRequired)]
    public async Task Update_RequiredLevelName_IsSent(string text, AttributeRequiredLevel expected)
    {
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.Recommended), StringColumn(expected));

        await env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = text));

        Assert.Equal(expected, env.SingleUpdate().RequiredLevel!.Value);
        // The first read, and a read-back when the level changes.
        Assert.Equal(expected == AttributeRequiredLevel.Recommended ? 1 : 2, env.Requests.OfType<RetrieveAttributeRequest>().Count());
        Assert.All(env.Requests.OfType<RetrieveAttributeRequest>(), r => Assert.True(r.RetrieveAsIfPublished));
    }

    [Theory]
    [InlineData(null, AttributeRequiredLevel.Recommended)]
    [InlineData("Required", AttributeRequiredLevel.ApplicationRequired)]
    [InlineData("Recommended", AttributeRequiredLevel.SystemRequired)]
    public async Task Update_FileWithNonNoneLevel_RefusesBeforeWrite(string? requested, AttributeRequiredLevel current)
    {
        var env = new FakeColumnEnvironment(FileColumn(current));
        var ex = await Assert.ThrowsAsync<MetadataValidationException>(() => env.Service.UpdateColumnAsync(Update(r =>
        {
            r.Description = "Revised";
            r.RequiredLevel = requested;
            r.Publish = true;
        })));

        Assert.Equal(MetadataErrorCodes.InvalidConstraint, ex.ErrorCode);
        Assert.Equal("RequiredLevel", ex.Field);
        Assert.Contains(current.ToString(), ex.Message);
        Assert.Contains("Nothing was changed", ex.Message);
        Assert.Contains("Give the required level None", ex.Message);
        Assert.IsType<RetrieveAttributeRequest>(Assert.Single(env.Requests));
    }

    [Fact]
    public async Task Update_FileWhoseUnpublishedLevelIsNotNone_RefusesBeforeWrite()
    {
        // Published None, unpublished Required: Dataverse would reset the unpublished level.
        var env = new FakeColumnEnvironment(FileColumn(AttributeRequiredLevel.ApplicationRequired), FileColumn(AttributeRequiredLevel.None),
            published: FileColumn(AttributeRequiredLevel.None));

        var ex = await Assert.ThrowsAsync<MetadataValidationException>(() => env.Service.UpdateColumnAsync(Update(r => r.Description = "Revised")));

        Assert.Contains("The current level is ApplicationRequired", ex.Message);
        Assert.IsType<RetrieveAttributeRequest>(Assert.Single(env.Requests));
    }

    [Theory]
    [InlineData("Required", AttributeRequiredLevel.ApplicationRequired, AttributeRequiredLevel.None)]
    [InlineData("None", AttributeRequiredLevel.None, AttributeRequiredLevel.ApplicationRequired)]
    public async Task Update_IgnoredLevelThatEqualsThePublishedOne_IsNotConfirmed(string requested, AttributeRequiredLevel published, AttributeRequiredLevel unpublished)
    {
        var env = new FakeColumnEnvironment(StringColumn(unpublished), StringColumn(unpublished), published: StringColumn(published));

        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = requested)));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.Contains($"Dataverse has {unpublished}", ex.UserMessage);
        Assert.Single(env.Requests.OfType<UpdateAttributeRequest>());
    }

    [Fact]
    public async Task Update_FileWithExplicitNone_ConfirmsReset()
    {
        var env = new FakeColumnEnvironment(FileColumn(AttributeRequiredLevel.ApplicationRequired), FileColumn(AttributeRequiredLevel.None));
        await env.Service.UpdateColumnAsync(Update(r => r.RequiredLevel = " nOnE "));

        Assert.Equal(AttributeRequiredLevel.None, env.SingleUpdate().RequiredLevel!.Value);
        Assert.True(Assert.IsType<RetrieveAttributeRequest>(env.Requests.Last()).RetrieveAsIfPublished);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Revised")]
    public async Task Update_IgnoredLevel_ReportsStoredLevelBeforePublish(string? description)
    {
        var stored = StringColumn(AttributeRequiredLevel.Recommended);
        if (description != null) stored.Description = new Label(description, 1033);
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.Recommended), stored);
        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r =>
        {
            r.RequiredLevel = "Required";
            r.Description = description;
            r.Publish = true;
        })));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.Contains("ApplicationRequired", ex.UserMessage);
        Assert.Contains("Dataverse has Recommended", ex.UserMessage);
        Assert.Contains("other supplied settings were sent", ex.UserMessage);
        Assert.Contains("Nothing was published", ex.UserMessage);
        Assert.Collection(env.Requests,
            read => Assert.IsType<RetrieveAttributeRequest>(read),
            write => Assert.Equal(AttributeRequiredLevel.ApplicationRequired, Assert.IsType<UpdateAttributeRequest>(write).Attribute.RequiredLevel!.Value),
            confirmation => Assert.True(Assert.IsType<RetrieveAttributeRequest>(confirmation).RetrieveAsIfPublished));
    }

    private static AttributeMetadata FileColumn(AttributeRequiredLevel level) => new FileAttributeMetadata
    {
        LogicalName = "new_thing",
        SchemaName = "new_Thing",
        RequiredLevel = new AttributeRequiredLevelManagedProperty(level)
    };

    [Fact]
    public async Task Update_LevelReadBackReturnsNoMetadata_ReportsUnconfirmedWriteBeforePublish()
    {
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.None));
        var ex = await Assert.ThrowsAsync<PpdsException>(() => env.Service.UpdateColumnAsync(Update(r =>
        {
            r.RequiredLevel = "Required";
            r.Publish = true;
        })));

        Assert.Equal(MetadataErrorCodes.WriteNotConfirmed, ex.ErrorCode);
        Assert.Contains("required level could not be confirmed", ex.UserMessage);
        Assert.Contains("Publication (--publish) was not attempted", ex.UserMessage);
        Assert.NotNull(ex.InnerException);
        Assert.Single(env.Requests.OfType<UpdateAttributeRequest>());
        Assert.True(Assert.IsType<RetrieveAttributeRequest>(env.Requests.Last()).RetrieveAsIfPublished);
        Assert.DoesNotContain(env.Requests, r => r.RequestName == "PublishXml");
    }

    [Theory]
    [InlineData("Emial")]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("0")]
    [InlineData("Email,Url")]
    public async Task Update_FormatTextThatNamesNoFormat_IsRefusedBeforeAnyRead(string text)
    {
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.None));

        var ex = await Assert.ThrowsAsync<MetadataValidationException>(() => env.Service.UpdateColumnAsync(Update(r => r.Format = text)));

        Assert.Equal("Format", ex.Field);
        Assert.Contains("Nothing was changed", ex.Message);
        Assert.Empty(env.Requests);
    }

    public static TheoryData<string, string> FormatOfAnotherColumnType() => new()
    {
        { "String", "Duration" }, { "String", "DateOnly" }, { "Integer", "Email" }, { "Integer", "DateAndTime" },
        { "DateTime", "Json" }, { "DateTime", "None" },
    };

    [Theory]
    [MemberData(nameof(FormatOfAnotherColumnType))]
    public async Task Update_FormatTheColumnTypeDoesNotTake_IsRefusedBeforeTheWrite(string type, string text)
    {
        var env = new FakeColumnEnvironment(Column(type));

        var ex = await Assert.ThrowsAsync<MetadataValidationException>(() => env.Service.UpdateColumnAsync(Update(r => r.Format = text)));

        Assert.Equal("Format", ex.Field);
        Assert.Contains($"a {type} column takes", ex.Message);
        Assert.IsType<RetrieveAttributeRequest>(Assert.Single(env.Requests));
    }

    [Theory]
    [InlineData("String", "email", "Email")]
    [InlineData("String", " Phonetic ", "PhoneticGuide")]
    [InlineData("String", "TEXT", "Text")]
    [InlineData("Integer", " TimeZone ", "TimeZone")]
    [InlineData("Integer", "none", "None")]
    [InlineData("DateTime", "dateonly", "DateOnly")]
    [InlineData("DateTime", "DateAndTime", "DateAndTime")]
    public async Task Update_FormatName_IsSent(string type, string text, string expected)
    {
        var env = new FakeColumnEnvironment(Column(type));

        await env.Service.UpdateColumnAsync(Update(r => r.Format = text));

        var sent = env.SingleUpdate();
        var actual = sent switch
        {
            StringAttributeMetadata s => s.FormatName!.Value,
            IntegerAttributeMetadata i => i.Format.ToString(),
            DateTimeAttributeMetadata d => d.Format.ToString(),
            _ => throw new InvalidOperationException()
        };
        Assert.Equal(expected, actual);
    }

    public static TheoryData<SchemaColumnType, string?, string?> CreateTextThatNamesNothing() => new()
    {
        { SchemaColumnType.String, "Requird", null },
        { SchemaColumnType.Integer, "2", null },
        { SchemaColumnType.String, null, "Emial" },
        { SchemaColumnType.String, null, "Duration" },
        { SchemaColumnType.Integer, null, "Durration" },
        { SchemaColumnType.Integer, null, "Email" },
        { SchemaColumnType.DateTime, null, "DateOnyl" },
        { SchemaColumnType.DateTime, null, "Json" },
    };

    [Theory]
    [MemberData(nameof(CreateTextThatNamesNothing))]
    public async Task Create_TextThatNamesNothing_IsRefusedBeforeAnyRead(SchemaColumnType type, string? requiredLevel, string? format)
    {
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.None));

        var ex = await Assert.ThrowsAsync<MetadataValidationException>(() => env.Service.CreateColumnAsync(new CreateColumnRequest
        {
            SolutionUniqueName = "SyntheticSolution",
            EntityLogicalName = "new_table",
            SchemaName = "new_Thing",
            DisplayName = "Thing",
            ColumnType = type,
            RequiredLevel = requiredLevel,
            Format = format
        }));

        Assert.Equal(requiredLevel != null ? "RequiredLevel" : "Format", ex.Field);
        Assert.Contains("Nothing was changed", ex.Message);
        Assert.Empty(env.Requests);
    }

    // ---- Through the surfaces that pass the text: the attribute command, its column alias ----

    [Theory]
    [InlineData("attribute")]
    [InlineData("column")]
    public async Task Cli_UpdateWithARequiredLevelTypo_ExitsValidationError_AndReadsNothing(string group)
    {
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.ApplicationRequired));

        var (exit, stdout) = await RunCliAsync(env,
            [group, "update", "--solution", "SyntheticSolution", "--entity", "new_table", "--column", "new_thing", "--required-level", "Requird", "--output-format", "json"]);

        Assert.Equal(ExitCodes.ValidationError, exit);
        Assert.Contains("None, Recommended, Required, ApplicationRequired or SystemRequired", stdout);
        Assert.DoesNotContain("Requird", stdout);
        Assert.Empty(env.Requests);
    }

    [Theory]
    [InlineData("attribute", "--format", "Emial")]
    [InlineData("column", "--format", "Emial")]
    [InlineData("attribute", "--required-level", "Mandatory")]
    public async Task Cli_CreateWithATypo_ExitsValidationError_AndReadsNothing(string group, string option, string text)
    {
        var env = new FakeColumnEnvironment(StringColumn(AttributeRequiredLevel.None));

        var (exit, _) = await RunCliAsync(env,
            [group, "create", "--solution", "SyntheticSolution", "--entity", "new_table", "--name", "new_Thing", "--display-name", "Thing", "--type", "String", option, text, "--output-format", "json"]);

        Assert.Equal(ExitCodes.ValidationError, exit);
        Assert.Empty(env.Requests);
    }

    // ---- Helpers ----

    private static UpdateColumnRequest Update(Action<UpdateColumnRequest> set, bool dryRun = false)
    {
        var request = new UpdateColumnRequest
        {
            SolutionUniqueName = "SyntheticSolution",
            EntityLogicalName = "new_table",
            ColumnLogicalName = "new_thing",
            DryRun = dryRun
        };
        set(request);
        return request;
    }

    private static AttributeMetadata StringColumn(AttributeRequiredLevel level) => new StringAttributeMetadata
    {
        LogicalName = "new_thing",
        SchemaName = "new_Thing",
        MaxLength = 100,
        RequiredLevel = new AttributeRequiredLevelManagedProperty(level)
    };

    private static AttributeMetadata Column(string type) => type switch
    {
        "String" => StringColumn(AttributeRequiredLevel.None),
        "Integer" => new IntegerAttributeMetadata { LogicalName = "new_thing", SchemaName = "new_Thing" },
        "DateTime" => new DateTimeAttributeMetadata { LogicalName = "new_thing", SchemaName = "new_Thing" },
        _ => throw new ArgumentOutOfRangeException(nameof(type))
    };

    private static async Task<(int Exit, string Stdout)> RunCliAsync(FakeColumnEnvironment env, string[] args)
    {
        Task<ServiceProvider> Provider(CancellationToken _) => Task.FromResult(new ServiceCollection()
            .AddSingleton<IMetadataAuthoringService>(env.Service)
            .AddSingleton(new ResolvedConnectionInfo { Profile = new AuthProfile { Name = "synthetic-only" }, EnvironmentUrl = "https://fixture.example.test" })
            .BuildServiceProvider());

        using var stdout = new StringWriter(); using var stderr = new StringWriter();
        var oldOut = Console.Out; var oldError = Console.Error;
        try
        {
            Console.SetOut(stdout); Console.SetError(stderr);
            var exit = await MetadataCommandGroup.Create(Provider).Parse(args).InvokeAsync();
            return (exit, stdout.ToString());
        }
        finally { Console.SetOut(oldOut); Console.SetError(oldError); }
    }

    /// <summary>
    /// A recording fake of the pooled client: answers the column read, records every request. <c>published</c> is the
    /// published definition when it differs from the unpublished one, <c>stored</c>.
    /// </summary>
    private sealed class FakeColumnEnvironment
    {
        internal List<OrganizationRequest> Requests { get; } = [];
        internal DataverseMetadataAuthoringService Service { get; }

        internal FakeColumnEnvironment(AttributeMetadata stored, AttributeMetadata? afterUpdate = null, AttributeMetadata? published = null)
        {
            var client = new Mock<IPooledClient>(MockBehavior.Loose);
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .Returns<OrganizationRequest, CancellationToken>((request, _) =>
                {
                    Requests.Add(request);
                    if (request is RetrieveAttributeRequest read)
                    {
                        var response = new RetrieveAttributeResponse();
                        response.Results["AttributeMetadata"] = !read.RetrieveAsIfPublished ? published ?? stored
                            : Requests.Any(r => r is UpdateAttributeRequest) ? afterUpdate : stored;
                        return Task.FromResult<OrganizationResponse>(response);
                    }
                    return Task.FromResult(new OrganizationResponse());
                });
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<Microsoft.Xrm.Sdk.Query.QueryBase>(), It.IsAny<CancellationToken>()))
                .Returns<Microsoft.Xrm.Sdk.Query.QueryBase, CancellationToken>((query, _) =>
                {
                    Requests.Add(new OrganizationRequest("RetrieveMultiple"));
                    return Task.FromResult(new EntityCollection());
                });
            var pool = new Mock<IDataverseConnectionPool>(MockBehavior.Strict);
            pool.Setup(p => p.GetClientAsync(null, null, It.IsAny<CancellationToken>())).ReturnsAsync(client.Object);
            var guard = new Mock<IShakedownGuard>(MockBehavior.Strict);
            guard.Setup(g => g.EnsureCanMutate(It.IsAny<string>()));
            Service = new DataverseMetadataAuthoringService(pool.Object, new SchemaValidator(), guard.Object,
                baseLanguage: new FixedOrganizationBaseLanguage(1033));
        }

        internal AttributeMetadata SingleUpdate()
            => Assert.Single(Requests.OfType<UpdateAttributeRequest>()).Attribute;
    }
}
