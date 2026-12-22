using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Moq;
using PPDS.Dataverse.Client;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Export;
using PPDS.Migration.Formats;
using PPDS.Migration.Import;
using PPDS.Migration.Models;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Export;

/// <summary>
/// An export in which a table cannot be read leaves no archive at the output path (#2087).
/// </summary>
public sealed class ParallelExporterFailedTableTests : IDisposable
{
    private const string RefusedMessage = "A System.FormatException was thrown while converting the input value to attribute 'account.revenue'.";

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ppds-export-" + Guid.NewGuid().ToString("N"));

    public ParallelExporterFailedTableTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private string OutputPath => Path.Combine(_directory, "n1.zip");

    [Theory]
    [InlineData(ExportDataFormat.Cmt)]
    [InlineData(ExportDataFormat.Json)]
    public async Task FailedTableLeavesNoArchiveAndNamesTheTable(ExportDataFormat format)
    {
        var harness = new Harness(entity => entity == "account" ? throw Refused() : Rows(entity, 2));
        var progress = new RecordingProgress();

        var result = await harness.Exporter.ExportAsync(
            Schema(Entity("account"), Entity("contact")), OutputPath,
            new ExportOptions { Format = format, DegreeOfParallelism = 1 }, progress);

        Assert.False(result.Success);
        Assert.False(File.Exists(OutputPath));
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.Null(result.OutputPath);
        var error = Assert.Single(result.Errors);
        Assert.Equal("account", error.EntityLogicalName);
        Assert.Contains("account.revenue", error.Message);
        Assert.Contains(result.EntityResults, r => r.EntityLogicalName == "contact" && r.Success);

        // Reported once, through Error, never as a "completed" export.
        Assert.Empty(progress.Completed);
        var reported = Assert.Single(progress.Errors);
        Assert.StartsWith("No output file was written: 1 table(s) could not be read completely (account).", reported);
        Assert.Contains("  account: " + RefusedMessage, reported);
        Assert.DoesNotContain(progress.Messages, m => m.Contains("No output file", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FileColumnsAreNotDownloadedAfterATableFailed()
    {
        var contact = Entity("contact");
        contact.Fields = new[]
        {
            new FieldSchema { LogicalName = "contactid", Type = "uniqueidentifier" },
            new FieldSchema { LogicalName = "photo", Type = "file" }
        };
        var harness = new Harness(entity => entity == "account" ? throw Refused() : Rows(entity, 2), withFileTransfer: true);

        var result = await harness.Exporter.ExportAsync(
            Schema(Entity("account"), contact), OutputPath,
            new ExportOptions { IncludeFileData = true, DegreeOfParallelism = 1 });

        Assert.False(result.Success);
        Assert.Equal(0, harness.FileRequests);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task FileColumnsAreDownloadedWhenEveryTableWasRead()
    {
        var contact = Entity("contact");
        contact.Fields = new[]
        {
            new FieldSchema { LogicalName = "contactid", Type = "uniqueidentifier" },
            new FieldSchema { LogicalName = "photo", Type = "file" }
        };
        var harness = new Harness(entity => Rows(entity, 2), withFileTransfer: true);

        var result = await harness.Exporter.ExportAsync(
            Schema(contact), OutputPath, new ExportOptions { IncludeFileData = true });

        Assert.True(result.Success);
        Assert.Equal(2, harness.FileRequests);
    }

    [Fact]
    public async Task WriteFailureNamesTheOutputPathNotTheTemporaryFile()
    {
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns((MigrationData _, string path, IProgressReporter? _, CancellationToken _) =>
                throw new IOException($"No space left on device : '{path}'"));
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.False(result.Success);
        var message = Assert.Single(result.Errors).Message;
        Assert.Contains(OutputPath, message);
        Assert.DoesNotContain(".tmp", message);
        Assert.Empty(Directory.GetFiles(_directory));
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task FolderThatAllowsNoNewFilesIsNamedInTheError()
    {
        File.WriteAllText(OutputPath, "previous archive");
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            if (CanCreateFileIn(_directory))
                return; // running with privileges that ignore the folder's mode; nothing to check here

            var harness = new Harness(entity => Rows(entity, 1));

            var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

            Assert.False(result.Success);
            var message = Assert.Single(result.Errors).Message;
            Assert.Contains($"in the folder {_directory} ", message);
            Assert.Contains("does not allow creating files", message);
            Assert.DoesNotContain(".tmp", message);
            Assert.Equal("previous archive", File.ReadAllText(OutputPath));
        }
        finally
        {
            File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [UnixFact]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task ReplacedArchiveKeepsTheExistingPermissions()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        File.SetUnixFileMode(OutputPath, ownerOnly);
        var harness = new Harness(entity => Rows(entity, 1));

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.True(result.Success);
        Assert.Equal(ownerOnly, File.GetUnixFileMode(OutputPath));
        using var archive = ZipFile.OpenRead(OutputPath);
        Assert.Contains(archive.Entries, e => e.FullName == "data.xml");
    }

    [UnixFact]
    public async Task SymbolicLinkAtOutputPathKeepsPointingToItsTarget()
    {
        var targetDirectory = Directory.CreateDirectory(Path.Combine(_directory, "archives")).FullName;
        var target = Path.Combine(targetDirectory, "real.zip");
        File.WriteAllText(target, "previous archive");
        File.CreateSymbolicLink(OutputPath, target);
        var harness = new Harness(entity => Rows(entity, 1));

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.True(result.Success);
        Assert.Equal(target, new FileInfo(OutputPath).LinkTarget);
        using (var archive = ZipFile.OpenRead(target))
            Assert.Contains(archive.Entries, e => e.FullName == "data.xml");
        Assert.Equal(new[] { target }, Directory.GetFiles(targetDirectory));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task ProtectedExistingFileRestrictsTheTemporaryFileAndTheReplacedArchive()
    {
        var replacement = new byte[] { 1, 2, 3, 4 };
        File.WriteAllBytes(OutputPath, new byte[] { 9, 8, 7 });
        RestrictToCurrentUser(OutputPath);
        Assert.True(IsProtected(OutputPath), "The existing file's access rules should be protected.");
        Assert.True(OnlyCurrentUserHasAccess(OutputPath), "The existing file should be restricted to the current user.");

        // Recorded rather than asserted in the writer: the exporter turns writer exceptions into a failed result.
        var temporaryFileRestricted = false;
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns(async (MigrationData _, string path, IProgressReporter? _, CancellationToken token) =>
            {
                temporaryFileRestricted = OnlyCurrentUserHasAccess(path);
                await File.WriteAllBytesAsync(path, replacement, token);
            });
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.True(result.Success);
        Assert.Equal(replacement, File.ReadAllBytes(OutputPath));
        Assert.Equal(new[] { OutputPath }, Directory.GetFiles(_directory));
        Assert.True(IsProtected(OutputPath), "The replaced archive's access rules should stay protected.");
        Assert.True(OnlyCurrentUserHasAccess(OutputPath), "The replaced archive should stay restricted to the current user.");
        Assert.True(temporaryFileRestricted, "The temporary file should be restricted to the current user before data is written.");
    }

    [SupportedOSPlatform("windows")]
    private static void RestrictToCurrentUser(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
    }

    [SupportedOSPlatform("windows")]
    private static bool IsProtected(string path) =>
        new FileInfo(path).GetAccessControl(AccessControlSections.Access).AreAccessRulesProtected;

    /// <summary>Whether the current user can read the file and no access rule, inherited or not, names anyone else.</summary>
    [SupportedOSPlatform("windows")]
    private static bool OnlyCurrentUserHasAccess(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var rules = new FileInfo(path).GetAccessControl(AccessControlSections.Access)
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToList();

        return rules.All(rule => rule.AccessControlType == AccessControlType.Allow && user.Equals(rule.IdentityReference))
            && rules.Any(rule => rule.FileSystemRights.HasFlag(FileSystemRights.Read));
    }

    private static bool CanCreateFileIn(string directory)
    {
        var probe = Path.Combine(directory, "probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe, string.Empty);
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A fact that runs only where Unix file modes and symbolic links apply.</summary>
    private sealed class UnixFactAttribute : FactAttribute
    {
        public UnixFactAttribute()
        {
            if (OperatingSystem.IsWindows())
                Skip = "Unix file modes and symbolic links only.";
        }
    }

    [Fact]
    public async Task FailedTableLeavesAnExistingFileUnchanged()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var harness = new Harness(_ => throw Refused());

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.False(result.Success);
        Assert.Equal("previous archive", File.ReadAllText(OutputPath));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task FailedRelationshipLeavesNoArchive()
    {
        var account = Entity("account");
        account.Relationships = new[]
        {
            new RelationshipSchema { Name = "accountleads", IsManyToMany = true, Entity2 = "lead", IntersectEntity = "accountleads" }
        };
        var harness = new Harness(entity => entity == "accountleads" ? throw Refused() : Rows(entity, 1));

        var result = await harness.Exporter.ExportAsync(Schema(account), OutputPath);

        Assert.False(result.Success);
        Assert.False(File.Exists(OutputPath));
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.Contains("accountleads", Assert.Single(result.Errors).Message);
    }

    [Fact]
    public async Task RelationshipOfAnActivity_IsReadByItsOwnKeyColumn()
    {
        var task = Entity("task");
        task.PrimaryIdField = "activityid";
        task.Fields = new[] { new FieldSchema { LogicalName = "activityid", Type = "uniqueidentifier" } };
        task.Relationships = new[]
        {
            new RelationshipSchema { Name = "new_task_tag", IsManyToMany = true, Entity2 = "new_tag", IntersectEntity = "new_task_tag" }
        };
        Guid id = Guid.NewGuid(), tag = Guid.NewGuid();
        var harness = new Harness(entity => new EntityCollection(new List<Entity>
        {
            entity == "task"
                ? new Entity("task", id) { ["activityid"] = id }
                : new Entity(entity, Guid.NewGuid()) { ["activityid"] = id, ["new_tagid"] = tag }
        }));

        var result = await harness.Exporter.ExportAsync(Schema(task), OutputPath);

        Assert.True(result.Success);
        var data = await new CmtDataReader(new CmtSchemaReader()).ReadAsync(OutputPath);
        var link = Assert.Single(data.RelationshipData["task"]);
        Assert.Equal(id, link.SourceId);
        Assert.Equal(tag, Assert.Single(link.TargetIds));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedRelationship_NamesTheReadWithoutForwardingProviderText(bool withReporter)
    {
        var account = Entity("account");
        account.Relationships = new[]
        {
            new RelationshipSchema { Name = "accountleads", IsManyToMany = true, Entity2 = "lead", IntersectEntity = "accountleads" }
        };
        var log = new ExportLog();
        var harness = new Harness(entity => entity == "accountleads"
            ? throw new TimeoutException("Synthetic provider detail") : Rows(entity, 1), logger: log);
        var terminal = new RecordingProgress();
        var result = await harness.Exporter.ExportAsync(Schema(account), OutputPath,
            progress: withReporter ? terminal : null);

        Assert.False(result.Success);
        Assert.Empty(Directory.GetFiles(_directory));
        var error = Assert.Single(result.Errors);
        Assert.Equal("account", error.EntityLogicalName);
        Assert.Contains("accountleads", error.Message);
        Assert.DoesNotContain("Synthetic provider detail", error.Message);
        Assert.Contains("timed out", error.Message);
        var message = Assert.Single(terminal.Errors.Concat(log.Visible));
        Assert.Contains("accountleads", message);
        Assert.DoesNotContain("Synthetic provider detail", message);
    }

    [Fact]
    public async Task ReplacementFailsAfterStaging_CleansUpAndPreservesOriginal()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns(async (MigrationData _, string path, IProgressReporter? _, CancellationToken _) =>
            {
                await File.WriteAllTextAsync(path, "staged archive");
                File.Delete(path); // The staged file disappeared before the final rename.
            });
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);
        var progress = new RecordingProgress();
        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath, progress: progress);

        Assert.False(result.Success);
        Assert.Null(result.OutputPath);
        Assert.Empty(progress.Completed);
        Assert.Contains(OutputPath, Assert.Single(progress.Errors));
        Assert.DoesNotContain(".tmp", Assert.Single(result.Errors).Message);
        Assert.Equal("previous archive", File.ReadAllText(OutputPath));
        Assert.Equal(new[] { OutputPath }, Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task CompleteExportReplacesTheFileAndLeavesNoTemporaryFile()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var harness = new Harness(entity => Rows(entity, 2));
        var originalPermissions = OperatingSystem.IsWindows()
            ? new FileInfo(OutputPath).GetAccessControl().GetSecurityDescriptorBinaryForm()
            : null;

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account"), Entity("contact")), OutputPath);

        Assert.True(result.Success);
        Assert.Equal(OutputPath, result.OutputPath);
        Assert.Equal(new[] { OutputPath }, Directory.GetFiles(_directory));
        if (OperatingSystem.IsWindows())
        {
            var once = AssertWindowsReplacement(originalPermissions!);
            Assert.True((await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath)).Success);
            var twice = new FileInfo(OutputPath).GetAccessControl().GetSecurityDescriptorBinaryForm();
            AssertSameWindowsAccess(new RawSecurityDescriptor(once, 0), new RawSecurityDescriptor(twice, 0));
        }
        using var archive = ZipFile.OpenRead(OutputPath);
        Assert.Contains(archive.Entries, e => e.FullName == "data.xml");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private byte[] AssertWindowsReplacement(byte[] original)
    {
        // Windows can mark an existing DACL as auto-inherited during ReplaceFile.
        // Require the same transition on a separate replacement in the same folder.
        var control = Path.Combine(_directory, "control.zip");
        var incoming = Path.Combine(_directory, "incoming.tmp");
        File.WriteAllText(control, "before");
        File.WriteAllText(incoming, "after");
        var controlBefore = new FileInfo(control).GetAccessControl().GetSecurityDescriptorBinaryForm();
        Assert.True(original.AsSpan().SequenceEqual(controlBefore), "Original and control descriptors differ.");
        File.Replace(incoming, control, null);
        Assert.Equal("after", File.ReadAllText(control));
        var reference = new FileInfo(control).GetAccessControl().GetSecurityDescriptorBinaryForm();
        var actual = new FileInfo(OutputPath).GetAccessControl().GetSecurityDescriptorBinaryForm();
        Assert.True(reference.AsSpan().SequenceEqual(actual), "Exporter and native replacement descriptors differ.");
        AssertSameWindowsAccess(new RawSecurityDescriptor(original, 0), new RawSecurityDescriptor(actual, 0));
        return actual;
    }

    private readonly record struct AccessRule(AceType Type, SecurityIdentifier Trustee, int Mask, AceFlags Flags);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static Dictionary<AccessRule, int> FirstRulePositions(RawAcl? acl)
    {
        Assert.NotNull(acl);
        var positions = new Dictionary<AccessRule, int>();
        for (var i = 0; i < acl.Count; i++)
        {
            var ace = acl[i];
            Assert.True(ace is CommonAce && ace.AceType is AceType.AccessAllowed or AceType.AccessDenied,
                $"Unsupported ACE type {ace.AceType} at position {i}.");
            var common = (CommonAce)ace;
            var rule = new AccessRule(common.AceType, common.SecurityIdentifier, common.AccessMask,
                common.AceFlags & ~AceFlags.Inherited);
            positions.TryAdd(rule, i);
        }
        return positions;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void AssertSameWindowsAccess(RawSecurityDescriptor before, RawSecurityDescriptor after)
    {
        Assert.True(Equals(before.Owner, after.Owner), "Owner changed.");
        Assert.True(Equals(before.Group, after.Group), "Group changed.");
        if (after.ControlFlags != before.ControlFlags)
            Assert.Equal(before.ControlFlags | ControlFlags.DiscretionaryAclAutoInherited, after.ControlFlags);

        var original = FirstRulePositions(before.DiscretionaryAcl);
        var replacement = FirstRulePositions(after.DiscretionaryAcl);
        var removed = original.Keys.Except(replacement.Keys).Count();
        var added = replacement.Keys.Except(original.Keys).Count();
        Assert.True(removed == 0 && added == 0, $"Distinct access rules changed: removed {removed}, added {added}.");

        // Different trustees can match the same token. For each allow/deny pair, the
        // first occurrence of each rule determines which one gets to act first.
        foreach (var deny in original.Keys.Where(rule => rule.Type == AceType.AccessDenied))
        {
            foreach (var allow in original.Keys.Where(rule => rule.Type == AceType.AccessAllowed))
            {
                Assert.True((original[deny] < original[allow]) == (replacement[deny] < replacement[allow]),
                    "Relative order of a deny and an allow rule changed.");
            }
        }
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ReplacementComparisonAcceptsDuplicateInheritedRules()
    {
        const string inherited = "(D;ID;0x1;;;WD)(A;ID;0x1;;;BA)(A;ID;0x2;;;SY)";
        const string explicitRules = "(D;;0x1;;;WD)(A;;0x1;;;BA)(A;;0x2;;;SY)";
        AssertSameWindowsAccess(new RawSecurityDescriptor("D:" + inherited),
            new RawSecurityDescriptor("D:" + explicitRules + inherited));
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void ReplacementComparisonRejectsChangedRulesAndPrecedence()
    {
        const string deny = "(D;;0x1;;;WD)";
        const string allow = "(A;;0x1;;;BA)";
        var before = new RawSecurityDescriptor("D:" + deny + allow);

        void AssertRejected(string entries, string expectedMessage)
        {
            var after = new RawSecurityDescriptor("D:" + entries);
            var failure = Assert.Throws<Xunit.Sdk.TrueException>(() => AssertSameWindowsAccess(before, after));
            Assert.Contains(expectedMessage, failure.Message);
        }

        AssertRejected(deny + allow + "(A;;0x1;;;SY)", "removed 0, added 1");
        AssertRejected(deny, "removed 1, added 0");
        AssertRejected(deny + "(A;;0x3;;;BA)", "removed 1, added 1");
        AssertRejected(deny + "(D;;0x1;;;BA)", "removed 1, added 1");
        AssertRejected(allow + deny, "Relative order");
    }

    private sealed class WindowsFactAttribute : FactAttribute
    {
        public WindowsFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Windows file access control only.";
        }
    }

    [WindowsFact]
    public async Task WindowsReplacementPreservesProtectedOwnerOnlyAccess()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var identity = WindowsIdentity.GetCurrent();
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        var file = new FileInfo(OutputPath);
        using (file.Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security)) { }
        var original = file.GetAccessControl();
        Assert.True(original.AreAccessRulesProtected);
        var rule = Assert.Single(original.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>());
        Assert.Equal(identity.User, rule.IdentityReference);
        var before = new RawSecurityDescriptor(original.GetSecurityDescriptorBinaryForm(), 0);

        var result = await new Harness(entity => Rows(entity, 1)).Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.True(result.Success);
        var after = new RawSecurityDescriptor(file.GetAccessControl().GetSecurityDescriptorBinaryForm(), 0);
        Assert.True(after.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected));
        Assert.Equal(before.Owner, after.Owner);
        Assert.Equal(before.Group, after.Group);
        Assert.Equal(before.DiscretionaryAcl![0], Assert.Single(after.DiscretionaryAcl!.Cast<GenericAce>()));
        Assert.Equal(new[] { OutputPath }, Directory.GetFiles(_directory));
        using var zip = ZipFile.OpenRead(OutputPath);
        Assert.Contains(zip.Entries, e => e.FullName == "data.xml");
    }

    [Fact]
    public async Task WriterFailureLeavesNoPartialFileAndAnExistingFileUnchanged()
    {
        File.WriteAllText(OutputPath, "previous archive");
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns(async (MigrationData _, string path, IProgressReporter? _, CancellationToken _) =>
            {
                await File.WriteAllTextAsync(path, "half an archive");
                throw new IOException("disk full");
            });
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.False(result.Success);
        Assert.Equal("previous archive", File.ReadAllText(OutputPath));
        Assert.Single(Directory.GetFiles(_directory));
    }

    [Theory]
    [InlineData(ExportDataFormat.Cmt, true)]
    [InlineData(ExportDataFormat.Cmt, false)]
    [InlineData(ExportDataFormat.Json, true)]
    [InlineData(ExportDataFormat.Json, false)]
    public async Task CancelledAfterWriterReturns_DoesNotPublish(ExportDataFormat format, bool replace)
    {
        using var stop = new CancellationTokenSource();
        if (replace) File.WriteAllText(OutputPath, "prior");
        async Task Finish(MigrationData data, string path, IProgressReporter? progress, CancellationToken token)
        {
            await File.WriteAllTextAsync(path, "new", token);
            stop.Cancel();
        }

        var cmt = new Mock<ICmtDataWriter>();
        cmt.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns((MigrationData d, string p, IProgressReporter? observer, CancellationToken ct) => Finish(d, p, observer, ct));
        var json = new Mock<IJsonDataWriter>();
        json.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns((MigrationData d, string p, IProgressReporter? observer, CancellationToken ct) => Finish(d, p, observer, ct));
        var harness = new Harness(name => Rows(name, 1), cmt.Object, json: json.Object);
        var terminal = new RecordingProgress();

        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.Exporter.ExportAsync(
            Schema(Entity("account")), OutputPath, new ExportOptions { Format = format }, terminal, stop.Token));
        Assert.Equal(stop.Token, cancelled.CancellationToken);
        Assert.Empty(terminal.Completed);
        Assert.Empty(terminal.Errors);
        Assert.Equal(replace ? 1 : 0, Directory.GetFiles(_directory).Length);
        if (replace) Assert.Equal("prior", File.ReadAllText(OutputPath));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("cancel")]
    [InlineData("logger")]
    public async Task ObserverFailureAfterReplacement_CannotUndoPublishedResult(string observer)
    {
        File.WriteAllText(OutputPath, "prior");
        using var stop = new CancellationTokenSource();
        var logger = new ExportLog { ThrowOnCompletion = observer == "logger" };
        var harness = new Harness(name => Rows(name, 1), logger: logger);
        var terminal = new Mock<IProgressReporter>();
        terminal.Setup(p => p.Complete(It.IsAny<MigrationResult>())).Callback(() =>
        {
            if (observer == "complete") throw new IOException("Unavailable");
            if (observer == "cancel")
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
        });

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath,
            progress: terminal.Object, cancellationToken: stop.Token);

        Assert.True(result.Success);
        Assert.Equal(OutputPath, result.OutputPath);
        Assert.Equal(1, result.RecordsExported);
        Assert.Empty(result.Errors);
        Assert.Equal(new[] { OutputPath }, Directory.GetFiles(_directory));
        using var archive = ZipFile.OpenRead(OutputPath);
        Assert.NotNull(archive.GetEntry("data.xml"));
        terminal.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Once);
        terminal.Verify(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()), Times.Never);
        Assert.Equal(observer == "logger", logger.CompletionFailed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ErrorObserverCannotReplaceFailedTableOrTriggerDuplicateDiagnostics(bool throws)
    {
        File.WriteAllText(OutputPath, "prior");
        var log = new ExportLog();
        var harness = new Harness(_ => throw Refused(), logger: log);
        var terminal = new Mock<IProgressReporter>();
        if (throws) terminal.Setup(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>())).Throws(new IOException());

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath, progress: terminal.Object);

        Assert.False(result.Success);
        Assert.Null(result.OutputPath);
        Assert.Equal("account", Assert.Single(result.Errors).EntityLogicalName);
        Assert.Equal("prior", File.ReadAllText(OutputPath));
        terminal.Verify(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()), Times.Once);
        terminal.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
        Assert.Equal(throws ? 1 : 0, log.Visible.Count);
    }

    [Fact]
    public async Task ProgressAfterFailedTableCannotReplaceTheReadError()
    {
        File.WriteAllText(OutputPath, "prior");
        var harness = new Harness(_ => throw Refused());
        var progress = new Mock<IProgressReporter>();
        progress.Setup(p => p.Report(It.Is<ProgressEventArgs>(a => a.Message == "Exporting M2M relationships...")))
            .Throws(new IOException("Progress unavailable"));

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath, progress: progress.Object);

        Assert.False(result.Success);
        Assert.Null(result.OutputPath);
        Assert.Equal("prior", File.ReadAllText(OutputPath));
        var error = Assert.Single(result.Errors);
        Assert.Equal("account", error.EntityLogicalName);
        Assert.Equal(RefusedMessage, error.Message);
        progress.Verify(p => p.Report(It.Is<ProgressEventArgs>(a => a.Message == "Exporting M2M relationships...")), Times.Once);
        progress.Verify(p => p.Error(It.IsAny<Exception>(), It.IsAny<string?>()), Times.Once);
        progress.Verify(p => p.Complete(It.IsAny<MigrationResult>()), Times.Never);
    }

    [Fact]
    public async Task ValidLongDestinationNameCanBeReplaced()
    {
        var path = Path.Combine(_directory, new string('a', 220) + ".zip");
        File.WriteAllText(path, "prior");
        var harness = new Harness(entity => Rows(entity, 1));

        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), path);

        Assert.True(result.Success);
        Assert.Equal(path, result.OutputPath);
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_directory)));
        using var archive = System.IO.Compression.ZipFile.OpenRead(path);
        Assert.NotNull(archive.GetEntry("data.xml"));
    }

    [Fact]
    public async Task NoReporter_LogsOneTerminalFailureNamingTheTable()
    {
        var log = new ExportLog();
        var harness = new Harness(_ => throw Refused(), logger: log);
        var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath);

        Assert.False(result.Success);
        Assert.Null(result.OutputPath);
        Assert.Empty(Directory.GetFiles(_directory));
        Assert.Contains("account", Assert.Single(log.Visible));
    }

    [Fact]
    public async Task FileReadFailure_PreservesArchiveAndIdentifiesColumn()
    {
        File.WriteAllText(OutputPath, "prior");
        var account = Entity("account");
        account.Fields = account.Fields.Append(new FieldSchema { LogicalName = "document", Type = "file" }).ToArray();
        var harness = new Harness(name => Rows(name, 1), withFileTransfer: true, failDownload: true);
        var terminal = new RecordingProgress();
        var result = await harness.Exporter.ExportAsync(Schema(account), OutputPath,
            new ExportOptions { IncludeFileData = true }, terminal);

        Assert.True(harness.FileRequests > 0);
        Assert.False(result.Success);
        Assert.Null(result.OutputPath);
        var failure = Assert.Single(result.Errors);
        Assert.Equal("account", failure.EntityLogicalName);
        Assert.Contains("document", failure.Message);
        Assert.DoesNotContain("Synthetic provider detail", failure.Message);
        Assert.Contains("I/O", failure.Message);
        Assert.Contains("account", Assert.Single(terminal.Errors));
        Assert.DoesNotContain("Synthetic provider detail", Assert.Single(terminal.Errors));
        Assert.Empty(terminal.Completed);
        Assert.Equal("prior", File.ReadAllText(OutputPath));
        Assert.Single(Directory.GetFiles(_directory));
    }

    private sealed class ExportLog : ILogger<ParallelExporter>
    {
        public bool ThrowOnCompletion { get; init; }
        public bool CompletionFailed { get; private set; }
        public List<string> Visible { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (level >= LogLevel.Warning) lock (Visible) Visible.Add(message);
            if (ThrowOnCompletion && message.StartsWith("Export complete", StringComparison.Ordinal))
            {
                CompletionFailed = true;
                throw new IOException("No log");
            }
        }
    }

    [Fact]
    public async Task CancelledWriteLeavesNoPartialFile()
    {
        var writer = new Mock<ICmtDataWriter>();
        writer.Setup(w => w.WriteAsync(It.IsAny<MigrationData>(), It.IsAny<string>(), It.IsAny<IProgressReporter?>(), It.IsAny<CancellationToken>()))
            .Returns(async (MigrationData _, string path, IProgressReporter? _, CancellationToken _) =>
            {
                await File.WriteAllTextAsync(path, "half an archive");
                throw new OperationCanceledException();
            });
        var harness = new Harness(entity => Rows(entity, 1), writer.Object);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath));

        Assert.Empty(Directory.GetFiles(_directory));
    }

    [Fact]
    public async Task UnboundedAndBoundedFailuresReportTheTableTheSameWay()
    {
        foreach (var options in new[] { new ExportOptions(), new ExportOptions { MaxRecordsPerEntity = 10 } })
        {
            var harness = new Harness(_ => throw Refused());

            var result = await harness.Exporter.ExportAsync(Schema(Entity("account")), OutputPath, options);

            Assert.False(result.Success);
            Assert.False(File.Exists(OutputPath));
            Assert.Null(result.OutputPath);
            Assert.Equal("account", Assert.Single(result.Errors).EntityLogicalName);
        }
    }

    private static FaultException<OrganizationServiceFault> Refused() =>
        new(new OrganizationServiceFault { ErrorCode = unchecked((int)0x80040203), Message = RefusedMessage }, RefusedMessage);

    private static EntityCollection Rows(string entity, int count) =>
        new(Enumerable.Range(0, count).Select(_ => new Entity(entity, Guid.NewGuid())).ToList()) { MoreRecords = false };

    private static EntitySchema Entity(string name) => new()
    {
        LogicalName = name,
        PrimaryIdField = name + "id",
        Fields = new[] { new FieldSchema { LogicalName = name + "id", Type = "uniqueidentifier" } }
    };

    private static MigrationSchema Schema(params EntitySchema[] entities) => new() { Entities = entities };

    private sealed class RecordingProgress : IProgressReporter
    {
        public List<string> Messages { get; } = new();
        public List<MigrationResult> Completed { get; } = new();
        public List<string> Errors { get; } = new();
        public string OperationName { get; set; } = "Export";

        public void Report(ProgressEventArgs args)
        {
            if (!string.IsNullOrEmpty(args.Message))
                lock (Messages) Messages.Add(args.Message);
        }

        public void Complete(MigrationResult result) => Completed.Add(result);
        public void Error(Exception exception, string? context = null) => Errors.Add(exception.Message);
        public void Reset() { }
    }

    private sealed class Harness
    {
        private int _fileRequests;

        public ParallelExporter Exporter { get; }

        /// <summary>File-column download requests sent (InitializeFileBlocksDownload).</summary>
        public int FileRequests => _fileRequests;

        public Harness(Func<string, EntityCollection> rows, ICmtDataWriter? writer = null, bool withFileTransfer = false,
            IJsonDataWriter? json = null, ILogger<ParallelExporter>? logger = null, bool failDownload = false)
        {
            EntityCollection Answer(QueryBase query)
            {
                var xml = XDocument.Parse(((FetchExpression)query).Query);
                // Record-count queries: answer with no count so every table is read sequentially.
                if (xml.Root!.Attribute("aggregate") != null)
                    return new EntityCollection();
                return rows((string)xml.Root.Element("entity")!.Attribute("name")!);
            }

            var client = new Mock<IPooledClient>();
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>()))
                .Returns((QueryBase query) => Task.FromResult(Answer(query)));
            client.Setup(c => c.RetrieveMultipleAsync(It.IsAny<QueryBase>(), It.IsAny<CancellationToken>()))
                .Returns((QueryBase query, CancellationToken _) => Task.FromResult(Answer(query)));
            client.Setup(c => c.ExecuteAsync(It.IsAny<OrganizationRequest>(), It.IsAny<CancellationToken>()))
                .Returns((OrganizationRequest _, CancellationToken _) =>
                {
                    Interlocked.Increment(ref _fileRequests);
                    if (failDownload) throw new IOException("Synthetic provider detail");
                    var response = new OrganizationResponse();
                    response.Results["FileContinuationToken"] = "token";
                    response.Results["FileSizeInBytes"] = 0L;
                    return Task.FromResult(response);
                });
            client.Setup(c => c.DisposeAsync()).Returns(ValueTask.CompletedTask);
            var pool = new Mock<IDataverseConnectionPool>();
            pool.Setup(p => p.GetClientAsync(It.IsAny<DataverseClientOptions?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(client.Object);

            Exporter = new ParallelExporter(pool.Object, new CmtSchemaReader(), writer ?? new CmtDataWriter(), json ?? new JsonDataWriter(),
                fileTransferHelper: withFileTransfer ? new FileColumnTransferHelper(pool.Object) : null, logger: logger);
        }
    }
}
