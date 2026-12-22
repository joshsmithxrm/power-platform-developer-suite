using FluentAssertions;
using PPDS.Dataverse.BulkOperations;
using PPDS.Dataverse.Pooling;
using PPDS.Migration.Progress;
using Xunit;

namespace PPDS.Migration.Tests.Progress;

[Collection("Migration console output")]
public class ConsoleProgressReporterTests : IDisposable
{
    private readonly TextWriter _originalStdErr;
    private readonly StringWriter _capturedStdErr;

    public ConsoleProgressReporterTests()
    {
        _originalStdErr = Console.Error;
        _capturedStdErr = new StringWriter();
        Console.SetError(_capturedStdErr);
    }

    public void Dispose()
    {
        Console.SetError(_originalStdErr);
        _capturedStdErr.Dispose();
    }

    private string GetOutput() => _capturedStdErr.ToString();

    [Theory]
    [InlineData("samples while writing")]
    [InlineData("final list, no known cause")]
    [InlineData("final list, mixed causes")]
    [InlineData("stopped import")]
    public void Ids_AreShortenedWhereverAnImportErrorIsPrinted(string place)
    {
        var id = Guid.NewGuid();
        var other = Guid.NewGuid();
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        MigrationError Rejected(string text) => new()
        {
            Phase = MigrationPhase.Importing, EntityLogicalName = "account", RecordId = id, Message = text
        };
        var error = Rejected($"Row {id:D} by {other:N} is refused");

        switch (place)
        {
            case "samples while writing":
                reporter.Report(new ProgressEventArgs
                {
                    Phase = MigrationPhase.Importing, Entity = "account", Current = 1, Total = 1, FailureCount = 1, ErrorSamples = [error]
                });
                break;
            case "final list, no known cause":
                reporter.Complete(new MigrationResult { Success = false, FailureCount = 1, Errors = [error] });
                break;
            case "final list, mixed causes":
                reporter.Complete(new MigrationResult
                {
                    Success = false, FailureCount = 2, Errors = [error, Rejected($"contact With Id = {other:D} Does Not Exist")]
                });
                break;
            default:
                reporter.Error(new ImportFailureException(error), "Import failed");
                break;
        }

        var output = GetOutput();
        output.Should().Contain($"Row {id.ToString("D")[..8]}... by {other.ToString("N")[..8]}... is refused");
        output.Should().NotContain(id.ToString("D")).And.NotContain(other.ToString("N")).And.NotContain(other.ToString("D"));
        if (place == "final list, mixed causes")
            output.Should().Contain($"contact With Id = {other.ToString("D")[..8]}... Does Not Exist").And.NotContain("Error Pattern");
    }

    [Fact]
    public void Error_ThatIsNotAnImportFailure_KeepsTheFullId()
    {
        var id = Guid.NewGuid();
        new ConsoleProgressReporter().Error(new InvalidOperationException($"No profile {id:D}"), null);
        GetOutput().Should().Contain($"No profile {id:D}", "the reader needs the full id to act on it");
    }

    [Fact]
    public void Complete_SaysWhichRecordsAreIncompleteAndWhichTablesHadNothing()
    {
        var id = Guid.NewGuid();
        MigrationError Missed(MigrationPhase phase) =>
            new() { Phase = phase, EntityLogicalName = "account", RecordId = id, Message = "Refused" };

        new ConsoleProgressReporter { OperationName = "Import" }.Complete(new MigrationResult
        {
            Success = false, SuccessCount = 1, FailureCount = 2, RecordsIncomplete = 1,
            EmptyTables = ["contact"], SkippedTables = ["task", "lead"],
            Errors = [Missed(MigrationPhase.ProcessingFiles), Missed(MigrationPhase.ProcessingStateTransitions)]
        });

        var output = GetOutput();
        output.Should().Contain("1 imported record(s) incomplete");
        output.Should().Contain("account: 1 incomplete").And.NotContain("account: 2");
        output.Should().Contain("Tables with no records: contact").And.Contain("Tables marked skip: task, lead");
    }

    #region Complete() — Source vs Imported Comparison (#280)

    [Fact]
    public void Complete_ShowsSourceVsImported_WhenFailuresExist()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SourceRecordCount = 1000,
            SuccessCount = 950,
            FailureCount = 50,
            RecordsProcessed = 1000,
            Duration = TimeSpan.FromSeconds(10)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("Source: 1,000");
        output.Should().Contain("Imported: 950");
        output.Should().Contain("Failed: 50");
    }

    [Fact]
    public void Complete_ShowsSourceVsImported_ExcludingM2MFailures()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = false,
            SourceRecordCount = 1000,
            SuccessCount = 970,
            FailureCount = 70, // 50 entity failures + 20 M2M failures
            RelationshipsFailed = 20,
            RecordsProcessed = 1040,
            Duration = TimeSpan.FromSeconds(10)
        };

        reporter.Complete(result);

        var output = GetOutput();
        // Should show entity-only stats: 1000 source - 50 entity failures = 950 imported
        output.Should().Contain("Source: 1,000");
        output.Should().Contain("Imported: 950");
        output.Should().Contain("Failed: 50");
    }

    [Fact]
    public void Complete_OmitsSourceComparison_WhenNoFailures()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SourceRecordCount = 100,
            SuccessCount = 100,
            FailureCount = 0,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(5)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().NotContain("Source:");
    }

    [Fact]
    public void Complete_CountsSkipTableRecordsAsSkipped_NotImported()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = false,
            SourceRecordCount = 5,
            SkippedRecordCount = 2,
            SuccessCount = 1,
            FailureCount = 2,
            RecordsProcessed = 3,
            Duration = TimeSpan.FromSeconds(2)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("Source: 5 | Imported: 1 | Skipped (table marked skip): 2 | Failed: 2");
    }

    [Fact]
    public void Complete_ShowsSourceComparison_WhenSkipTableRecordsWithoutFailures()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SourceRecordCount = 10,
            SkippedRecordCount = 4,
            SuccessCount = 6,
            FailureCount = 0,
            RecordsProcessed = 6,
            Duration = TimeSpan.FromSeconds(2)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("Source: 10 | Imported: 6 | Skipped (table marked skip): 4 | Failed: 0");
    }

    [Fact]
    public void Complete_OmitsSourceComparison_WhenSourceCountIsNull()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SourceRecordCount = null,
            SuccessCount = 100,
            FailureCount = 0,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(5)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().NotContain("Source:");
    }

    #endregion

    #region Complete() — API Call Count (#279)

    [Fact]
    public void Complete_ShowsApiCallCount_WhenPoolStatisticsPresent()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SuccessCount = 100,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(10),
            PoolStatistics = new PoolStatistics
            {
                RequestsServed = 1234,
                ThrottleEvents = 0,
                TotalBackoffTime = TimeSpan.Zero
            }
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("API calls: 1,234");
        output.Should().NotContain("throttled");
    }

    [Fact]
    public void Complete_ShowsThrottleInfo_WhenThrottleEventsPresent()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SuccessCount = 100,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(10),
            PoolStatistics = new PoolStatistics
            {
                RequestsServed = 500,
                ThrottleEvents = 3,
                TotalBackoffTime = TimeSpan.FromSeconds(2.5)
            }
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("API calls: 500");
        output.Should().Contain("3 throttled");
        output.Should().Contain("2.5s backoff");
    }

    [Fact]
    public void Complete_OmitsApiCallCount_WhenPoolStatisticsNull()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SuccessCount = 100,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(5),
            PoolStatistics = null
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().NotContain("API calls");
    }

    #endregion

    #region Complete() — MISSING_PARENT Pattern (#278)

    [Fact]
    public void Complete_ShowsFieldNames_ForExplicitMissingParentPattern()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var diagnostics = new List<BatchFailureDiagnostic>
        {
            new()
            {
                RecordId = Guid.NewGuid(),
                RecordIndex = 0,
                FieldName = "parentaccountid",
                ReferencedId = Guid.NewGuid(),
                Pattern = "MISSING_PARENT"
            }
        };

        // Create enough errors with MISSING_PARENT pattern to trigger the 80% threshold
        var errors = Enumerable.Range(0, 10).Select(i => new MigrationError
        {
            EntityLogicalName = "account",
            Message = $"account With Id = {Guid.NewGuid()} Does Not Exist",
            Pattern = "MISSING_PARENT",
            Diagnostics = diagnostics
        }).ToList();

        var result = new MigrationResult
        {
            Success = false,
            SuccessCount = 90,
            FailureCount = 10,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(5),
            Errors = errors
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("Referenced parent record does not exist");
        output.Should().Contain("Candidate lookup fields: parentaccountid");
    }

    [Fact]
    public void Complete_ShowsMultipleFieldNames_ForMissingReferencePattern()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };

        var errors = new List<MigrationError>();
        for (var i = 0; i < 10; i++)
        {
            errors.Add(new MigrationError
            {
                EntityLogicalName = "account",
                Message = $"account With Id = {Guid.NewGuid()} Does Not Exist",
                Diagnostics = new List<BatchFailureDiagnostic>
                {
                    new()
                    {
                        FieldName = i % 2 == 0 ? "parentaccountid" : "primarycontactid",
                        ReferencedId = Guid.NewGuid(),
                        Pattern = "MISSING_PARENT"
                    }
                }
            });
        }

        var result = new MigrationResult
        {
            Success = false,
            SuccessCount = 90,
            FailureCount = 10,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(5),
            Errors = errors
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("parentaccountid");
        output.Should().Contain("primarycontactid");
    }

    [Fact]
    public void Complete_MixedFaults_OnlyNamesCandidateFieldsFromTheDisplayedPattern()
    {
        var errors = Enumerable.Range(0, 4).Select(_ => new MigrationError
        {
            ErrorCode = unchecked((int)0x80040217),
            Message = $"account With Id = {Guid.NewGuid()} Does Not Exist",
            Diagnostics = new[] { new BatchFailureDiagnostic { FieldName = "parentaccountid" } }
        }).Append(new MigrationError
        {
            ErrorCode = unchecked((int)0x80040220),
            Message = "Access denied",
            Diagnostics = new[] { new BatchFailureDiagnostic { FieldName = "ownerid" } }
        });

        var output = CompleteWithErrors(errors);

        output.Should().NotContain("ownerid");
        output.Should().Contain("Candidate lookup fields: parentaccountid");
    }

    [Fact]
    public void Complete_BareMissingReference_DoesNotSuggestSelfReference()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };

        var errors = Enumerable.Range(0, 10).Select(_ => new MigrationError
        {
            EntityLogicalName = "account",
            Message = $"account With Id = {Guid.NewGuid()} Does Not Exist"
        }).ToList();

        var result = new MigrationResult
        {
            Success = false,
            SuccessCount = 0,
            FailureCount = 10,
            RecordsProcessed = 10,
            Duration = TimeSpan.FromSeconds(5),
            Errors = errors
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().NotContain("self-referential lookups");
        output.Should().Contain("Referenced record does not exist");
    }

    #endregion

    #region Complete() — Error pattern and suggested fixes (#2058, #2125, #2129)

    private string CompleteWithErrors(IEnumerable<MigrationError> errors)
    {
        var list = errors.ToList();
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        reporter.Complete(new MigrationResult
        {
            Success = false,
            SuccessCount = 0,
            FailureCount = list.Count,
            RecordsProcessed = list.Count,
            Duration = TimeSpan.FromSeconds(1),
            Errors = list
        });
        return GetOutput();
    }

    [Fact]
    public void Complete_PrivilegeErrorNamingADuplicateRulePrivilege_IdentifiesCallerAndPrivilege()
    {
        var output = CompleteWithErrors(Enumerable.Range(0, 3).Select(_ => new MigrationError
        {
            EntityLogicalName = "duplicaterule",
            Message = $"Principal user (Id={Guid.NewGuid()}, type=8), is missing prvReadDuplicateRule privilege " +
                      $"(Id={Guid.NewGuid()}) on OTC=4414 for entity 'duplicaterule'."
        }));

        output.Should().Contain("Insufficient permissions");
        output.Should().Contain("effective caller").And.Contain("prvReadDuplicateRule");
        output.Should().NotContain("System Administrator").And.NotContain("service principal").And.NotContain("create/update");
        output.Should().NotContain("duplicate detected");
        output.Should().NotContain("--mode Update");
    }

    [Theory]
    [InlineData("SecLib::CheckPrivilege failed. PrivilegeName: prvReadContact", "prvReadContact")]
    [InlineData("Accès refusé.", "reported operation")]
    public void Complete_ReadOrUnspecifiedPrivilege_DoesNotAssumeAnIdentity(string message, string expected)
    {
        var output = CompleteWithErrors(new[]
        {
            new MigrationError { ErrorCode = unchecked((int)0x80040220), Message = message }
        });

        output.Should().Contain("effective caller").And.Contain(expected);
        output.Should().NotContain("System Administrator").And.NotContain("service principal").And.NotContain("create/update");
    }

    [Theory]
    [InlineData(unchecked((int)0x80040237))]
    [InlineData(unchecked((int)0x80040333))]
    [InlineData(unchecked((int)0x80060892))]
    public void Complete_DuplicateFault_DoesNotRecommendChangingWriteMode(int code)
    {
        var error = new MigrationError { ErrorCode = code, Message = "Un enregistrement existe déjà." };
        ErrorReportWriter.ClassifyError(error).Should().Be("DUPLICATE_RECORD");
        var output = CompleteWithErrors(new[] { error });

        output.Should().Contain("duplicate detected").And.Contain("alternate key");
        output.Should().NotContain("--mode").And.NotContain("Upsert");
    }

    [Theory]
    [InlineData("contact")]
    [InlineData("account")]
    [InlineData("Entity 'contact'")]
    [InlineData("Entity 'account'")]
    public void Complete_MissingLookup_DoesNotInferParentFromMessageFormat(string table)
    {
        var error = new MigrationError
        {
            EntityLogicalName = "contact",
            RecordId = Guid.NewGuid(),
            Message = $"{table} With Id = {Guid.NewGuid()} Does Not Exist",
            ErrorCode = unchecked((int)0x80040217)
        };

        ErrorReportWriter.ClassifyError(error).Should().Be("MISSING_REFERENCE");
        var output = CompleteWithErrors(new[] { error });
        output.Should().Contain("Referenced record").And.NotContain("parent").And.NotContain("self-referential");
    }

    [Fact]
    public void Complete_MissingTeam_DoesNotSuggestUserMapping()
    {
        var output = CompleteWithErrors(Enumerable.Range(0, 3).Select(_ => new MigrationError
        {
            EntityLogicalName = "account",
            ErrorCode = unchecked((int)0x80040217),
            Message = $"team With Id = {Guid.NewGuid()} Does Not Exist"
        }));

        output.Should().Contain("Referenced team does not exist");
        output.Should().NotContain("--strip-owner-fields");
        output.Should().Contain("team exists in the target");
        output.Should().NotContain("--user-mapping");
    }

    [Fact]
    public void Complete_MissingUser_StillSuggestsUserMapping()
    {
        var output = CompleteWithErrors(Enumerable.Range(0, 3).Select(_ => new MigrationError
        {
            EntityLogicalName = "account",
            Message = $"systemuser With Id = {Guid.NewGuid()} Does Not Exist"
        }));

        output.Should().Contain("Referenced systemuser");
        output.Should().Contain("--user-mapping");
    }

    [Fact]
    public void Complete_MissingTableWhoseNameContainsTeam_IsAMissingReference()
    {
        var output = CompleteWithErrors(Enumerable.Range(0, 3).Select(_ => new MigrationError
        {
            EntityLogicalName = "account",
            Message = $"Entity 'teamtemplate' With Id = {Guid.NewGuid()} Does Not Exist"
        }));

        output.Should().Contain("Referenced record does not exist");
        output.Should().NotContain("Referenced team");
        output.Should().NotContain("--user-mapping");
    }

    [Fact]
    public void Complete_UpdateOfARecordNotInTheTarget_IdentifiesTheTargetWithoutChangingMode()
    {
        // The importer assigns MISSING_RECORD to an Update whose own record does not exist (#2129).
        var id = Guid.NewGuid();
        var output = CompleteWithErrors(new[]
        {
            new MigrationError
            {
                EntityLogicalName = "contact",
                RecordId = id,
                ErrorCode = unchecked((int)0x80040217),
                Message = $"Entity 'contact' With Id = {id} Does Not Exist",
                Pattern = "MISSING_RECORD"
            }
        });

        output.Should().Contain("Record to update does not exist in target environment");
        output.Should().NotContain("--mode Upsert");
        output.Should().Contain("Verify the target ID");
        output.Should().NotContain("parent records");
        output.Should().NotContain("Referenced record does not exist");
    }

    [Fact]
    public void Complete_BatchMatesOfAMissingRecord_DoNotInferOtherOutcomes()
    {
        var output = CompleteWithErrors(Enumerable.Range(0, 5).Select(_ => new MigrationError
        {
            EntityLogicalName = "contact",
            Message = "Entity 'contact' With Id = 6b7c1e2a-0d3f-4b5c-9e8a-1f2a3b4c5d6e Does Not Exist",
            Pattern = "MISSING_RECORD_IN_BATCH"
        }));

        output.Should().Contain("names another input record").And.NotContain("batch failed");
        output.Should().NotContain("--mode Upsert");
        output.Should().NotContain("Unknown error pattern");
    }

    [Theory]
    [InlineData("You need permission from your manager to close this opportunity.", unchecked((int)0x80040265))]
    [InlineData("Only users with elevated privileges may change the status.", unchecked((int)0x80040265))]
    [InlineData("'roleprivileges' entity doesn't contain attribute with Name = 'privilegedepthmask'", unchecked((int)0x80040203))]
    [InlineData("The required field mapping is missing for this queue", null)]
    public void Complete_WordsAlone_GiveNoPatternAndNoAdvice(string message, int? code)
    {
        var output = CompleteWithErrors(Enumerable.Range(0, 3).Select(_ => new MigrationError
        {
            EntityLogicalName = "opportunity",
            ErrorCode = code,
            Message = message
        }));

        output.Should().NotContain("Error Pattern");
        output.Should().NotContain("Suggested fixes");
        output.Should().NotContain("Insufficient permissions");
        output.Should().Contain(message);
    }

    [Fact]
    public void Complete_HonoursTheAssignedPattern()
    {
        var output = CompleteWithErrors(new[]
        {
            new MigrationError
            {
                Message = "Import stopped after the records were written and before any deferred lookup, file upload, " +
                          "state or status change, duplicate rule publication or many-to-many association was applied.",
                Pattern = "UNRESOLVED_LOOKUP"
            }
        });

        output.Should().Contain("Deferred lookups could not be resolved");
        output.Should().NotContain("duplicate detected");
        output.Should().NotContain("--mode Update");
    }

    [Theory]
    [InlineData("Connection pool exhausted after 30s", "No connection was available from the connection pool")]
    [InlineData("CreateMultiple is not enabled on the entity msdyn_x", "The table does not support bulk operations")]
    public void Complete_PatternsOnlyTheReportHadBefore_HaveADescription(string message, string description)
    {
        var output = CompleteWithErrors(new[] { new MigrationError { Message = message } });

        output.Should().Contain(description);
        output.Should().NotContain("Unknown error pattern");
    }

    [Fact]
    public void Complete_UnrecognisedError_GetsNoPatternAndNoAdvice()
    {
        var output = CompleteWithErrors(new[]
        {
            new MigrationError { EntityLogicalName = "account", Message = "The duplicate detection job is still running" }
        });

        output.Should().NotContain("Error Pattern");
        output.Should().NotContain("Suggested fixes");
        output.Should().Contain("The duplicate detection job is still running");
    }

    #endregion

    #region Report() — Export Filter Feedback (#501)

    [Fact]
    public void Report_ExportWithFilter_ShowsFilteredSuffix()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Export" };

        reporter.Report(new ProgressEventArgs
        {
            Phase = MigrationPhase.Exporting,
            Entity = "customeraddress",
            Current = 100,
            Total = 100,
            FilterApplied = true,
            FilterDescription = "country eq 'US'"
        });

        var output = GetOutput();
        output.Should().Contain("[Export] customeraddress (filtered):");
    }

    [Fact]
    public void Report_ExportWithFilter_ShowsFilterDescription()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Export" };

        reporter.Report(new ProgressEventArgs
        {
            Phase = MigrationPhase.Exporting,
            Entity = "customeraddress",
            Current = 100,
            Total = 100,
            FilterApplied = true,
            FilterDescription = "country eq 'US', statecode eq '0'"
        });

        var output = GetOutput();
        output.Should().Contain("filter: country eq 'US', statecode eq '0'");
    }

    [Fact]
    public void Report_ExportWithoutFilter_NoFilteredSuffix()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Export" };

        reporter.Report(new ProgressEventArgs
        {
            Phase = MigrationPhase.Exporting,
            Entity = "account",
            Current = 50,
            Total = 100,
            FilterApplied = false
        });

        var output = GetOutput();
        output.Should().Contain("[Export] account:");
        output.Should().NotContain("(filtered)");
        output.Should().NotContain("filter:");
    }

    [Fact]
    public void Report_ExportFilterDescription_ShownOnlyOnFirstReport()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Export" };

        // First report for entity — should show filter description
        reporter.Report(new ProgressEventArgs
        {
            Phase = MigrationPhase.Exporting,
            Entity = "customeraddress",
            Current = 100,
            Total = 200,
            FilterApplied = true,
            FilterDescription = "country eq 'US'"
        });

        // Second report for same entity — should NOT show filter description again
        reporter.Report(new ProgressEventArgs
        {
            Phase = MigrationPhase.Exporting,
            Entity = "customeraddress",
            Current = 200,
            Total = 200,
            FilterApplied = true,
            FilterDescription = "country eq 'US'"
        });

        var output = GetOutput();
        // Filter description should appear exactly once
        var filterLines = output.Split('\n').Count(l => l.Contains("filter: country eq 'US'"));
        filterLines.Should().Be(1);
    }

    #endregion

    #region Complete() — Basic Output

    [Fact]
    public void Complete_ShowsSuccessMessage_WhenSuccessful()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SuccessCount = 100,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(10)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("Import succeeded.");
        output.Should().Contain("100 record(s)");
    }

    [Fact]
    public void Complete_CountsFailedLinksAsErrors()
    {
        new ConsoleProgressReporter { OperationName = "Import" }.Complete(new MigrationResult
        {
            Success = false, SuccessCount = 2, EntityFailureCount = 0, RelationshipsFailed = 1,
            Errors = new[] { new MigrationError { Phase = MigrationPhase.ProcessingRelationships, Message = "Link refused" } }
        });

        GetOutput().Should().Contain("    1 Error(s)").And.Contain("Link refused").And.NotContain("0 Error(s)");
    }

    [Fact]
    public void Complete_HandlerFailedForAWholeTable_SaysSoInsteadOfCountingRecords()
    {
        new ConsoleProgressReporter { OperationName = "Import" }.Complete(new MigrationResult
        {
            Success = false, SuccessCount = 4, FailureCount = 1,
            Errors = new[] { new MigrationError { Phase = MigrationPhase.ProcessingStateTransitions, EntityLogicalName = "duplicaterule", Message = "Handler failed" } }
        });

        GetOutput().Should().Contain("  duplicaterule: 1 error(s) for the whole table");
    }

    [Fact]
    public void Complete_ShowsErrorMessage_WhenFailed()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = false,
            SuccessCount = 90,
            FailureCount = 10,
            RecordsProcessed = 100,
            Duration = TimeSpan.FromSeconds(10)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("Import completed with errors.");
        output.Should().Contain("10 Error(s)");
    }

    [Fact]
    public void Complete_ShowsM2MBreakdown_WhenPresent()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = true,
            SuccessCount = 1100,
            RecordsProcessed = 1100,
            Duration = TimeSpan.FromSeconds(10),
            M2MCount = 100
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("1,000 entities + 100 M2M");
    }

    #endregion

    #region Complete() — records not attempted (#1944)

    [Fact]
    public void Complete_RecordsNotAttempted_AreShownApartFromImportedAndFailed()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = false,
            SourceRecordCount = 305,
            SuccessCount = 205,
            FailureCount = 0,
            NotAttemptedCount = 100,
            RecordsProcessed = 305,
            Duration = TimeSpan.FromSeconds(10)
        };

        reporter.Complete(result);

        var output = GetOutput();
        output.Should().Contain("Source: 305 | Imported: 205 | Failed: 0 | Not attempted: 100");
        output.Should().NotContain("unconfirmed");
    }

    [Fact]
    public void Complete_DeferredUpdatesNotAttempted_AreShown()
    {
        var reporter = new ConsoleProgressReporter { OperationName = "Import" };
        var result = new MigrationResult
        {
            Success = false,
            SourceRecordCount = 5,
            SuccessCount = 6,
            DeferredUpdatesNotAttempted = 3,
            RecordsProcessed = 9,
            Duration = TimeSpan.FromSeconds(1)
        };

        reporter.Complete(result);

        GetOutput().Should().Contain("3 deferred lookup update(s) not attempted.");
    }

    [Fact]
    public void JsonReporter_Complete_WritesNotAttemptedCounts()
    {
        using var writer = new StringWriter();
        var reporter = new JsonProgressReporter(writer) { OperationName = "Import" };

        reporter.Complete(new MigrationResult
        {
            Success = false,
            SuccessCount = 205,
            NotAttemptedCount = 100,
            DeferredUpdatesNotAttempted = 3,
            RecordsProcessed = 308,
            Duration = TimeSpan.FromSeconds(10)
        });

        using var json = System.Text.Json.JsonDocument.Parse(writer.ToString());
        json.RootElement.GetProperty("notAttemptedCount").GetInt32().Should().Be(100);
        json.RootElement.GetProperty("deferredUpdatesNotAttempted").GetInt32().Should().Be(3);
        json.RootElement.GetProperty("success").GetBoolean().Should().BeFalse();
    }

    #endregion
}
