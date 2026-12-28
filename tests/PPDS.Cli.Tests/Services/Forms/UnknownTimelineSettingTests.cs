using System.CommandLine;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.DependencyInjection;
using PPDS.Cli.Commands.Forms;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using PPDS.Cli.Infrastructure.Progress;
using PPDS.Cli.Services.Forms;
using PPDS.Cli.Tests.TestHelpers;
using Xunit;

namespace PPDS.Cli.Tests.Services.Forms;

/// <summary>
/// A Timeline setting that the bundled schema does not know gives a warning; everything else is refused as before (#2639).
/// </summary>
[Collection(nameof(ConsoleCaptureCollection))]
[Trait("Category", "Unit")]
public sealed class UnknownTimelineSettingTests
{
    private const string Unknown = "UClientAgentTestSetting";
    private const string UnknownXml = "<" + Unknown + ">{\"a\":\"x &amp; &lt;y&gt;\"}</" + Unknown + ">";

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(6)]
    public void UnknownSetting_AtAnyPosition_WarnsAndLeavesTheDocumentAlone(int position)
    {
        var doc = XDocument.Parse(TimelineFormFixture.Xml);
        var settings = Parameters(doc).Elements().ToList();
        settings.Insert(position, XElement.Parse(UnknownXml));
        Parameters(doc).ReplaceNodes(settings);
        var before = new XDocument(doc);

        var warning = Assert.Single(FormXmlValidator.Validate(doc));

        Assert.Contains($"'{Unknown}'", warning);
        Assert.DoesNotContain("did you mean", warning);
        Assert.True(XNode.DeepEquals(before, doc));
    }

    [Fact]
    public void UnknownSettings_AreNamedOnceEach_AlsoWhenNoKnownSettingIsThere()
    {
        var doc = XDocument.Parse(TimelineFormFixture.Xml);
        Parameters(doc).ReplaceNodes(new XElement("UClientFirst"), new XElement("UClientSecond", new XElement("nested")), new XElement("UClientFirst"));

        var warnings = FormXmlValidator.Validate(doc);

        Assert.Collection(warnings, w => Assert.Contains("'UClientFirst'", w), w => Assert.Contains("'UClientSecond'", w));
    }

    [Theory]
    [InlineData("UClientRecordsPerPage", "UClientRecordPerPage")]
    [InlineData("uclientmodules", "UClientModules")]
    public void MisspelledSetting_NamesTheKnownOne(string typed, string known)
    {
        var doc = XDocument.Parse(TimelineFormFixture.Xml);
        Parameters(doc).Add(new XElement(typed));

        Assert.Contains($"'{typed}' (did you mean '{known}'?)", Assert.Single(FormXmlValidator.Validate(doc)));
    }

    [Fact]
    public void KnownForm_HasNoWarnings()
        => Assert.Empty(FormXmlValidator.Validate(XDocument.Parse(TimelineFormFixture.Xml)));

    [Theory]
    [InlineData("UClientEnableSearch")]
    [InlineData("UClientOpenActivityUsing")]
    [InlineData("UClientExpandRecord")]
    [InlineData("UClientEnableWhatsNewFilter")]
    [InlineData("UClientShowPersona")]
    [InlineData("UClientShowOnNewTabForMobile")]
    [InlineData("UClientNotesConfigurationJSON")]
    public void SettingThatOnlyMicrosoftsPublishedSchemaLacks_HasNoWarning(string name)
    {
        var doc = XDocument.Parse(TimelineFormFixture.Xml);
        Parameters(doc).Add(new XElement(name, "any value"));

        Assert.Empty(FormXmlValidator.Validate(doc));
    }

    [Theory]
    [InlineData("wrong-value", "UClientShowFilterPane")]
    [InlineData("setting-of-another-control", "AutoResolve")]
    [InlineData("namespaced", Unknown)]
    [InlineData("other-control", "UClientOther")]
    [InlineData("other-place", "bogusElement")]
    [InlineData("repeated-id", "66666666-6666-6666-6666-666666666666")]
    public void OtherErrors_BesideAnUnknownSetting_AreStillRefused(string variant, string named)
    {
        var doc = XDocument.Parse(TimelineFormFixture.Xml);
        Parameters(doc).AddFirst(XElement.Parse(UnknownXml));
        Assert.Single(FormXmlValidator.Validate(doc)); // Only the change below is refused.
        switch (variant)
        {
            case "wrong-value": doc.Descendants("UClientShowFilterPane").Single().Value = "not-a-boolean"; break;
            case "setting-of-another-control": Parameters(doc).Add(new XElement("AutoResolve", "true")); break;
            case "namespaced": Parameters(doc).Add(new XElement(XName.Get(Unknown, "urn:other"))); break;
            case "other-control": doc.Descendants("control").First().Add(new XElement("parameters", new XElement("UClientOther"))); break;
            case "other-place": doc.Descendants("columns").Single().Add(new XElement("bogusElement")); break;
            case "repeated-id": doc.Descendants("cell").Last().SetAttributeValue("id", "{66666666-6666-6666-6666-666666666666}"); break;
        }

        var error = Assert.Throws<PpdsValidationException>(() => FormXmlValidator.Validate(doc));

        Assert.Equal(variant == "repeated-id" ? FormErrorCodes.DuplicateGuid : FormErrorCodes.InvalidFormXml, error.ErrorCode);
        Assert.Contains(named, error.Message);
    }

    [Theory]
    [InlineData("add-tab", true)]
    [InlineData("update-tab", true)]
    [InlineData("add-section", true)]
    [InlineData("update-section", true)]
    [InlineData("remove-field", true)]
    [InlineData("add-field", true)]
    [InlineData("add-field-present", false)]
    [InlineData("reorder", false)]
    [InlineData("repair-dry-run", false)]
    public async Task EditingAnotherPart_WarnsOnce_AndKeepsTheSetting(string operation, bool writes)
    {
        var h = new FormFieldBindingHarness(originalXml: FormWithUnknownSetting());
        var reporter = new WarningRecorder();
        var service = h.Service;

        await (operation switch
        {
            "add-tab" => service.AddTabAsync(new("account", "Fixture", "Other"), reporter),
            "update-tab" => service.UpdateTabAsync(new("account", "Fixture", "My Tab", Visible: false), reporter),
            "add-section" => service.AddSectionAsync(new("account", "Fixture", "My Tab", "Other"), reporter),
            "update-section" => service.UpdateSectionAsync(new("account", "Fixture", "General", Visible: false), reporter),
            "remove-field" => service.RemoveFieldAsync(new("account", "Fixture", "name"), reporter),
            "add-field" => service.AddFieldAsync(new("account", "Fixture", "General", ["telephone1"]), reporter),
            "add-field-present" => service.AddFieldAsync(new("account", "Fixture", "General", ["name"]), reporter),
            "reorder" => service.ReorderFieldsStrictAsync(new("account", "Fixture", "General", ["name"]), reporter),
            "repair-dry-run" => (Task)service.RepairBindingsAsync(new("account", "Fixture", DryRun: true), reporter),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        });

        Assert.Contains($"'{Unknown}'", Assert.Single(reporter.Warnings));
        if (writes)
            Assert.True(XNode.DeepEquals(XElement.Parse(UnknownXml), h.WrittenDocument().Descendants(Unknown).Single()));
        else
            h.AssertNoWrites();
    }

    [Theory]
    [InlineData(true, "Json")]
    [InlineData(true, "Text")]
    [InlineData(false, "Json")]
    public async Task SetXml_WritesTheFileUnchanged_AndWarnsOnStderrAndInJson(bool unknown, string format)
    {
        var xml = unknown ? FormWithUnknownSetting() : TimelineFormFixture.Xml;
        var h = new ControlTypeHarness(xml);
        var path = Path.Combine(Path.GetTempPath(), "forms-unknown-" + Guid.NewGuid().ToString("N") + ".xml");
        var previousOut = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var diagnostics = new StringWriter();
        try
        {
            await File.WriteAllTextAsync(path, xml);
            Console.SetOut(output);
            Console.SetError(diagnostics);
            var command = SetXmlCommand.Create((_, _, _, _) => Task.FromResult(h.Provider()))
                .Parse(["--entity", "account", "--form", ControlTypeHarness.FormId.ToString(), "--xml", path, "--output-format", format]);
            Assert.Empty(command.Errors);
            Assert.Equal(ExitCodes.Success, await command.InvokeAsync());
        }
        finally
        {
            Console.SetOut(previousOut);
            Console.SetError(previousError);
            File.Delete(path);
        }

        Assert.Equal(xml, Assert.Single(h.Writes).GetAttributeValue<string>("formxml"));
        Assert.Equal(unknown, diagnostics.ToString().Contains($"Warning: PPDS does not know the Timeline setting '{Unknown}'"));
        if (format == "Text")
        {
            Assert.Empty(output.ToString());
            return;
        }

        using var json = JsonDocument.Parse(output.ToString());
        Assert.True(json.RootElement.GetProperty("success").GetBoolean());
        var hasWarnings = json.RootElement.GetProperty("data").TryGetProperty("warnings", out var warnings);
        Assert.Equal(unknown, hasWarnings);
        if (unknown)
            Assert.Contains(Unknown, Assert.Single(warnings.EnumerateArray()).GetString());
    }

    private static XElement Parameters(XDocument doc) => doc.Descendants("parameters").Single();

    private static string FormWithUnknownSetting()
        => TimelineFormFixture.Xml.Replace("</parameters>", UnknownXml + "</parameters>");

    private sealed class WarningRecorder : IProgressReporter
    {
        internal List<string> Warnings { get; } = [];
        public void ReportWarning(string message) => Warnings.Add(message);
        public void ReportProgress(ProgressSnapshot snapshot) { }
        public void ReportPhase(string phase, string? detail = null) { }
        public void ReportInfo(string message) { }
    }
}
