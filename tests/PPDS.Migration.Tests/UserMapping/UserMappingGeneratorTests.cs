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
using PPDS.Migration.Constants;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.UserMapping;
using Xunit;

namespace PPDS.Migration.Tests.UserMapping;

[Trait("Category", "Unit")]
public class UserMappingGeneratorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReusedDomain_DifferentNonemptyEntraIds_NoWrongAssignment(bool disabled)
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var source = NewUser(Guid.NewGuid(), " reused@example.test ", "First person", a, isDisabled: disabled);
        var former = NewUser(Guid.NewGuid(), "reused@example.test", "Former holder", a, isDisabled: true);
        var next = NewUser(Guid.NewGuid(), "REUSED@example.test", "Different person", b);
        var generator = new UserMappingGenerator();
        var result = await generator.GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), former, next).Object);
        result.SourceUserCount.Should().Be(1);
        result.TargetUserCount.Should().Be(1);
        var conflict = Assert.Single(result.IdentityConflicts);
        Assert.Equal(source.Id, conflict.Source.SystemUserId);
        Assert.Equal(disabled, conflict.Source.IsDisabled);
        Assert.Equal(next.Id, Assert.Single(conflict.ConflictingCandidates).SystemUserId);
        Assert.Equal(1, result.NotMappedCount);
        Assert.Empty(result.UnmappedUsers);
        Assert.Empty(result.AmbiguousUsers);
        Assert.Empty(result.Mappings);

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ppds-usermap-{Guid.NewGuid():N}.xml");
        try
        {
            await generator.WriteAsync(result, path);
            var xml = System.Xml.Linq.XDocument.Load(path);
            Assert.Empty(xml.Root!.Elements("mapping"));
            Assert.Equal("1", (string?)xml.Root.Attribute("identityConflictCount"));
            var marker = Assert.Single(xml.Root.Elements("identityConflict"));
            Assert.Equal(source.Id.ToString(), (string?)marker.Attribute("sourceId"));
            var reloaded = await new PPDS.Migration.Formats.UserMappingReader().ReadAsync(path);
            reloaded.DefaultUserId = Guid.NewGuid();
            Assert.False(reloaded.TryGetMappedUserId(source.Id, out _));
            Assert.Contains("Not mapped: 1", xml.ToString());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    public async Task ReusedDomain_OneMissingEntraId_MatchesUniqueDomain(bool disabled, bool sourceMissing, bool zero)
    {
        Guid? missing = zero ? Guid.Empty : null;
        var source = NewUser(Guid.NewGuid(), " reused@example.test ", aadObjectId: sourceMissing ? missing : Guid.NewGuid(), isDisabled: disabled);
        var target = NewUser(Guid.NewGuid(), "REUSED@example.test", aadObjectId: sourceMissing ? Guid.NewGuid() : missing);
        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), target).Object);
        var match = Assert.Single(result.Mappings);
        Assert.Equal("DomainName", match.MatchedBy);
        Assert.Equal(target.Id, match.Target.SystemUserId);
    }

    [Fact]
    public async Task EmptyEntraId_DifferentDomains_MustNotMatch()
    {
        var source = NewUser(Guid.NewGuid(), "one@example.test", aadObjectId: Guid.Empty, isDisabled: true);
        var target = NewUser(Guid.NewGuid(), "two@example.test", aadObjectId: Guid.Empty);
        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), target).Object);
        Assert.Empty(result.Mappings);
        Assert.Empty(result.IdentityConflicts);
        Assert.Single(result.UnmappedUsers);
    }

    [Fact]
    public async Task DisabledSource_DuplicateDomain_ReportsOnlyEnabledCandidates()
    {
        var source = NewUser(Guid.NewGuid(), "one@example.test", aadObjectId: Guid.NewGuid(), isDisabled: true);
        var first = NewUser(Guid.NewGuid(), "One@example.test", "A", Guid.NewGuid());
        var second = NewUser(Guid.NewGuid(), "one@example.test ", "B", Guid.NewGuid());
        var ignored = NewUser(Guid.NewGuid(), "one@example.test", "C", isDisabled: true);
        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), second, ignored, first).Object);
        Assert.Empty(result.Mappings);
        Assert.Empty(result.UnmappedUsers);
        Assert.Equal(source.Id, Assert.Single(result.DisabledSourceUsers).SystemUserId);
        var ambiguity = Assert.Single(result.AmbiguousUsers);
        Assert.Equal(source.Id, ambiguity.Source.SystemUserId);
        Assert.Equal(new[] { first.Id, second.Id }, ambiguity.Candidates.Select(c => c.SystemUserId));
        var conflict = Assert.Single(result.IdentityConflicts);
        Assert.Equal(source.Id, conflict.Source.SystemUserId);
        Assert.Equal(new[] { first.Id, second.Id }, conflict.ConflictingCandidates.Select(c => c.SystemUserId));
        Assert.Equal(1, result.AmbiguousIdentityConflictCount);
        Assert.Equal(1, result.NotMappedCount);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public async Task AmbiguousDomain_GuardsOnlyKnownMismatches_OncePerSource(bool disabled, bool sourceKnown, bool bothTargetsKnown)
    {
        var source = NewUser(Guid.NewGuid(), "shared@example.test", aadObjectId: sourceKnown ? Guid.NewGuid() : null, isDisabled: disabled);
        var first = NewUser(Guid.NewGuid(), "shared@example.test", "A", bothTargetsKnown ? Guid.NewGuid() : Guid.Empty);
        var second = NewUser(Guid.NewGuid(), " SHARED@example.test ", "B", Guid.NewGuid());
        var generator = new UserMappingGenerator();
        var result = await generator.GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), second, first).Object);
        var ambiguous = Assert.Single(result.AmbiguousUsers);
        Assert.Equal(new[] { first.Id, second.Id }, ambiguous.Candidates.Select(c => c.SystemUserId));
        Assert.Equal(1, result.NotMappedCount);
        Assert.Empty(result.Mappings);

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ppds-usermap-{Guid.NewGuid():N}.xml");
        try
        {
            await generator.WriteAsync(result, path);
            var xml = System.Xml.Linq.XDocument.Load(path);
            var reloaded = await new PPDS.Migration.Formats.UserMappingReader().ReadAsync(path);
            reloaded.DefaultUserId = Guid.NewGuid();
            Assert.Equal(!sourceKnown, reloaded.TryGetMappedUserId(source.Id, out _));
            if (sourceKnown)
            {
                Assert.Equal("1", (string?)xml.Root!.Attribute("identityConflictCount"));
                var marker = Assert.Single(xml.Root.Elements("identityConflict"));
                Assert.Equal(source.Id.ToString(), (string?)marker.Attribute("sourceId"));
                Assert.False(reloaded.IdentityConflicts[source.Id]);
                var conflict = Assert.Single(result.IdentityConflicts);
                var expected = bothTargetsKnown ? new[] { first.Id, second.Id } : new[] { second.Id };
                Assert.Equal(expected, conflict.ConflictingCandidates.Select(c => c.SystemUserId));
                Assert.Contains("1 also ambiguous", xml.ToString());
                Assert.Contains("Older importers ignore", xml.ToString());
            }
            else
            {
                Assert.Null(xml.Root!.Attribute("identityConflictCount"));
                Assert.Empty(xml.Root.Elements("identityConflict"));
                Assert.Empty(result.IdentityConflicts);
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task MixedSources_WriteOneMarkerPerConflictedSource_AndKeepOrdinaryDefaults()
    {
        var reused = NewUser(Guid.NewGuid(), "shared@example.test", aadObjectId: Guid.NewGuid(), isDisabled: true);
        var unknown = NewUser(Guid.NewGuid(), "shared@example.test");
        var single = NewUser(Guid.NewGuid(), "single@example.test", aadObjectId: Guid.NewGuid());
        var absent = NewUser(Guid.NewGuid(), "absent@example.test");
        var exactId = Guid.NewGuid();
        var exact = NewUser(Guid.NewGuid(), "shared@example.test", aadObjectId: exactId);
        var target = NewUser(Guid.NewGuid(), "shared@example.test", aadObjectId: exactId);
        var generator = new UserMappingGenerator();
        var result = await generator.GenerateAsync(
            UserDirectory(new List<QueryExpression>(), reused, unknown, single, absent, exact).Object,
            UserDirectory(new List<QueryExpression>(), target,
                NewUser(Guid.NewGuid(), "shared@example.test", aadObjectId: Guid.NewGuid()),
                NewUser(Guid.NewGuid(), "single@example.test", aadObjectId: Guid.NewGuid())).Object);

        Assert.Equal(2, result.AmbiguousUsers.Count);
        Assert.Equal(2, result.IdentityConflicts.Count);
        Assert.Equal(1, result.AmbiguousIdentityConflictCount);
        Assert.Equal(4, result.NotMappedCount);
        Assert.Equal(absent.Id, Assert.Single(result.UnmappedUsers).SystemUserId);
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ppds-usermap-{Guid.NewGuid():N}.xml");
        try
        {
            await generator.WriteAsync(result, path);
            var loaded = await new PPDS.Migration.Formats.UserMappingReader().ReadAsync(path);
            Assert.Equal(2, loaded.IdentityConflicts.Count);
            Assert.False(loaded.IdentityConflicts[reused.Id]);
            Assert.False(loaded.IdentityConflicts[single.Id]);
            Assert.Equal(target.Id, Assert.Single(loaded.Mappings).Value.TargetUserId);
            Assert.Equal(exact.Id, Assert.Single(loaded.Mappings).Key);
            loaded.DefaultUserId = Guid.NewGuid();
            Assert.True(loaded.TryGetMappedUserId(unknown.Id, out var fallback));
            Assert.Equal(loaded.DefaultUserId, fallback);
            Assert.False(loaded.TryGetMappedUserId(reused.Id, out _));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Fact]
    public async Task AmbiguousDomain_NoEnabledCandidateWithKnownId_DoesNotRequireAcknowledgement()
    {
        var source = NewUser(Guid.NewGuid(), "a@example.test", aadObjectId: Guid.NewGuid());
        var first = NewUser(Guid.NewGuid(), "a@example.test");
        var second = NewUser(Guid.NewGuid(), "a@example.test", aadObjectId: Guid.Empty);
        var disabled = NewUser(Guid.NewGuid(), "a@example.test", aadObjectId: Guid.NewGuid(), isDisabled: true);
        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), first, second, disabled).Object);
        Assert.Equal(2, Assert.Single(result.AmbiguousUsers).Candidates.Count);
        Assert.Empty(result.IdentityConflicts);
        Assert.Equal(1, result.NotMappedCount);
    }

    [Fact]
    public async Task DisabledSource_ExactEntraMatchWinsOverDifferentIdentityWithReusedDomain()
    {
        var id = Guid.NewGuid();
        var source = NewUser(Guid.NewGuid(), "old@example.test", aadObjectId: id, isDisabled: true);
        var current = NewUser(Guid.NewGuid(), "new@example.test", aadObjectId: id);
        var other = NewUser(Guid.NewGuid(), "old@example.test", aadObjectId: Guid.NewGuid());
        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), other, current).Object);
        var match = Assert.Single(result.Mappings);
        Assert.Equal("AadObjectId", match.MatchedBy);
        Assert.Equal(current.Id, match.Target.SystemUserId);
        Assert.Empty(result.IdentityConflicts);
        Assert.Equal(0, result.NotMappedCount);
    }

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
        queries.Should().OnlyContain(q => q.Orders.Count == 1 && q.Orders[0].AttributeName == SystemUser.Fields.SystemUserId,
            "pages of a query without an order can overlap and miss a user");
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
        Assert.Empty(result.IdentityConflicts);
        Assert.Equal(1, result.NotMappedCount);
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

    [Fact]
    public async Task GenerateAsync_ReadsDisabledSourceUsers_ButOnlyEnabledTargetUsers()
    {
        // #2035: the source query excluded disabled users, so they were in no count and no list.
        var sourceQueries = new List<QueryExpression>();
        var targetQueries = new List<QueryExpression>();

        await new UserMappingGenerator().GenerateAsync(
            UserDirectory(sourceQueries, NewUser(Guid.NewGuid(), "a@example.com")).Object,
            UserDirectory(targetQueries, NewUser(Guid.NewGuid(), "a@example.com")).Object);

        sourceQueries.Should().ContainSingle();
        sourceQueries[0].Criteria.Conditions.Should().NotContain(c => c.AttributeName == SystemUser.Fields.IsDisabled,
            "disabled source users still own and created records");
        targetQueries.Should().ContainSingle();
        targetQueries[0].Criteria.Conditions.Should().ContainSingle(c =>
            c.AttributeName == SystemUser.Fields.IsDisabled
            && c.Operator == ConditionOperator.Equal
            && c.Values.Count == 1 && Equals(c.Values[0], false),
            "no record is mapped to a user who is disabled in the target");
    }

    [Fact]
    public async Task GenerateAsync_DisabledSourceUserWithAMatchingEnabledTargetUser_IsMapped()
    {
        var aadId = Guid.NewGuid();
        var source = NewUser(Guid.NewGuid(), "former@contoso.com", fullName: "Former Employee", aadObjectId: aadId, isDisabled: true);
        var target = NewUser(Guid.NewGuid(), "former@contoso.com", fullName: "Former Employee", aadObjectId: aadId);

        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), target).Object);

        result.SourceUserCount.Should().Be(1);
        var mapping = result.Mappings.Should().ContainSingle().Subject;
        mapping.Source.SystemUserId.Should().Be(source.Id);
        mapping.Target.SystemUserId.Should().Be(target.Id);
        mapping.MatchedBy.Should().Be("AadObjectId");
        result.UnmappedUsers.Should().BeEmpty();
    }

    [Fact]
    public async Task GenerateAsync_DisabledSourceUserWithNoMatch_IsUnmapped()
    {
        var source = NewUser(Guid.NewGuid(), "former@contoso.com", fullName: "Former Employee", isDisabled: true);
        var target = NewUser(Guid.NewGuid(), "someone@contoso.com", fullName: "Someone Else");

        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), target).Object);

        result.SourceUserCount.Should().Be(1);
        result.Mappings.Should().BeEmpty();
        result.UnmappedUsers.Should().ContainSingle().Which.SystemUserId.Should().Be(source.Id);
        result.UnmappedUsers[0].IsDisabled.Should().BeTrue();
    }

    [Fact]
    public async Task GenerateAsync_DisabledSourceUserWhoseOnlyTargetMatchIsDisabled_IsUnmapped_NotMappedToTheDisabledUser()
    {
        // Decision (#2035): a disabled target user is never a mapping target, whether or not the source user is disabled.
        var aadId = Guid.NewGuid();
        var source = NewUser(Guid.NewGuid(), "former@contoso.com", fullName: "Former Employee", aadObjectId: aadId, isDisabled: true);
        var disabledTarget = NewUser(Guid.NewGuid(), "former@contoso.com", fullName: "Former Employee", aadObjectId: aadId, isDisabled: true);
        var otherTarget = NewUser(Guid.NewGuid(), "someone@contoso.com");

        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), source).Object,
            UserDirectory(new List<QueryExpression>(), disabledTarget, otherTarget).Object);

        result.SourceUserCount.Should().Be(1);
        result.TargetUserCount.Should().Be(1, "the disabled target user is not read");
        result.Mappings.Should().BeEmpty();
        result.AmbiguousUsers.Should().BeEmpty();
        result.UnmappedUsers.Should().ContainSingle().Which.SystemUserId.Should().Be(source.Id);
    }

    [Fact]
    public async Task GenerateAsync_ListsDisabledSourceUsersByName_WhateverTheirOutcome()
    {
        var aadId = Guid.NewGuid();
        var mapped = NewUser(Guid.NewGuid(), "zed@contoso.com", fullName: "Zed Former", aadObjectId: aadId, isDisabled: true);
        var unmapped = NewUser(Guid.NewGuid(), "amy@contoso.com", fullName: "Amy Former", isDisabled: true);
        var enabled = NewUser(Guid.NewGuid(), "al@contoso.com", fullName: "Al Current");
        var target = NewUser(Guid.NewGuid(), "zed@contoso.com", fullName: "Zed Former", aadObjectId: aadId);
        var targetAl = NewUser(Guid.NewGuid(), "al@contoso.com", fullName: "Al Current");

        var result = await new UserMappingGenerator().GenerateAsync(
            UserDirectory(new List<QueryExpression>(), mapped, enabled, unmapped).Object,
            UserDirectory(new List<QueryExpression>(), target, targetAl).Object);

        result.SourceUserCount.Should().Be(3);
        result.DisabledSourceUsers.Select(u => u.FullName).Should().Equal("Amy Former", "Zed Former");
        result.Mappings.Select(m => m.Source.SystemUserId).Should().BeEquivalentTo(new[] { mapped.Id, enabled.Id });
        result.UnmappedUsers.Select(u => u.SystemUserId).Should().Equal(unmapped.Id);
    }

    [Fact]
    public async Task WriteAsync_SaysHowManySourceUsersAreDisabledAndHowManyAreNotMapped()
    {
        var disabled = NewUser(Guid.NewGuid(), "former@contoso.com", fullName: "Former Employee", isDisabled: true);
        var enabled = NewUser(Guid.NewGuid(), "al@contoso.com", fullName: "Al Current");
        var targetAl = NewUser(Guid.NewGuid(), "al@contoso.com", fullName: "Al Current");

        var sut = new UserMappingGenerator();
        var result = await sut.GenerateAsync(
            UserDirectory(new List<QueryExpression>(), disabled, enabled).Object,
            UserDirectory(new List<QueryExpression>(), targetAl).Object);

        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"ppds-usermap-{Guid.NewGuid():N}.xml");
        try
        {
            await sut.WriteAsync(result, path);

            var text = await System.IO.File.ReadAllTextAsync(path);
            text.Should().Contain("Source: 2 users (1 disabled), Target: 1 enabled users");
            text.Should().Contain("Not mapped: 1 source users; with useCurrentUserAsDefault=\"true\" their new records belong to the user who runs the import, and existing records keep their owner");
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// A user directory that answers each query as Dataverse would for the <c>isdisabled</c> condition the generator
    /// sends: with <c>isdisabled eq false</c> it returns only the enabled users, without it every user.
    /// </summary>
    private static Mock<IDataverseConnectionPool> UserDirectory(List<QueryExpression> queries, params Entity[] users)
    {
        var pool = new Mock<IDataverseConnectionPool>();
        var client = new Mock<IPooledClient>();
        client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
            .ReturnsAsync((QueryBase q) =>
            {
                var qe = (QueryExpression)q;
                queries.Add(qe);
                var enabledOnly = qe.Criteria.Conditions.Any(c =>
                    c.AttributeName == SystemUser.Fields.IsDisabled
                    && c.Operator == ConditionOperator.Equal
                    && c.Values.Count == 1 && Equals(c.Values[0], false));
                var page = users.Where(u => !enabledOnly || !u.GetAttributeValue<bool>(SystemUser.Fields.IsDisabled)).ToList();
                return new EntityCollection(page) { MoreRecords = false };
            });
        client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
        pool.Setup(p => p.GetClientAsync(
                It.IsAny<DataverseClientOptions?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(client.Object);
        return pool;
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
        string? businessUnit = null,
        bool isDisabled = false)
    {
        var e = new Entity(SystemUser.EntityLogicalName, id);
        e[SystemUser.Fields.SystemUserId] = id;
        e[SystemUser.Fields.FullName] = fullName ?? domainName;
        e[SystemUser.Fields.DomainName] = domainName;
        e[SystemUser.Fields.InternalEMailAddress] = domainName;
        e[SystemUser.Fields.IsDisabled] = isDisabled;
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
