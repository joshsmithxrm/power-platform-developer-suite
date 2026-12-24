using PPDS.Auth.Credentials;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Dataverse.Configuration;
using PPDS.Dataverse.Resilience;
using PPDS.Dataverse.Security;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Errors;

public class ExceptionMapperTests
{
    #region Map Tests

    [Fact]
    public void Map_AuthenticationException_ReturnsAuthCode()
    {
        var ex = new AuthenticationException("Auth failed");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Auth.InvalidCredentials, error.Code);
        Assert.Equal("Auth failed", error.Message);
    }

    [Fact]
    public void Map_AuthenticationException_WithErrorCode_UsesProvidedCode()
    {
        var ex = new AuthenticationException("Profile not found", ErrorCodes.Auth.ProfileNotFound);
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Auth.ProfileNotFound, error.Code);
    }

    [Theory]
    [InlineData(ErrorCodes.Auth.TokenCacheUnavailable)]
    [InlineData(ErrorCodes.Auth.InteractiveSignInBlocked)]
    [InlineData(ErrorCodes.Auth.WrongAccount)]
    public void MapWithExitCode_PreservesSignInFailureInsideConnectionError(string code)
    {
        var cause = new AuthenticationException("Sign-in needs attention", code);
        var connectionError = new DataverseConnectionException("test", "Connection failed", cause);

        var (error, exitCode) = ExceptionMapper.MapWithExitCode(connectionError);

        Assert.Equal(code, error.Code);
        Assert.Equal(cause.Message, error.Message);
        Assert.Equal(ExitCodes.AuthError, exitCode);
    }

    /// <summary>
    /// Without libsecret, a failed connection stays one, and every host gets the text that says what to install (#2547).
    /// </summary>
    [Theory]
    [InlineData(true, ErrorCodes.Connection.Failed, ExitCodes.ConnectionError)]
    [InlineData(false, ErrorCodes.Auth.CredentialStoreFailure, ExitCodes.AuthError)]
    public void AMissingKeyringLibrary_SaysWhatToInstall(bool whileConnecting, string code, int expectedExitCode)
    {
        Exception ex = new AuthenticationException("Install the package libsecret-1-0", ErrorCodes.Auth.CredentialStoreFailure,
            new DllNotFoundException("Unable to load shared library"));
        if (whileConnecting)
            ex = new DataverseConnectionException("test", ex.Message, ex);

        var (error, exitCode) = ExceptionMapper.MapWithExitCode(ex);

        Assert.Equal((code, "Install the package libsecret-1-0", expectedExitCode), (error.Code, error.Message, exitCode));
        Assert.Equal((code, error.Message), ExceptionMapper.ForClient(ex));
    }

    [Fact]
    public void Map_DataverseConnectionException_ReturnsConnectionFailed()
    {
        var innerEx = new Exception("Inner error");
        var ex = new DataverseConnectionException("TestConnection", "Unable to connect", innerEx);
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Connection.Failed, error.Code);
        Assert.Equal("TestConnection", error.Target);
    }

    [Fact]
    public void Map_ServiceProtectionException_ReturnsThrottled()
    {
        var ex = new ServiceProtectionException("TestConnection", TimeSpan.FromSeconds(60), 429);
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Connection.Throttled, error.Code);
        Assert.Equal("TestConnection", error.Target);
    }

    [Fact]
    public void Map_TimeoutException_ReturnsTimeout()
    {
        var ex = new TimeoutException("Operation timed out");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Connection.Timeout, error.Code);
    }

    [Fact]
    public void Map_FileNotFoundException_ReturnsFileNotFound()
    {
        var ex = new FileNotFoundException("File not found", "schema.xml");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Validation.FileNotFound, error.Code);
        Assert.Equal("schema.xml", error.Target);
    }

    [Fact]
    public void Map_DirectoryNotFoundException_ReturnsDirectoryNotFound()
    {
        var ex = new DirectoryNotFoundException("Directory not found");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Validation.DirectoryNotFound, error.Code);
    }

    [Fact]
    public void Map_ConfigurationException_ReturnsInvalidValue()
    {
        var ex = new ConfigurationException("TestConnection", "ConnectionString", "Invalid config");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.Code);
        Assert.Equal("ConnectionString", error.Target);
    }

    [Fact]
    public async Task MapWithExitCode_ArchiveValueFormatException_ReturnsArchiveValueInvalid()
    {
        // #1943: a data archive value that is not in its column type's format, raised by the real reader.
        var stream = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("data_schema.xml").Open()))
            {
                writer.Write(@"<entities><entity name=""account"" displayname=""Account""><fields><field name=""revenue"" type=""money"" displayname=""Revenue"" /></fields></entity></entities>");
            }

            using (var writer = new StreamWriter(archive.CreateEntry("data.xml").Open()))
            {
                writer.Write(@"<entities><entity name=""account""><records><record id=""11111111-1111-1111-1111-111111111111""><field name=""revenue"" value=""1,5"" /></record></records></entity></entities>");
            }
        }

        stream.Position = 0;
        var reader = new PPDS.Migration.Formats.CmtDataReader(new PPDS.Migration.Formats.CmtSchemaReader());
        var ex = await Assert.ThrowsAsync<PPDS.Migration.Formats.ArchiveValueFormatException>(() => reader.ReadAsync(stream));

        var (error, exitCode) = ExceptionMapper.MapWithExitCode(ex);

        Assert.Equal(ErrorCodes.Validation.ArchiveValueInvalid, error.Code);
        Assert.Equal("Validation.ArchiveValueInvalid", error.Code);
        Assert.Equal("revenue", error.Target);
        Assert.Equal(ExitCodes.InvalidArguments, exitCode);
        Assert.DoesNotContain("11111111-1111-1111-1111-111111111111", error.Message);
    }

    [Fact]
    public void Map_ArgumentNullException_ReturnsRequiredField()
    {
        var ex = new ArgumentNullException("schema");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Validation.RequiredField, error.Code);
        Assert.Equal("schema", error.Target);
    }

    [Fact]
    public void Map_ArgumentException_ReturnsInvalidValue()
    {
        var ex = new ArgumentException("Invalid value", "batchSize");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.Code);
        Assert.Equal("batchSize", error.Target);
    }

    [Fact]
    public void Map_OperationCanceledException_ReturnsCancelled()
    {
        var ex = new OperationCanceledException();
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Operation.Cancelled, error.Code);
    }

    [Fact]
    public void Map_InvalidOperationException_ReturnsInternal()
    {
        var ex = new InvalidOperationException("Something went wrong");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Operation.Internal, error.Code);
    }

    [Fact]
    public void Map_NotSupportedException_ReturnsNotSupported()
    {
        var ex = new NotSupportedException("Not supported");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Operation.NotSupported, error.Code);
    }

    [Fact]
    public void Map_UnknownException_ReturnsInternal()
    {
        var ex = new Exception("Unknown error");
        var error = ExceptionMapper.Map(ex);

        Assert.Equal(ErrorCodes.Operation.Internal, error.Code);
    }

    [Fact]
    public void Map_WithContext_IncludesContextInDetails()
    {
        var ex = new Exception("Test error");
        var error = ExceptionMapper.Map(ex, context: "importing records", debug: true);

        Assert.NotNull(error.Details);
        Assert.Contains("importing records", error.Details);
    }

    #endregion

    #region ToExitCode Tests

    [Fact]
    public void ToExitCode_AuthenticationException_ReturnsAuthError()
    {
        var ex = new AuthenticationException("Auth failed");
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.AuthError, code);
    }

    [Fact]
    public void ToExitCode_DataverseConnectionException_ReturnsConnectionError()
    {
        var ex = new DataverseConnectionException("Connection failed");
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.ConnectionError, code);
    }

    [Fact]
    public void ToExitCode_ServiceProtectionException_ReturnsConnectionError()
    {
        var ex = new ServiceProtectionException("Throttled");
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.ConnectionError, code);
    }

    [Fact]
    public void ToExitCode_TimeoutException_ReturnsConnectionError()
    {
        var ex = new TimeoutException();
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.ConnectionError, code);
    }

    [Fact]
    public void ToExitCode_FileNotFoundException_ReturnsNotFoundError()
    {
        var ex = new FileNotFoundException();
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.NotFoundError, code);
    }

    [Fact]
    public void ToExitCode_DirectoryNotFoundException_ReturnsNotFoundError()
    {
        var ex = new DirectoryNotFoundException();
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.NotFoundError, code);
    }

    [Fact]
    public void ToExitCode_ArgumentException_ReturnsInvalidArguments()
    {
        var ex = new ArgumentException("Invalid");
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.InvalidArguments, code);
    }

    [Fact]
    public void ToExitCode_ConfigurationException_ReturnsInvalidArguments()
    {
        var ex = new ConfigurationException("Invalid config");
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.InvalidArguments, code);
    }

    [Fact]
    public void ToExitCode_OperationCanceledException_ReturnsFailure()
    {
        var ex = new OperationCanceledException();
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.Failure, code);
    }

    [Fact]
    public void ToExitCode_UnknownException_ReturnsFailure()
    {
        var ex = new Exception("Unknown");
        var code = ExceptionMapper.ToExitCode(ex);

        Assert.Equal(ExitCodes.Failure, code);
    }

    #endregion

    #region MapWithExitCode Tests

    [Fact]
    public void MapWithExitCode_ReturnsBothErrorAndCode()
    {
        var ex = new FileNotFoundException("Not found", "test.xml");
        var (error, exitCode) = ExceptionMapper.MapWithExitCode(ex);

        Assert.Equal(ErrorCodes.Validation.FileNotFound, error.Code);
        Assert.Equal("test.xml", error.Target);
        Assert.Equal(ExitCodes.NotFoundError, exitCode);
    }

    #endregion
}
