using System.Buffers;

namespace TriasDev.Tabular.Csv;

/// <summary>
/// Writes csv: a row is formatted into a reused character buffer and encoded as UTF-8 into the
/// spill buffer when it ends.
/// </summary>
/// <remarks>
/// RFC 4180: a field holding a delimiter the reader could detect, a quote or a line break is quoted,
/// its quotes doubled — numbers and dates included, whose decimal comma would otherwise count as one;
/// every record ends in CR LF. Nothing is allocated per row — the buffer is reused, and numbers and
/// dates are formatted straight into it.
/// </remarks>
internal sealed class CsvSheetWriter : ISheetWriter
{
    /// <summary>A formatted number or date this short is copied on the stack when it has to be quoted.</summary>
    private const int FormattedOnStack = 128;

    /// <summary>The line breaks one quoted field may hold before the reader takes its quote for a stray one.</summary>
    private static readonly int MaxLineBreaks = CsvCursorOptions.Default.MaxQuotedFieldLines;

    /// <summary>The longest field the reader reads.</summary>
    private static readonly int MaxFieldChars = CsvCursorOptions.Default.MaxFieldChars;

    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// What makes a field quoted: a quote, a line break, and every delimiter the reader may detect —
    /// not only the one written. The reader picks the delimiter from the file's lines, so a candidate
    /// left unquoted in every row (a column of German decimals, of <c>a;b</c>) can be taken for it.
    /// </summary>
    private static readonly SearchValues<char> NeedsQuotes = SearchValues.Create(",;\t|\"\r\n");

    private static readonly SearchValues<char> LineBreaks = SearchValues.Create("\r\n");

    private readonly IBufferWriter<byte> _out;
    private readonly CsvFormat _format;
    private int _columnCount;
    private readonly RowText _row = new();
    private bool _firstCell = true;

    public CsvSheetWriter(IBufferWriter<byte> output, CsvFormat format)
    {
        _out = output;
        _format = format;
    }

    /// <summary>Nothing to release: the buffer belongs to the caller.</summary>
    public void Dispose()
    {
    }

    // Csv has no row limit of its own, but the reader numbers rows as an int, the header row 1: a row
    // past int.MaxValue would not read back, so the writer refuses it (write.too-many-rows).
    public int MaxRows => int.MaxValue;

    public bool AllowsSeveralSheets => false;

    public bool NamesSheets => false;

    public string? NameProblem(string name) => null;

    /// <summary>The row buffer's current size, for the test that a huge row does not keep it.</summary>
    internal int RowBufferLength => _row.Capacity;

    public void BeginSheet(string name, ReadOnlySpan<WriteColumn> columns, SheetOptions options)
    {
        _columnCount = columns.Length;

        if (_format.ByteOrderMark)
        {
            _out.Write(Utf8Bom);
        }
    }

    public void BeginRow(int level)
    {
        _row.Clear();
        _firstCell = true;
    }

    public string? WriteHeader(string value, int style) => WriteField(value, guard: false, column: -1);

    public string? WriteText(string value, int column, int style)
    {
        bool guard = _format.FormulaGuard && value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r';
        return WriteField(value, guard, column);
    }

    /// <summary>Writes a text field; <paramref name="column"/> is negative for a header.</summary>
    private string? WriteField(ReadOnlySpan<char> text, bool guard, int column)
    {
        if (text.Length + (guard ? 1 : 0) > MaxFieldChars)
        {
            return ErrorCodes.Write.TextTooLong;
        }

        bool quoted = text.IndexOfAny(NeedsQuotes) >= 0;

        // A strict reader takes a quoted field as it stands, so there is nothing to judge for one.
        if (quoted && !_format.StrictQuotes && text.IndexOfAny(LineBreaks) is var firstBreak and >= 0)
        {
            if (CountLineBreaks(text[firstBreak..]) > MaxLineBreaks)
            {
                return ErrorCodes.Write.TooManyLines;
            }

            // The reader learns the record's width from the header, so the header itself is never judged.
            if (column >= 0 && ReadAsStrayQuote(text, firstBreak, column))
            {
                return ErrorCodes.Write.AmbiguousLineBreaks;
            }
        }

        Separate();

        if (!quoted)
        {
            if (guard)
            {
                _row.Append('\'');
            }

            _row.Append(text);
            return null;
        }

        AppendQuoted(text, guard);
        return null;
    }

    /// <summary>
    /// Whether the reader would take this quoted field's opening quote for a stray one and split the
    /// field into records — <see cref="CsvCursor"/>'s rule, mirrored exactly.
    /// </summary>
    /// <remarks>
    /// In a table of five columns or more the reader measures the field's lines by the record's width. It
    /// splits the field when a line in its middle is as wide as a record, or when both the line the
    /// field opens on and the line it closes on are — unless the opening line, read with the quote as
    /// stray, would hold more fields than a record. A record written here always has the sheet's width,
    /// so the closing line is a whole record exactly when the text holds as many delimiters on it as
    /// there are cells before this one, and nothing after this cell has to be known.
    /// </remarks>
    private bool ReadAsStrayQuote(ReadOnlySpan<char> text, int firstBreak, int column)
    {
        if (_columnCount < 5)
        {
            return false;
        }

        int firstLineFields = column + text[..firstBreak].Count(_format.Delimiter) + 1;

        if (firstLineFields > _columnCount)
        {
            return false;
        }

        ReadOnlySpan<char> rest = text[(firstBreak + 1)..];

        // A carriage return and its line feed are one break: taken as two, they put an empty line
        // between them, which is never as wide as a record.
        while (rest.IndexOfAny(LineBreaks) is var lineBreak and >= 0)
        {
            if (rest[..lineBreak].Count(_format.Delimiter) == _columnCount - 1)
            {
                return true;
            }

            rest = rest[(lineBreak + 1)..];
        }

        return firstLineFields == _columnCount && rest.Count(_format.Delimiter) == column;
    }

    /// <summary>Line breaks as the reader counts them: a line feed, or a carriage return not followed by one.</summary>
    private static int CountLineBreaks(ReadOnlySpan<char> text)
    {
        int count = 0;

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\n' || (text[i] == '\r' && (i + 1 == text.Length || text[i + 1] != '\n')))
            {
                count++;
            }
        }

        return count;
    }

    public string? WriteLong(long value, int style)
    {
        Separate();
        AppendFormatted(value, default);
        return null;
    }

    public string? WriteDecimal(decimal value, int style)
    {
        Separate();
        AppendFormatted(value, default);
        return null;
    }

    public string? WriteDouble(double value, int style)
    {
        Separate();
        AppendFormatted(value, "R");
        return null;
    }

    public string? WriteDate(DateTime value, bool hasTime, int style)
    {
        // The import's date reader refuses year 1 — it cannot tell it from a date with no year.
        if (value.Year == 1)
        {
            return ErrorCodes.Write.DateOutOfRange;
        }

        Separate();
        AppendFormatted(value, hasTime ? _format.DateTimeFormat : _format.DateFormat);
        return null;
    }

    public void WriteBoolean(bool value, int style)
    {
        Separate();
        _row.Append(value ? "true" : "false");
    }

    public int MaxMerges => int.MaxValue;

    public void Merge(int rows, int columns)
    {
    }

    public void WriteCovered() => Separate();

    public void WriteEmpty(int style) => Separate();

    public void EndRow()
    {
        _row.Append("\r\n");
        _row.WriteUtf8To(_out);
        _row.Clear();
    }

    public void Complete()
    {
        // A csv file ends with its last record.
    }

    private void Separate()
    {
        if (!_firstCell)
        {
            _row.Append(_format.Delimiter);
        }

        _firstCell = false;
    }

    /// <summary>
    /// Formats a value straight into the row buffer, growing it until the value fits, and quotes it
    /// when it holds a character that needs quoting — a culture's decimal comma.
    /// </summary>
    private void AppendFormatted<T>(T value, ReadOnlySpan<char> format)
        where T : ISpanFormattable
    {
        int start = _row.AppendFormatted(value, format, _format.Culture);
        ReadOnlySpan<char> formatted = _row.Written[start..];

        if (formatted.IndexOfAny(NeedsQuotes) < 0)
        {
            return;
        }

        // Copied out first: the quoted value is written over the place it was formatted into.
        int written = formatted.Length;
        Span<char> copy = written <= FormattedOnStack ? stackalloc char[FormattedOnStack] : new char[written];
        formatted.CopyTo(copy);
        _row.Truncate(start);
        AppendQuoted(copy[..written], guard: false);
    }

    /// <summary>Appends a field in quotes, its quotes doubled, after the formula guard's apostrophe if asked.</summary>
    private void AppendQuoted(ReadOnlySpan<char> text, bool guard)
    {
        _row.Append('"');

        if (guard)
        {
            _row.Append('\'');
        }

        while (true)
        {
            int quote = text.IndexOf('"');

            if (quote < 0)
            {
                _row.Append(text);
                break;
            }

            _row.Append(text[..(quote + 1)]);
            _row.Append('"');
            text = text[(quote + 1)..];
        }

        _row.Append('"');
    }
}
