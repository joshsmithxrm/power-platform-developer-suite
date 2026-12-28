using System.Text;
using PPDS.Cli.Infrastructure;
using PPDS.Cli.Infrastructure.Errors;
using Xunit;

namespace PPDS.Cli.Tests.Infrastructure;

/// <summary>Text that a command stores is read exactly or refused, never with replacement characters (#2527).</summary>
[Trait("Category", "Unit")]
public class TextFileTests
{
    private const string Text = "Größe €\n漢字 😀";

    public static TheoryData<string, byte[]> Readable()
    {
        var data = new TheoryData<string, byte[]> { { "UTF-8", new UTF8Encoding(false).GetBytes(Text) } };
        foreach (var (name, encoding) in new (string, Encoding)[]
        {
            ("UTF-8 with a mark", new UTF8Encoding(true)), ("UTF-16", new UnicodeEncoding(false, true)),
            ("UTF-16 big-endian", new UnicodeEncoding(true, true)), ("UTF-32", new UTF32Encoding(false, true)),
        })
        {
            data.Add(name, [.. encoding.GetPreamble(), .. encoding.GetBytes(Text)]);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Readable))]
    public void TextIsReadExactlyAndWithoutTheMark(string name, byte[] bytes)
    {
        Assert.NotNull(name);
        Assert.Equal(Text, TextFile.Decode(bytes, "The file"));
    }

    [Fact]
    public void AnEmptyFileIsEmptyText() => Assert.Equal("", TextFile.Decode([], "The file"));

    [Theory]
    [InlineData(new byte[] { (byte)'a', (byte)'\n', (byte)'G', 0xF6 }, "UTF-8", 2)] // ö in Windows-1252
    [InlineData(new byte[] { (byte)'a', 0xE2, 0x82 }, "UTF-8", 1)] // € cut off
    [InlineData(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'a', 0x94 }, "UTF-8", 1)]
    [InlineData(new byte[] { 0xFF, 0xFE, (byte)'a', 0, 0x3D, 0xD8 }, "Unicode", 1)] // half of a surrogate pair
    public void DamagedTextIsRefused_NamingTheLine(byte[] bytes, string kind, int line)
    {
        var error = Assert.Throws<PpdsException>(() => TextFile.Decode(bytes, "The file 'form.xml'"));

        Assert.Equal(ErrorCodes.Validation.InvalidValue, error.ErrorCode);
        Assert.Equal($"The file 'form.xml' is not valid {kind} text (line {line}). Save it as UTF-8 and try again.", error.UserMessage);
    }
}
