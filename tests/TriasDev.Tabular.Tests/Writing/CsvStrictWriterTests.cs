using System.Text;

using TriasDev.Tabular.Tests.Fixtures;

using Xunit;

namespace TriasDev.Tabular.Tests.Writing;

/// <summary>
/// <see cref="CsvWriterOptions.QuoteMode"/> <see cref="CsvQuoteMode.Strict"/> writes the texts the default
/// writer refuses, and a strict import reads them back unchanged (#215).
/// </summary>
public sealed class CsvStrictWriterTests
{
    private static readonly string[] Headers = ["ID", "Name", "Description", "Owner", "Department"];

    private static readonly CsvWriterOptions Strict = new() { QuoteMode = CsvQuoteMode.Strict };

    private static readonly TabularOpenOptions ReadStrictly = new() { Csv = new CsvCursorOptions { QuoteMode = CsvQuoteMode.Strict } };

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>What the default writer refuses, by the column it stands in.</summary>
    public static TheoryData<int, string> Refused => new()
    {
        { 2, "x, y, z\nmore, text, here" },
        { 4, "Contacts:\na, b, c, d, e" },
        { 2, "Intro\r\na, b, c, d, e\r\nend" },
        { 1, string.Join('\n', Enumerable.Range(1, 102).Select(i => $"line {i}")) },
        { 0, string.Join("\r\n", Enumerable.Range(1, 500).Select(i => $"{i}, \"b\", c, d, e")) },
    };

    private static async Task<byte[]> Write(TabularFormat format, CsvWriterOptions csv, IReadOnlyList<string> headers, params string[][] rows)
    {
        WriteTarget target = new();

        await using (TabularWriter writer = TabularWriter.Create(target, format, new TabularWriterOptions { Csv = csv }))
        {
            writer.BeginSheet("data", [.. headers.Select(h => new WriteColumn(h))]);

            foreach (string[] row in rows)
            {
                writer.BeginRow();

                foreach (string value in row)
                {
                    writer.Write(value);
                }

                writer.EndRow();
            }

            await writer.CompleteAsync(Token);
        }

        return target.ToArray();
    }

    private static List<string?[]> Read(byte[] file, string name)
    {
        using ITabularCursor cursor = TabularFile.Open(new MemoryStream(file), name, ReadStrictly, Token);
        Assert.True(cursor.MoveToSheet(0, Token));
        List<string?[]> rows = [];

        while (cursor.ReadRow(Token))
        {
            rows.Add([.. cursor.CurrentRow.ToArray().Select(cell => cell.AsText())]);
        }

        Assert.True(cursor.Diagnostics.IsClean);
        return rows;
    }

    private static string[] Row(int column, string value) => [.. Headers.Select((_, i) => i == column ? value : $"v{i}")];

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task WritesWhatTheDefaultWriterRefusesAndAStrictReadReturnsIt(int column, string value)
    {
        string[][] rows = [Row(column, value), ["w0", "w1", "w2", "w3", "w4"]];

        TabularWriteException refused = await Assert.ThrowsAsync<TabularWriteException>(() => Write(TabularFormat.Csv, CsvWriterOptions.Default, Headers, rows));
        Assert.Contains(refused.Code, new[] { ErrorCodes.Write.AmbiguousLineBreaks, ErrorCodes.Write.TooManyLines });

        Assert.Equal([Headers, .. rows], Read(await Write(TabularFormat.Csv, Strict, Headers, rows), "t.csv"));
        Assert.Equal([Headers, .. rows], Read(await Write(TabularFormat.Zip, Strict, Headers, rows), "t.zip"));
    }

    [Fact]
    public async Task WritesAHeaderOfMoreLinesThanTheDefaultReaderKeeps()
    {
        string header = string.Join('\n', Enumerable.Repeat("h", 150));

        Assert.Equal([[header, "b"], ["1", "2"]], Read(await Write(TabularFormat.Csv, Strict, [header, "b"], ["1", "2"]), "t.csv"));
    }

    [Fact]
    public async Task WritesTheSameBytesAsTheDefaultWriterWhereThatRefusesNothing()
    {
        string[] row = ["1", "Payroll, \"monthly\"", "Monthly run.\n\nNames, addresses, accounts, tax ids, numbers", " HR ", "a;b"];

        Assert.Equal(await Write(TabularFormat.Csv, CsvWriterOptions.Default, Headers, row), await Write(TabularFormat.Csv, Strict, Headers, row));
    }

    [Fact]
    public async Task StillRefusesTextLongerThanTheReaderReads()
    {
        string tooLong = new('x', CsvCursorOptions.Default.MaxFieldChars + 1);

        TabularWriteException refused = await Assert.ThrowsAsync<TabularWriteException>(() => Write(TabularFormat.Csv, Strict, ["v"], [tooLong]));

        Assert.Equal(ErrorCodes.Write.TextTooLong, refused.Code);
    }

    [Fact]
    public void RefusesAQuoteModeThatIsNone()
    {
        ArgumentOutOfRangeException refused = Assert.Throws<ArgumentOutOfRangeException>(() => TabularWriter.Create(
            new WriteTarget(), TabularFormat.Csv, new TabularWriterOptions { Csv = new CsvWriterOptions { QuoteMode = (CsvQuoteMode)7 } }));

        Assert.Equal(nameof(CsvWriterOptions.QuoteMode), refused.ParamName);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(';')]
    [InlineData('\t')]
    [InlineData('|')]
    public async Task RefusesNoTextAndReadsItBackWhateverItsLinesAre(char? delimiter)
    {
        // The dialect is left to the reader to find, as an import does.
        string[] pieces = [",", ",", ";", "\t", "|", "\n", "\r\n", "\r", "\"", "x", "ä", " "];
        Random random = new(215);

        for (int i = 0; i < 300; i++)
        {
            int columns = random.Next(1, 9);
            string[] headers = [.. Enumerable.Range(0, columns).Select(c => $"c{c}")];
            string[][] rows =
            [
                .. Enumerable.Range(0, 4).Select(_ => headers.Select(_ => random.Next(3) == 0
                    ? "a" + string.Concat(Enumerable.Range(0, random.Next(0, 40)).Select(_ => pieces[random.Next(pieces.Length)])) + "z"
                    : "v").ToArray()),
            ];

            byte[] file = await Write(TabularFormat.Csv, Strict with { Delimiter = delimiter }, headers, rows);
            List<string?[]> read = Read(file, "t.csv");

            Assert.True(
                read.Count == rows.Length + 1 && rows.Zip(read.Skip(1)).All(pair => pair.First.SequenceEqual(pair.Second)),
                $"case {i}: {Encoding.UTF8.GetString(file)}");
        }
    }
}
