using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Generated;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.UserMapping;
using Xunit;

namespace PPDS.Migration.Tests.UserMapping;

[Trait("Category", "Unit")]
public class UserMappingGeneratorTests
{
    [Fact]
    public async Task GenerateAsync_FetchesAllPages_WhenMoreRecordsTrue()
    {
        // F2: QueryUsersAsync must thread PageInfo through and loop until
        // MoreRecords == false. Prior behavior silently truncated directories >5000.
        var sourcePool = CreatePoolReturningPages(new[]
        {
            CreateUserPage(pageSize: 2, moreRecords: true),
            CreateUserPage(pageSize: 2, moreRecords: true),
            CreateUserPage(pageSize: 1, moreRecords: false)
        });

        // Target env has no users — we only care that source paging walked all pages.
        var targetPool = CreatePoolReturningPages(new[]
        {
            CreateUserPage(pageSize: 0, moreRecords: false)
        });

        var sut = new UserMappingGenerator();

        var result = await sut.GenerateAsync(sourcePool.Object, targetPool.Object);

        // Three pages: 2 + 2 + 1 = 5 users total.
        result.SourceUserCount.Should().Be(5,
            "F2: all pages must be retrieved; caller previously truncated at the first page");
    }

    [Fact]
    public async Task GenerateAsync_StopsPaging_WhenMoreRecordsFalse()
    {
        var sourcePool = CreatePoolReturningPages(new[]
        {
            CreateUserPage(pageSize: 3, moreRecords: false)
        });
        var targetPool = CreatePoolReturningPages(new[]
        {
            CreateUserPage(pageSize: 0, moreRecords: false)
        });

        var sut = new UserMappingGenerator();

        var result = await sut.GenerateAsync(sourcePool.Object, targetPool.Object);

        result.SourceUserCount.Should().Be(3);
    }

    [Fact]
    public async Task GenerateAsync_PassesPagingCookieToSubsequentRequests()
    {
        // Paging cookies must round-trip across calls so Dataverse can continue the scan.
        var queries = new List<QueryExpression>();

        var sourcePool = new Mock<IDataverseConnectionPool>();
        var client = new Mock<IPooledClient>();

        var callIndex = 0;
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
            .ReturnsAsync((QueryBase q) =>
            {
                var qe = (QueryExpression)q;
                queries.Add(qe);
                callIndex++;

                if (callIndex == 1)
                {
                    return new EntityCollection(new List<Entity>
                    {
                        NewUser(Guid.NewGuid(), "a@example.com")
                    })
                    {
                        MoreRecords = true,
                        PagingCookie = "<cookie page='1'/>"
                    };
                }

                return new EntityCollection(new List<Entity>
                {
                    NewUser(Guid.NewGuid(), "b@example.com")
                })
                { MoreRecords = false };
            });
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        sourcePool.Setup(p => p.GetClientAsync(
                It.IsAny<DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        var targetPool = CreatePoolReturningPages(new[]
        {
            CreateUserPage(pageSize: 0, moreRecords: false)
        });

        var sut = new UserMappingGenerator();

        var result = await sut.GenerateAsync(sourcePool.Object, targetPool.Object);

        result.SourceUserCount.Should().Be(2);
        queries.Should().HaveCount(2);
        queries[0].PageInfo.PagingCookie.Should().BeNullOrEmpty();
        queries[1].PageInfo.PagingCookie.Should().Be("<cookie page='1'/>",
            "F2: the cookie from page N-1 must be forwarded to page N");
        queries[1].PageInfo.PageNumber.Should().Be(2);
    }

    [Fact]
    public async Task GenerateAsync_TwoTargetUsersWithSameDomainName_LeavesSourceUserUnmappedAndReportsBoth()
    {
        // #2019: the generator kept an arbitrary one of the two (g.First() over an unordered query).
        var source = NewUser(Guid.NewGuid(), "jdoe@contoso.com", fullName: "Jane Doe");
        var other = NewUser(Guid.NewGuid(), "asmith@contoso.com", fullName: "Al Smith");
        var targetSales = NewUser(Guid.NewGuid(), "JDoe@contoso.com", fullName: "Jane Doe", businessUnit: "Sales");
        var targetService = NewUser(Guid.NewGuid(), "jdoe@contoso.com", fullName: "Jane Doe", businessUnit: "Service");
        var targetOther = NewUser(Guid.NewGuid(), "asmith@contoso.com", fullName: "Al Smith", businessUnit: "Sales");

        var result = await new UserMappingGenerator().GenerateAsync(
            SinglePage(source, other).Object,
            SinglePage(targetService, targetSales, targetOther).Object);

        result.Mappings.Should().ContainSingle()
            .Which.Target.SystemUserId.Should().Be(targetOther.Id, "a user that matches exactly once is still mapped");
        result.UnmappedUsers.Should().BeEmpty("an ambiguous user is counted apart from the unmapped ones");
        var ambiguous = result.AmbiguousUsers.Should().ContainSingle().Subject;
        ambiguous.Source.SystemUserId.Should().Be(source.Id);
        ambiguous.MatchedBy.Should().Be("DomainName");
        ambiguous.Candidates.Select(c => c.SystemUserId).Should().BeEquivalentTo(new[] { targetSales.Id, targetService.Id });
        ambiguous.Candidates.Select(c => c.BusinessUnitName).Should().BeEquivalentTo("Sales", "Service");
        result.MatchedByDomain.Should().Be(1);
    }

    [Fact]
    public async Task GenerateAsync_TwoTargetUsersWithSameAadObjectId_LeavesSourceUserUnmapped_InsteadOfThrowing()
    {
        // #2019: ToDictionary over the target users threw a raw ArgumentException (duplicate key).
        var aadId = Guid.NewGuid();
        var source = NewUser(Guid.NewGuid(), "jdoe@contoso.com", fullName: "Jane Doe", aadObjectId: aadId);
        var targetA = NewUser(Guid.NewGuid(), "jdoe@contoso.com", fullName: "Jane Doe", aadObjectId: aadId, businessUnit: "Sales");
        var targetB = NewUser(Guid.NewGuid(), "jane.doe@contoso.com", fullName: "Jane Doe (2)", aadObjectId: aadId, businessUnit: "Service");

        var result = await new UserMappingGenerator().GenerateAsync(
            SinglePage(source).Object,
            SinglePage(targetA, targetB).Object);

        result.Mappings.Should().BeEmpty();
        result.UnmappedUsers.Should().BeEmpty();
        var ambiguous = result.AmbiguousUsers.Should().ContainSingle().Subject;
        ambiguous.MatchedBy.Should().Be("AadObjectId");
        ambiguous.Candidates.Select(c => c.SystemUserId).Should().Equal(targetA.Id, targetB.Id);
    }

    [Fact]
    public async Task GenerateAsync_DomainNamesDifferingOnlyBySurroundingSpaces_AreTheSameCandidate()
    {
        // A target user stored with surrounding spaces was not a candidate, so the source mapped silently to the other.
        var source = NewUser(Guid.NewGuid(), " jdoe@contoso.com");
        var plain = NewUser(Guid.NewGuid(), "jdoe@contoso.com");
        var spaced = NewUser(Guid.NewGuid(), " JDoe@contoso.com ");
        var blankSource = NewUser(Guid.NewGuid(), "   ");
        var blankTarget = NewUser(Guid.NewGuid(), "   ");

        var result = await new UserMappingGenerator().GenerateAsync(
            SinglePage(source, blankSource).Object,
            SinglePage(plain, spaced, blankTarget).Object);

        result.Mappings.Should().BeEmpty("a blank domain name matches nothing");
        var ambiguous = result.AmbiguousUsers.Should().ContainSingle().Subject;
        ambiguous.Source.SystemUserId.Should().Be(source.Id);
        ambiguous.Candidates.Select(c => c.SystemUserId).Should().BeEquivalentTo(new[] { plain.Id, spaced.Id });
        result.UnmappedUsers.Select(u => u.SystemUserId).Should().Equal(blankSource.Id);
    }

    [Fact]
    public async Task GenerateAsync_UniqueAadObjectIdMatch_IsMapped_EvenWhenTheDomainNameIsShared()
    {
        var aadId = Guid.NewGuid();
        var source = NewUser(Guid.NewGuid(), "jdoe@contoso.com", aadObjectId: aadId);
        var exact = NewUser(Guid.NewGuid(), "jdoe@contoso.com", aadObjectId: aadId);
        var sameDomain = NewUser(Guid.NewGuid(), "jdoe@contoso.com");

        var result = await new UserMappingGenerator().GenerateAsync(
            SinglePage(source).Object,
            SinglePage(sameDomain, exact).Object);

        result.AmbiguousUsers.Should().BeEmpty();
        var mapping = result.Mappings.Should().ContainSingle().Subject;
        mapping.Target.SystemUserId.Should().Be(exact.Id);
        mapping.MatchedBy.Should().Be("AadObjectId");
    }

    [Fact]
    public async Task GenerateAsync_RequestsTheBusinessUnitColumn()
    {
        var queries = new List<QueryExpression>();
        var pool = SinglePage(queries, NewUser(Guid.NewGuid(), "a@example.com"));

        await new UserMappingGenerator().GenerateAsync(pool.Object, pool.Object);

        queries.Should().NotBeEmpty();
        queries.Should().OnlyContain(q => q.ColumnSet.Columns.Contains(SystemUser.Fields.BusinessUnitId));
    }

    [Fact]
    public async Task WriteAsync_WritesOnlyTheUsersThatMatchedExactlyOnce()
    {
        var source = NewUser(Guid.NewGuid(), "jdoe@contoso.com", fullName: "Jane Doe");
        var other = NewUser(Guid.NewGuid(), "asmith@contoso.com", fullName: "Al Smith");
        var targetA = NewUser(Guid.NewGuid(), "jdoe@contoso.com");
        var targetB = NewUser(Guid.NewGuid(), "jdoe@contoso.com");
        var targetOther = NewUser(Guid.NewGuid(), "asmith@contoso.com");

        var sut = new UserMappingGenerator();
        var result = await sut.GenerateAsync(SinglePage(source, other).Object, SinglePage(targetA, targetB, targetOther).Object);

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ppds-usermap-{Guid.NewGuid():N}.xml");
        try
        {
            await sut.WriteAsync(result, path);

            var doc = System.Xml.Linq.XDocument.Load(path);
            var mappings = doc.Root!.Elements("mapping").ToList();
            mappings.Should().ContainSingle();
            mappings[0].Attribute("sourceId")!.Value.Should().Be(other.Id.ToString());
            mappings[0].Attribute("targetId")!.Value.Should().Be(targetOther.Id.ToString());
            doc.ToString().Should().NotContain(targetA.Id.ToString()).And.NotContain(targetB.Id.ToString());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static Mock<IDataverseConnectionPool> SinglePage(params Entity[] users)
        => CreatePoolReturningPages(new[] { new EntityCollection(users.ToList()) { MoreRecords = false } });

    private static Mock<IDataverseConnectionPool> SinglePage(List<QueryExpression> queries, params Entity[] users)
    {
        var pool = new Mock<IDataverseConnectionPool>();
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
            .ReturnsAsync((QueryBase q) =>
            {
                queries.Add((QueryExpression)q);
                return new EntityCollection(users.ToList()) { MoreRecords = false };
            });
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        pool.Setup(p => p.GetClientAsync(
                It.IsAny<DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return pool;
    }

    private static Mock<IDataverseConnectionPool> CreatePoolReturningPages(
        EntityCollection[] pages)
    {
        var pool = new Mock<IDataverseConnectionPool>();
        var client = new Mock<IPooledClient>();

        var index = 0;
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
            .ReturnsAsync(() =>
            {
                var p = pages[Math.Min(index, pages.Length - 1)];
                index++;
                return p;
            });
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);

        pool.Setup(p => p.GetClientAsync(
                It.IsAny<DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);

        return pool;
    }

    private static EntityCollection CreateUserPage(int pageSize, bool moreRecords)
    {
        var entities = Enumerable.Range(0, pageSize)
            .Select(i => NewUser(Guid.NewGuid(), $"user{i}@example.com"))
            .ToList();

        return new EntityCollection(entities)
        {
            MoreRecords = moreRecords,
            PagingCookie = moreRecords ? "<cookie/>" : null
        };
    }

    private static Entity NewUser(
        Guid id,
        string domainName,
        string? fullName = null,
        Guid? aadObjectId = null,
        string? businessUnit = null)
    {
        var e = new Entity(SystemUser.EntityLogicalName, id);
        e[SystemUser.Fields.SystemUserId] = id;
        e[SystemUser.Fields.FullName] = fullName ?? domainName;
        e[SystemUser.Fields.DomainName] = domainName;
        e[SystemUser.Fields.InternalEMailAddress] = domainName;
        e[SystemUser.Fields.IsDisabled] = false;
        if (aadObjectId.HasValue)
        {
            e[SystemUser.Fields.AzureActiveDirectoryObjectId] = aadObjectId.Value;
        }
        if (businessUnit != null)
        {
            e[SystemUser.Fields.BusinessUnitId] = new EntityReference("businessunit", Guid.NewGuid()) { Name = businessUnit };
        }
        return e;
    }
}
