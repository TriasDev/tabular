using System.Diagnostics;
using System.Text;

using TriasDev.Tabular.Csv;

using Xunit;

namespace TriasDev.Tabular.Tests.Csv;

/// <summary>
/// A value of several lines holding a record's worth of delimiters is told from a stray quote by what
/// its lines are: a stray quote swallows records, and records have the table's width (#215).
/// </summary>
public sealed class MultiLineValueTests
{
    private const string Header = "ID,Name,Description,Owner,Department\n";

    private const string Next = "2,Recruiting,Applicant tracking,HR,People\n";

    private static readonly string[] NextRow = ["2", "Recruiting", "Applicant tracking", "HR", "People"];

    private static (List<string[]> Rows, CursorDiagnostics Diagnostics) Read(string text, CsvCursorOptions? options = null)
    {
        using CsvCursor cursor = new(new MemoryStream(Encoding.UTF8.GetBytes(text), writable: false), "t.csv", options);
        List<string[]> rows = [];

        while (cursor.ReadRow(TestContext.Current.CancellationToken))
        {
            rows.Add([.. cursor.CurrentRow.ToArray().Select(c => c.AsText() ?? string.Empty)]);
        }

        return (rows, cursor.Diagnostics);
    }

    [Theory]
    [InlineData(',', "\n")]
    [InlineData(',', "\r\n")]
    [InlineData(',', "\r")]
    [InlineData(';', "\n")]
    [InlineData(';', "\r\n")]
    public void KeepsADescriptionOfSeveralLinesAndAFewDelimitersAsOneValue(char delimiter, string lineEnd)
    {
        string Spelled(string text) => text.Replace(',', delimiter).Replace("\n", lineEnd, StringComparison.Ordinal);

        const string Description = "Monthly run.\n\nNames, addresses, accounts, tax ids, numbers";

        (List<string[]> rows, CursorDiagnostics diagnostics) = Read(Spelled($"{Header}1,Payroll,\"{Description}\",HR,People\n{Next}"));

        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "Payroll", Spelled(Description), "HR", "People"], rows[1]);
        Assert.Equal(NextRow, rows[2]);
        Assert.True(diagnostics.IsClean);
    }

    [Fact]
    public void KeepsAValueInTheLastColumnWhoseLastLineIsNoRecord()
    {
        // The line the quote opened on is always full in the last column; the line it closed on, read as
        // a record, would hold six fields of five.
        (List<string[]> rows, CursorDiagnostics diagnostics) = Read($"{Header}1,Payroll,Run,HR,\"Contacts:\na, b, c, d, e, f\"\n{Next}");

        Assert.Equal([["ID", "Name", "Description", "Owner", "Department"], ["1", "Payroll", "Run", "HR", "Contacts:\na, b, c, d, e, f"], NextRow], rows);
        Assert.True(diagnostics.IsClean);
    }

    [Theory]
    [InlineData("1,Payroll,\"x, y, z\nmore, text, here\",HR,People\n")]
    [InlineData("1,Payroll,Run,HR,\"Contacts:\na, b, c, d, e\"\n")]
    [InlineData("1,Payroll,\"Intro\na, b, c, d, e\nend\",HR,People\n")]
    public void StillSplitsAValueWhoseLinesAreRecordsOfTheTablesWidth(string record)
    {
        // Nothing in the widths tells these from a stray quote, and a split is counted where a merge
        // would be silent.
        (List<string[]> rows, CursorDiagnostics diagnostics) = Read(Header + record + Next);

        Assert.True(rows.Count > 3);
        Assert.Equal(NextRow, rows[^1]);
        Assert.Equal(1, diagnostics.RecoveredStrayQuotes);
    }

    [Fact]
    public void ReadsTheRecordsAStrayQuoteOnAShortLineSwallowed()
    {
        // The line the quote opened on holds three fields of five, but the next one is a whole record.
        (List<string[]> rows, CursorDiagnostics diagnostics) = Read($"{Header}1,pipe,\"\n5,rod,x,Ulm,d\n2,hose,\",Koeln,b\n");

        Assert.Equal(4, rows.Count);
        Assert.Equal(["1", "pipe", "\""], rows[1]);
        Assert.Equal(["5", "rod", "x", "Ulm", "d"], rows[2]);
        Assert.Equal(["2", "hose", "\"", "Koeln", "b"], rows[3]);
        Assert.Equal(1, diagnostics.RecoveredStrayQuotes);
    }

    [Fact]
    public void ReadsTheRecordsBetweenStrayQuotesInDifferentColumns()
    {
        // Kept as one value the record would hold three fields of five, so it was none.
        (List<string[]> rows, CursorDiagnostics diagnostics) = Read($"{Header}1,\",x,Bonn,a\n2,hose,x,\",b\n");

        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "\"", "x", "Bonn", "a"], rows[1]);
        Assert.Equal(["2", "hose", "x", "\"", "b"], rows[2]);
        Assert.Equal(1, diagnostics.RecoveredStrayQuotes);
    }

    [Fact]
    public void KeepsTwoSuchValuesInOneRecord()
    {
        // The second is quoted and spans lines too, so finding the record's end means reading over it.
        const string First = "one\na, b, c, d, e, f";
        const string Second = "two, \"\"so called\"\"\n\ng, h, i, j, k, l, m";

        (List<string[]> rows, CursorDiagnostics diagnostics) = Read($"{Header}1,Payroll,\"{First}\",\"{Second}\",People\n{Next}");

        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "Payroll", First, Second.Replace("\"\"", "\"", StringComparison.Ordinal), "People"], rows[1]);
        Assert.Equal(NextRow, rows[2]);
        Assert.True(diagnostics.IsClean);
    }

    [Fact]
    public void KeepsSuchAValueAsTheFilesLastCharacters()
    {
        (List<string[]> rows, CursorDiagnostics diagnostics) = Read($"{Header}1,Payroll,Run,HR,\"Contacts:\na, b, c, d, e, f\"");

        Assert.Equal(2, rows.Count);
        Assert.Equal("Contacts:\na, b, c, d, e, f", rows[1][4]);
        Assert.True(diagnostics.IsClean);
    }

    [Fact]
    public void SplitsWhereTheRestOfTheRecordHoldsAQuoteThatIsNeverClosed()
    {
        // The rest of the line cannot be counted as a record, so the value is judged as it was before.
        (List<string[]> rows, CursorDiagnostics diagnostics) = Read($"{Header}1,Payroll,\"Intro\na, b, c, d, e, f\",\"open,People\n{Next}");

        Assert.Equal(NextRow, rows[^1]);
        Assert.Equal(1, diagnostics.RecoveredStrayQuotes);
    }

    [Fact]
    public void ReadsAValueAcrossTheReadBuffersEdge()
    {
        // The rest of the record is looked at and put back: wherever the buffer ends in it, nothing is
        // lost or read twice.
        const string Description = "Monthly run.\n\nNames, addresses, accounts, tax ids, numbers";
        string record = $"1,Payroll,\"{Description}\",HR,People\n";

        for (int pad = 0; pad <= record.Length; pad++)
        {
            string filler = new('x', (64 * 1024) - Header.Length - 5 - pad);
            (List<string[]> rows, CursorDiagnostics diagnostics) = Read($"{Header}{filler},,,,\n{record}{Next}");

            Assert.Equal(4, rows.Count);
            Assert.Equal(["1", "Payroll", Description, "HR", "People"], rows[2]);
            Assert.Equal(NextRow, rows[3]);
            Assert.True(diagnostics.IsClean);
        }
    }

    [Fact]
    public void LooksForTheRecordsEndOnceHoweverManySuchValuesItHolds()
    {
        // Every one of these fields asks where its record ends. Looked up for each, a record of a few
        // megabytes is read thousands of times over; the answer is the same for all of them.
        const int Columns = 1500;
        string value = "\"v\n" + new string(',', Columns) + "\"";
        string text = string.Join(',', Enumerable.Range(0, Columns).Select(i => $"c{i}")) + "\n"
            + string.Join(',', Enumerable.Repeat(value, Columns)) + "\n";

        Stopwatch watch = Stopwatch.StartNew();
        (List<string[]> rows, CursorDiagnostics diagnostics) = Read(text, new CsvCursorOptions { Delimiter = ',' });

        Assert.Equal(2, rows.Count);
        Assert.Equal(Columns, rows[1].Length);
        Assert.True(diagnostics.IsClean);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }
}
