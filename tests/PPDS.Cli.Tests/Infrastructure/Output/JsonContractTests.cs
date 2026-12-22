using System.Reflection;
using System.Text.RegularExpressions;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Output;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure.Output;

/// <summary>All JSON has one format, and all error codes one style (#1711).</summary>
public class JsonContractTests
{
    private static readonly Regex Dotted = new(@"^[A-Z][A-Za-z0-9]+\.[A-Z][A-Za-z0-9]+$");
    private static readonly string Commands = Path.Combine(PathHelpers.RepoRoot(), "src", "PPDS.Cli", "Commands");

    /// <summary>
    /// Files that turn an object into JSON for something other than JSON output, and how often: a file they write, text output
    /// that is the content of such a file, or a quoted name in a text. JSON output goes through <see cref="IOutputWriter"/>, which adds the envelope.
    /// </summary>
    private static readonly Dictionary<string, int> FileContent = new()
    {
        ["Data/LoadCommand.cs"] = 1,
        ["DeploymentSettings/GenerateCommand.cs"] = 1,
        ["DeploymentSettings/SyncCommand.cs"] = 1,
        ["EnvironmentVariables/ExportCommand.cs"] = 1,
        ["Metadata/MetadataDeletePreview.cs"] = 1,
    };

    [Fact]
    public void NoCommandWritesJsonItself()
    {
        var serializing = CommandFiles()
            .Select(file => (file.Name, Count: Regex.Matches(file.Source, @"\bJsonSerializer\s*\.\s*Serialize|\bUtf8JsonWriter\b|\.ToJsonString\(").Count))
            .Where(file => file.Count > 0)
            .ToDictionary(file => file.Name, file => file.Count);
        Assert.Equal(FileContent.OrderBy(pair => pair.Key), serializing.OrderBy(pair => pair.Key));

        var literals = CommandFiles().Where(file => Regex.IsMatch(file.Source, @"Write(Line)?\(\s*\$*(?:""\s*\{+\s*\\""|@\$?""\s*\{+\s*""""|""""""\s*\{)")).Select(file => file.Name);
        Assert.Empty(literals);
    }

    [Fact]
    public void EveryErrorCodeIsDotted()
    {
        var codes = Codes().ToList();
        Assert.True(codes.Count > 150, $"Found only {codes.Count} codes.");
        Assert.Empty(codes.Where(code => !Dotted.IsMatch(code.Value)).Select(code => $"{code.Name} = {code.Value}"));
    }

    [Fact]
    public void NoCommandNamesAnErrorCodeAsText()
    {
        // The code is the first argument of these, except in the WriteError helpers, where the options come first.
        // PpdsValidationException is not one of them: its first argument is the option.
        var named = new Regex(@"(?:StructuredError(?:\.Create)?|PpdsException|\bFail)\(\s*""|WriteError\(\s*\w+\s*,\s*""");
        Assert.Empty(CommandFiles().Where(file => named.IsMatch(file.Source)).Select(file => file.Name));
    }

    [Fact]
    public void TheUpgradeGuide_NamesOnlyCodesThatExist()
    {
        var guide = File.ReadAllText(Path.Combine(PathHelpers.RepoRoot(), "website", "docs", "guides", "upgrade-to-2.0.md"));
        var rows = Regex.Matches(guide, @"^\| `(?<old>[A-Z]+(?:_[A-Z]+)+)` \| `(?<now>[^`]+)` \|", RegexOptions.Multiline);
        var codes = Codes().Select(code => code.Value).ToHashSet();

        Assert.True(rows.Count > 25, $"Found only {rows.Count} rows.");
        Assert.Empty(rows.Select(row => row.Groups["now"].Value).Where(now => !codes.Contains(now)));
        Assert.Equal(rows.Count, rows.Select(row => row.Groups["old"].Value).Distinct().Count());
    }

    [Theory]
    [InlineData("src/PPDS.Cli/README.md")]
    [InlineData("skills/skills/ppds-core/references/error-codes.md")]
    public void TheDocuments_ShowTheCurrentVersion(string document)
    {
        var shown = Regex.Matches(File.ReadAllText(Path.Combine(PathHelpers.RepoRoot(), document)), @"""version"": ""(?<version>[^""]+)"",\s+""success""");
        Assert.NotEmpty(shown);
        Assert.All(shown, match => Assert.Equal(JsonOutputWriter.SchemaVersion, match.Groups["version"].Value));
    }

    private static IEnumerable<(string Name, string Source)> CommandFiles() =>
        Directory.GetFiles(Commands, "*.cs", SearchOption.AllDirectories)
            .Select(file => (Name: Path.GetRelativePath(Commands, file).Replace('\\', '/'), file))
            .Where(file => !file.Name.StartsWith("Serve/", StringComparison.Ordinal))
            .Select(file => (file.Name, File.ReadAllText(file.file)));

    /// <summary>The constants of every type that is called "...ErrorCodes", in every assembly of PPDS that the CLI loads.</summary>
    private static IEnumerable<(string Name, string Value)> Codes() =>
        new[]
            {
                typeof(ErrorCodes).Assembly,
                typeof(PPDS.Auth.Profiles.ProfileStore).Assembly,
                typeof(PPDS.Dataverse.Metadata.Authoring.MetadataErrorCodes).Assembly,
                typeof(PPDS.Migration.Import.ImportOptions).Assembly,
            }
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => (type.IsNested ? type.DeclaringType! : type).Name.EndsWith("ErrorCodes", StringComparison.Ordinal))
            .SelectMany(type => type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)
                .Where(field => field.IsLiteral && field.FieldType == typeof(string))
                .Select(field => ($"{type.Name}.{field.Name}", (string)field.GetRawConstantValue()!)));
}
