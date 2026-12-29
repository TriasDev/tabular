using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;

namespace TriasDev.Tabular.Csv;

/// <summary>
/// Reads a csv file record by record.
/// </summary>
/// <remarks>
/// <para>
/// A record is defined by quoting, not by lines. Counting lines is the single mistake that makes a
/// reader disagree with itself about how large a file is, and it is the one the prior art makes.
/// </para>
/// <para>
/// The reader repairs input no specification allows, because such input arrives constantly: quotes
/// standing inside fields that were never quoted, text after a closing quote, quotes that are never
/// closed at all. Refusing the file would be defensible and useless — one malformed address must not
/// fail an import of five million rows — so it recovers and counts what it repaired. Unless the
/// caller asked for <see cref="CsvQuoteMode.Strict"/>: then it reads RFC 4180 and refuses the rest.
/// </para>
/// </remarks>
internal sealed class CsvCursor : ITabularCursor
{
    private const int BufferSize = 64 * 1024;

    private readonly StreamReader _reader;
    private readonly Stream _stream;
    private readonly CsvCursorOptions _options;
    private readonly char[] _buffer = new char[BufferSize];
    private readonly StringBuilder _field = new();

    /// <summary>The first record's width, which says how many delimiters a whole record holds.</summary>
    private int _recordColumns;

    /// <summary>
    /// How many delimiters a quoted field spanning lines may hold before it may be judged to be records
    /// rather than a value: a whole record's worth, or never for a table narrower than five columns.
    /// </summary>
    private int _strayQuoteDelimiters = int.MaxValue;

    /// <summary>
    /// Whether the record being read, its quoted fields taken as values, is known to have the table's
    /// width: looked up for the first field that needs it, so a record of many is read ahead once.
    /// </summary>
    private bool _recordIsWhole;

    /// <summary>
    /// Characters put back to be read again, which is how a record is re-parsed after an
    /// unterminated quote is abandoned.
    /// </summary>
    private readonly List<char> _pushback = [];
    private int _pushbackPosition;

    /// <summary>
    /// One character read ahead and not yet consumed.
    /// </summary>
    /// <remarks>
    /// Its own slot rather than the pushback list, because looking ahead happens at every line ending
    /// — to tell a lone carriage return from half of a pair — and routing five million of those
    /// through a list, as a one-character string, is five million allocations for one character each.
    /// </remarks>
    private int _peeked = -1;

    /// <summary>The raw text consumed since the current quoted field opened, kept so it can be replayed.</summary>
    private readonly StringBuilder _quotedRaw = new();

    /// <summary>
    /// The characters that end a run of ordinary text: the delimiter, the quote and the two
    /// line-ending characters. Outside quotes everything between two of them is field content; inside,
    /// the delimiter and line endings still end a run, because the stray-quote check counts them.
    /// </summary>
    private readonly SearchValues<char> _specials;


    /// <summary>
    /// Where in the buffer a field's only content lies, when all of it is one run of ordinary text —
    /// the common case — or -1. The string is then made once, from the buffer, instead of copied into
    /// the builder and out of it again. Flushed into the builder before anything else is added and
    /// before the buffer is refilled, so it never outlives the characters it points at.
    /// </summary>
    private int _pendingStart = -1;

    private int _pendingLength;

    /// <summary>Whether a quoted field is open in strict mode, for the message of a field that grows past the limit.</summary>
    private bool _inStrictQuote;

    private RawCell[] _cells = new RawCell[16];
    private int _cellCount;
    private int _bufferLength;
    private int _bufferPosition;
    private bool _endOfStream;
    private bool _disposed;
    private bool _faulted;

    /// <summary>Opens a cursor over a csv stream.</summary>
    /// <param name="stream">
    /// The file. Must be seekable unless the options state both the delimiter and the encoding.
    /// </param>
    /// <param name="sheetName">What to call the file's single sheet, normally the file's name.</param>
    /// <param name="options">Reading options, or null for the defaults.</param>
    /// <param name="leaveOpen">
    /// Whether the stream stays open once the cursor is disposed, or once opening it fails.
    /// </param>
    /// <param name="cancellationToken">Stops the opening, which reads the file's head to detect the dialect.</param>
    public CsvCursor(
        Stream stream,
        string sheetName,
        CsvCursorOptions? options = null,
        bool leaveOpen = false,
        CancellationToken cancellationToken = default)
        : this(stream, sheetName, options, dialect: null, leaveOpen, cancellationToken)
    {
    }

    /// <summary>
    /// Opens a cursor over a csv file whose dialect was decided from a head read earlier — a file in
    /// an archive or a gzip file, opened afresh, which reads forward and never seeks.
    /// </summary>
    public CsvCursor(Stream stream, string sheetName, CsvCursorOptions options, CsvDialect dialect)
        : this(stream, sheetName, options, (CsvDialect?)dialect, leaveOpen: false, CancellationToken.None)
    {
    }

    private CsvCursor(
        Stream stream,
        string sheetName,
        CsvCursorOptions? options,
        CsvDialect? dialect,
        bool leaveOpen,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);

        _stream = stream;
        _options = options ?? CsvCursorOptions.Default;

        try
        {
            _options.Checked();
            ArgumentException.ThrowIfNullOrEmpty(sheetName);
            cancellationToken.ThrowIfCancellationRequested();
            // The head is read even when the options state the whole dialect: what refuses a file
            // that is not csv at all runs on it. Only a stream that cannot be rewound — never one
            // TabularFile.Open hands over — goes without.
            Dialect = dialect
                ?? (stream.CanSeek ? null : CsvDialectDetector.Stated(_options))
                ?? CsvDialectDetector.Detect(stream, _options);
            _specials = SearchValues.Create($"{Dialect.Delimiter}{Dialect.Quote}\r\n");
        }
        catch when (!leaveOpen)
        {
            stream.Dispose();
            throw;
        }

        // A stated encoding wins over a byte order mark, so the reader is not let to detect one.
        bool encodingStated = Dialect.EncodingSource == DialectSource.Specified;

        _reader = new StreamReader(
            stream,
            Dialect.Encoding,
            detectEncodingFromByteOrderMarks: !encodingStated,
            BufferSize,
            leaveOpen);

        if (encodingStated)
        {
            SkipByteOrderMark();
        }

        Sheets = [new SheetInfo { Index = 0, Name = sheetName, Format = TabularFormat.Csv }];
    }

    /// <summary>
    /// Skips a byte order mark of the stated encoding, which decodes as U+FEFF and is not content.
    /// </summary>
    /// <remarks>
    /// The reader skips the mark itself only when the encoding instance carries it as its preamble,
    /// which <c>new UTF8Encoding(false)</c> does not. A mark of another encoding does not decode as
    /// U+FEFF in the stated one, so it stays: the stated encoding wins.
    /// </remarks>
    private void SkipByteOrderMark()
    {
        try
        {
            if (_reader.Peek() == '\uFEFF')
            {
                _reader.Read();
            }
        }
        catch
        {
            _reader.Dispose();      // closes the stream unless it is to be left open
            throw;
        }
    }

    /// <summary>How this file is encoded and punctuated, and how that was decided.</summary>
    public CsvDialect Dialect { get; }

    /// <inheritdoc />
    CsvDialect? ITabularCursor.Dialect => Dialect;

    /// <inheritdoc />
    public TabularFormat Format => TabularFormat.Csv;

    /// <inheritdoc />
    public IReadOnlyList<SheetInfo> Sheets { get; }

    /// <inheritdoc />
    public int CurrentSheetIndex => 0;

    /// <inheritdoc />
    public int CurrentRowNumber { get; private set; }

    /// <summary>
    /// The largest row number the cursor gives: <see cref="int.MaxValue"/>, the ceiling of every row
    /// number in the library. Settable only so a test reaches it without reading 2^31 rows.
    /// </summary>
    internal int MaxRowNumber { get; init; } = int.MaxValue;

    /// <inheritdoc />
    public CursorDiagnostics Diagnostics { get; } = new();

    /// <summary>
    /// Numbers the record just read; the one past <see cref="MaxRowNumber"/> is refused, because an
    /// int that went on counting would wrap to a negative row number and point errors at nothing.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void CountRow()
    {
        if (CurrentRowNumber == MaxRowNumber)
        {
            throw RowNumbers.Exceeded(MaxRowNumber);
        }

        CurrentRowNumber++;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The stream's position runs ahead of the rows by up to one read buffer, which is as close as a
    /// progress bar needs. A stream that cannot seek has no length to measure against.
    /// </remarks>
    public double? ReadFraction =>
        _stream.CanSeek && _stream.Length > 0
            ? Math.Min(1d, _stream.Position / (double)_stream.Length)
            : null;

    /// <inheritdoc />
    public ReadOnlySpan<RawCell> CurrentRow => _cells.AsSpan(0, _cellCount);

    /// <inheritdoc />
    /// <remarks>A csv file has exactly one sheet, so only index zero exists.</remarks>
    public bool MoveToSheet(int index, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        return index == 0;
    }

    /// <inheritdoc />
    public bool ReadRow(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ThrowIfFaulted();
        cancellationToken.ThrowIfCancellationRequested();

        _cellCount = 0;
        _field.Clear();
        _pendingStart = -1;
        _inStrictQuote = false;
        _recordIsWhole = false;

        try
        {
            bool read = ReadRowCore(cancellationToken);

            if (read && _recordColumns == 0)
            {
                _recordColumns = _cellCount;

                // Off below five columns: "a record's worth" is then two or three delimiters, which
                // a genuine note reaches by accident. The line bound still stands behind it there.
                _strayQuoteDelimiters = _recordColumns >= 5 ? _recordColumns - 1 : int.MaxValue;
            }

            return read;
        }
        catch
        {
            // Whatever it was, the characters this row consumed are gone from the stream and what
            // remains of it is not a row.
            _faulted = true;
            throw;
        }
    }

    /// <remarks>
    /// The body runs inside a catch that poisons the cursor, rather than each throwing site marking
    /// itself. Marking sites was tried and it was wrong: the flag went on one of four, and the one
    /// that mattered most needed no cancellation at all — an over-long field threw from the middle of
    /// a record and the next read presented the remainder as a whole row, correctly numbered and
    /// silently missing its beginning. A rule that has to be remembered at every new throw will be
    /// forgotten at the next one; this one cannot be.
    /// </remarks>
    [SuppressMessage("Critical Code Smell", "S3776:Cognitive Complexity of methods should not be too high",
        Justification = "A per-character state machine. Its six state variables live in locals the JIT keeps in registers; splitting it means passing them by reference or holding them in fields on every character of the file.")]
    private bool ReadRowCore(CancellationToken cancellationToken)
    {
        bool inQuotes = false;
        bool fieldWasQuoted = false;
        bool anythingSeen = false;
        bool atFieldStart = true;
        bool suppressQuote = false;         // set while replaying a field whose quote proved literal
        int quotedLines = 0;
        int quotedDelimiters = 0;
        int delimitersBeforeLine = 0;       // of quotedDelimiters, those before the line being read
        bool strayFits = false;
        bool strayFillsFirstLine = false;

        // Read once per row: in strict mode nothing is ever replayed, so none of the raw text a replay
        // needs is kept, and what the repair mode repairs is refused instead (#198).
        bool strict = _options.QuoteMode == CsvQuoteMode.Strict;

        int sinceCheck = 0;

        while (true)
        {
            // Checked on a stride rather than per character: the check is cheap but not free, and a
            // row is normally over in a few hundred characters. Sixty-four kilobytes is far below a
            // delay anyone notices and far above the cost of asking.
            if (++sinceCheck >= 64 * 1024)
            {
                sinceCheck = 0;
                cancellationToken.ThrowIfCancellationRequested();
            }

            // Outside quotes, ordinary text runs to the next delimiter, quote or line ending, and none
            // of it needs a decision: taken as one span, found by a vectorised search, rather than a
            // character at a time. Only straight from the buffer — nothing peeked, nothing replayed —
            // so everything the state machine below decides still goes through it unchanged.
            if (!inQuotes && _peeked < 0 && _pushbackPosition >= _pushback.Count && _bufferPosition < _bufferLength)
            {
                ReadOnlySpan<char> ahead = _buffer.AsSpan(_bufferPosition, _bufferLength - _bufferPosition);
                int run = ahead.IndexOfAny(_specials);

                if (run != 0)
                {
                    if (run < 0)
                    {
                        // To the end of the buffer: the next read refills it, so the text is copied now.
                        run = ahead.Length;
                        AppendRunToField(ahead);
                    }
                    else if (_field.Length == 0 && _pendingStart < 0 && run <= _options.MaxFieldChars)
                    {
                        _pendingStart = _bufferPosition;
                        _pendingLength = run;
                    }
                    else
                    {
                        AppendRunToField(ahead[..run]);
                    }

                    _bufferPosition += run;
                    sinceCheck += run;
                    atFieldStart = false;
                    anythingSeen = true;
                    suppressQuote = false;
                    continue;
                }
            }

            // Inside quotes the same holds for text up to the next quote, delimiter or line ending: it is
            // kept, as the value and as the raw text a replay would need, in one go. The characters
            // that decide something still go through the state machine one at a time.
            if (inQuotes && _peeked < 0 && _pushbackPosition >= _pushback.Count && _bufferPosition < _bufferLength)
            {
                ReadOnlySpan<char> ahead = _buffer.AsSpan(_bufferPosition, _bufferLength - _bufferPosition);

                // Strict mode counts nothing inside quotes, so only a quote ends its run: a long note
                // full of commas and line breaks is taken in one search, not stopped at each of them.
                int run = strict ? ahead.IndexOf(Dialect.Quote) : ahead.IndexOfAny(_specials);

                if (run != 0)
                {
                    if (run < 0)
                    {
                        run = ahead.Length;
                    }

                    if (!strict)
                    {
                        _quotedRaw.Append(ahead[..run]);
                    }

                    AppendRunToField(ahead[..run]);
                    _bufferPosition += run;
                    sinceCheck += run;
                    continue;
                }
            }

            int next = ReadChar();

            if (next < 0)
            {
                if (inQuotes)
                {
                    if (strict)
                    {
                        throw Malformed("a quoted field is never closed, the file ends inside it");
                    }

                    // The file ended inside a quoted field. Nothing to recover towards, so the text
                    // gathered so far is the value.
                    Diagnostics.RecoveredUnterminatedQuotes++;

                    // Unless it spans lines: then the quote swallowed the records after it, and they
                    // are replayed as records, with the quote as an ordinary character — as when the
                    // line bound trips. Keeping it as one value joined every record to the end.
                    if (quotedLines > 0)
                    {
                        ReplayQuotedField();
                        inQuotes = false;
                        fieldWasQuoted = false;
                        atFieldStart = true;
                        suppressQuote = true;
                        quotedLines = 0;
                        continue;
                    }
                }

                if (!anythingSeen && _field.Length == 0 && _cellCount == 0)
                {
                    return false;
                }

                CompleteField(fieldWasQuoted);
                CountRow();
                return true;
            }

            char c = (char)next;

            if (inQuotes && !strict)
            {
                // Kept before anything is decided about it, so that the character which trips the
                // bound is part of what gets replayed. Keeping it afterwards loses the line ending
                // that terminated a record, fusing that record with the next and producing a value
                // the file never contained.
                _quotedRaw.Append(c);

                // A line ends on a line feed, or on a carriage return that is not followed by one.
                // Counting only line feeds left the bound inoperative on files written with classic
                // Mac line endings — the very files where one stray quote consumes everything.
                bool endsLine = c == '\n' || (c == '\r' && PeekChar() != '\n');

                // Whether the field, so far, is a stray quote and the records it swallowed rather than a
                // value of several lines. Records have the table's width, so that is what its lines are
                // measured by (#215): a record's worth of delimiters alone is reached by any longer note.
                bool swallowedRecords = false;

                if (c == Dialect.Delimiter)
                {
                    quotedDelimiters++;
                }
                else if (endsLine)
                {
                    int onThisLine = quotedDelimiters - delimitersBeforeLine;
                    delimitersBeforeLine = quotedDelimiters;

                    if (++quotedLines == 1)
                    {
                        // Read as a stray quote, the line it opened on ends here. If that line would then
                        // hold more fields than a record, the quote was syntax after all.
                        strayFits = _cellCount + onThisLine < _recordColumns;
                        strayFillsFirstLine = _cellCount + onThisLine + 1 == _recordColumns;
                    }
                    else
                    {
                        // A whole line that is a record settles it, however short the line before it
                        // was — whether a later quote would have closed the field (#20) or none ever
                        // does. Caught here, as soon as it is true, so that a quote never closed
                        // costs a line or two rather than a hundred.
                        swallowedRecords = strayFits && onThisLine == _strayQuoteDelimiters;
                    }
                }
                else if (c == Dialect.Quote && strayFits && quotedLines > 0
                    && quotedDelimiters >= _strayQuoteDelimiters && FieldCanEndHere())
                {
                    swallowedRecords = ClosesOverRecords(
                        strayFillsFirstLine, quotedDelimiters - delimitersBeforeLine, cancellationToken);
                }

                if (endsLine && quotedLines > _options.MaxQuotedFieldLines)
                {
                    // This quote was never syntax. Replay everything it swallowed, with the quote
                    // itself as an ordinary character, and read the records that were hiding inside
                    // it.
                    Diagnostics.RecoveredUnterminatedQuotes++;
                    ReplayQuotedField();
                    inQuotes = false;
                    fieldWasQuoted = false;
                    atFieldStart = true;
                    suppressQuote = true;
                    quotedLines = 0;
                    continue;
                }

                if (swallowedRecords)
                {
                    Diagnostics.RecoveredStrayQuotes++;
                    ReplayQuotedField();
                    inQuotes = false;
                    fieldWasQuoted = false;
                    atFieldStart = true;
                    suppressQuote = true;
                    quotedLines = 0;
                    continue;
                }

                if (c != Dialect.Quote)
                {
                    AppendToField(c);
                    continue;
                }

                // Looked at rather than taken: an earlier version read the character and pushed it
                // back, and pushing back spliced the whole pending buffer. Once per closing quote,
                // that made a file of quoted fields cost quadratic time — eighteen seconds for 768 KB
                // and hours for a few megabytes, inside a single call that cancellation cannot reach.
                int peek = PeekChar();

                if (peek == Dialect.Quote)
                {
                    ReadChar();
                    AppendToField(Dialect.Quote);
                    _quotedRaw.Append(Dialect.Quote);
                    continue;
                }

                // Past a line ending, a quote closes the field only where a field can end. Anything
                // else — `135"th` — is a character of the text, and the field reads on: that is what
                // keeps an inch mark from closing a stray quote that swallowed its line (#10).
                if (quotedLines > 0
                    && peek >= 0 && peek != Dialect.Delimiter && peek != '\n' && peek != '\r')
                {
                    AppendToField(c);
                    continue;
                }

                // Anything else closes the field. What follows is appended as ordinary text, which is
                // what makes `"C" Road` read as `C Road` instead of failing the file.
                inQuotes = false;
                continue;
            }

            if (inQuotes)
            {
                // Strict: RFC 4180 and nothing else. However many lines and delimiters the field
                // holds, only a quote can end it, and only where a field can end.
                if (c != Dialect.Quote)
                {
                    AppendToField(c);
                    continue;
                }

                if (PeekChar() == Dialect.Quote)
                {
                    ReadChar();
                    AppendToField(Dialect.Quote);
                    continue;
                }

                EndQuotedFieldStrictly(cancellationToken);
                inQuotes = false;
                continue;
            }

            if (c == Dialect.Quote && !suppressQuote && (atFieldStart || (strict && OnlyBlankSoFar())))
            {
                // In strict mode a quote after nothing but whitespace opens the field too, as most
                // readers take it, and the whitespace goes: `1, "monthly, HR"` is two values, not
                // three. The text is trimmed when it becomes a cell anyway, so no value changes.
                _field.Clear();
                _pendingStart = -1;
                _inStrictQuote = strict;

                inQuotes = true;
                fieldWasQuoted = true;
                atFieldStart = false;
                anythingSeen = true;
                quotedLines = 0;
                quotedDelimiters = 0;
                delimitersBeforeLine = 0;
                strayFits = false;
                _quotedRaw.Clear();
                continue;
            }

            suppressQuote = false;

            if (c == Dialect.Delimiter)
            {
                CompleteField(fieldWasQuoted);
                fieldWasQuoted = false;
                atFieldStart = true;
                anythingSeen = true;
                continue;
            }

            // A carriage return ends the record unless a line feed follows it, in which case that
            // line feed does. Files written on classic Mac systems, and by some exporters still, end
            // their lines with a lone carriage return; a reader that breaks only on a line feed reads
            // such a file as one enormous row and raises nothing at all.
            if (c == '\r' && PeekChar() == '\n')
            {
                continue;
            }

            if (c is '\r' or '\n')
            {
                CompleteField(fieldWasQuoted);
                CountRow();
                return true;
            }

            // Everything else is content, a quote included. A quote that is not where a field begins
            // is an inch mark or a letter name, not syntax.
            AppendToField(c);
            atFieldStart = false;
            anythingSeen = true;
        }
    }

    /// <summary>Adds a run of ordinary text to the field being built, under the ceiling <see cref="AppendToField"/> keeps.</summary>
    private void AppendRunToField(ReadOnlySpan<char> run)
    {
        FlushPending();

        if (_field.Length + run.Length > _options.MaxFieldChars)
        {
            throw FieldTooLong();
        }

        _field.Append(run);
    }

    /// <summary>
    /// Adds a character to the field being built, refusing one that grows past the ceiling.
    /// </summary>
    /// <remarks>
    /// A field has no length limit in the format, and a reader that honours that has none either: one
    /// unterminated value in a modest upload is enough to spend a host's memory, since the text is
    /// held twice while a quoted field is open — once as the value and once as the raw text kept for
    /// a possible replay.
    /// </remarks>
    private void AppendToField(char c)
    {
        if (_pendingStart >= 0)
        {
            FlushPending();
        }

        if (_field.Length >= _options.MaxFieldChars)
        {
            throw FieldTooLong();
        }

        _field.Append(c);
    }

    /// <summary>The refusal of a field past <see cref="CsvCursorOptions.MaxFieldChars"/>, naming the row.</summary>
    /// <remarks>
    /// In strict mode a quote that is never closed reads on to this limit — a small file ends first
    /// and is refused as quoting, a large one ends here — so the message says what it most likely is.
    /// It stays a limit, not a format error: a quoted field this long that would have closed later
    /// is indistinguishable, and a host answers a limit as an upload too large.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TabularLimitException FieldTooLong() => new(
        nameof(CsvCursorOptions.MaxFieldChars),
        _options.MaxFieldChars,
        $"A field exceeds the {_options.MaxFieldChars} characters allowed, at row {(long)CurrentRowNumber + 1}."
        + (_inStrictQuote
            ? $" It is a quoted field that was never closed within that many characters: read with {nameof(CsvQuoteMode)}.{nameof(CsvQuoteMode.Strict)}, "
              + "a quote that is never closed reads on to this limit."
            : string.Empty));

    /// <summary>
    /// Whitespace that strict mode drops around a quoted field: what <see cref="string.Trim()"/> trims
    /// from a cell anyway — a no-break space included —, except the delimiter and line endings.
    /// </summary>
    private bool IsBlank(int c) =>
        c >= 0 && c != Dialect.Delimiter && c != '\r' && c != '\n' && char.IsWhiteSpace((char)c);

    /// <summary>Whether the field read so far is nothing but <see cref="IsBlank"/> whitespace.</summary>
    /// <remarks>
    /// Asked at every quote inside a field, in strict mode, so it looks from the end and stops at the
    /// first character that is not blank. Looking from the start cost the length of the field's leading
    /// blanks per quote — quadratic in a field of blanks, a letter and a run of quotes, where from the
    /// end each quote meets the one before it at once.
    /// </remarks>
    private bool OnlyBlankSoFar()
    {
        if (_pendingStart >= 0)
        {
            // A pending run is the field's only content: nothing was added to the builder before it.
            ReadOnlySpan<char> run = _buffer.AsSpan(_pendingStart, _pendingLength);

            for (int i = run.Length - 1; i >= 0; i--)
            {
                if (!IsBlank(run[i]))
                {
                    return false;
                }
            }

            return true;
        }

        for (int i = _field.Length - 1; i >= 0; i--)
        {
            if (!IsBlank(_field[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// After a closing quote in strict mode: drops the whitespace that follows it, and refuses
    /// anything else but the end of the field.
    /// </summary>
    /// <remarks>
    /// The run of whitespace has no bound of its own — nothing of it is kept — so it asks for
    /// cancellation on the same stride the row loop does, or a file of a closing quote and a billion
    /// spaces would hold the read beyond its token.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EndQuotedFieldStrictly(CancellationToken cancellationToken)
    {
        _inStrictQuote = false;
        int next = PeekChar();
        int skipped = 0;

        while (IsBlank(next))
        {
            if (++skipped >= 64 * 1024)
            {
                skipped = 0;
                cancellationToken.ThrowIfCancellationRequested();
            }

            ReadChar();
            next = PeekChar();
        }

        if (next >= 0 && next != Dialect.Delimiter && next != '\r' && next != '\n')
        {
            throw Malformed("text follows the closing quote of a field");
        }
    }

    /// <summary>The refusal of strict mode, naming the record being read.</summary>
    /// <remarks>
    /// <see cref="TabularFormatException.Corrupt"/> also for a file that ends inside a quoted field,
    /// not <see cref="TabularFormatException.Truncated"/>: that says the upload was cut off, and a quote
    /// left open is far more often one a person forgot than the end of a clipped file.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TabularFormatException Malformed(string what) => new(
        TabularFormatException.Corrupt,
        $"The csv file is not valid at row {(long)CurrentRowNumber + 1}: {what}. "
        + $"It was read with {nameof(CsvQuoteMode)}.{nameof(CsvQuoteMode.Strict)}; "
        + $"{nameof(CsvQuoteMode)}.{nameof(CsvQuoteMode.Repair)} would have repaired it.");

    /// <summary>
    /// Puts back everything a quoted field swallowed, its opening quote first, to be read again as
    /// ordinary characters.
    /// </summary>
    /// <remarks>
    /// Out of line on purpose: three places replay, all rare, and the per-character loop runs faster
    /// when it does not carry their code.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ReplayQuotedField()
    {
        PushBack(Dialect.Quote + _quotedRaw.ToString());
        _quotedRaw.Clear();
        _field.Clear();

        // What was counted ahead took this quote for syntax, and it was not.
        _recordIsWhole = false;
    }

    /// <summary>Whether the next character is one a field ends before: a delimiter, a line ending, the end of the file.</summary>
    private bool FieldCanEndHere()
    {
        int next = PeekChar();
        return next < 0 || next == Dialect.Delimiter || next == '\n' || next == '\r';
    }

    /// <summary>
    /// Whether a quote about to close a field of several lines, holding a record's worth of delimiters,
    /// closes over the records a stray quote swallowed rather than ending a value.
    /// </summary>
    /// <param name="fillsFirstLine">Whether the line the field opened on, its quote read as a character, is a whole record.</param>
    /// <param name="onLastLine">The delimiters the field holds on the line it closes on.</param>
    /// <param name="cancellationToken">Passed to the look at the rest of the record.</param>
    /// <remarks>
    /// <para>
    /// Both readings are measured by the width of the records they make. Taken as a value, the field
    /// must leave a whole record; if it does not, it was none. If it does, the quote was stray only
    /// where that reading gives whole records too: the line the field opened on and the one it closes
    /// on. Where both hold the text does not say which is meant, and it is split: that is counted,
    /// while joining records would pass without a word.
    /// </para>
    /// <para>
    /// In a whole record the line the field closes on is whole as well exactly when the field holds as
    /// many delimiters there as there are fields before it. That is what lets the writer, whose records
    /// are always whole, know this answer from the text alone (<see cref="CsvSheetWriter"/>).
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool ClosesOverRecords(bool fillsFirstLine, int onLastLine, CancellationToken cancellationToken)
    {
        _recordIsWhole = _recordIsWhole || RestCompletesTheRecord(cancellationToken);
        return !_recordIsWhole || (fillsFirstLine && onLastLine == _cellCount);
    }

    /// <summary>
    /// Whether the fields after the one being closed bring the record to the table's width. Reads to the
    /// end of the record and puts everything back.
    /// </summary>
    /// <remarks>
    /// Bounded three ways: by the table's width, by the line bound of a quoted field — a quote that runs
    /// past it, or into the end of the file, leaves no record to count — and by the length of one field.
    /// A record longer than that is taken to be whole: it is no stray quote's doing, and a writer's
    /// record of that length is.
    /// </remarks>
    [SuppressMessage("Critical Code Smell", "S3776:Cognitive Complexity of methods should not be too high",
        Justification = "The quoting rules of ReadRowCore for counting alone, in one loop over a few locals: apart, its branches would pass that state by reference and be harder to hold against the original.")]
    private bool RestCompletesTheRecord(CancellationToken cancellationToken)
    {
        StringBuilder rest = new();
        int fields = _cellCount + 1;
        int quotedLines = 0;
        bool inQuotes = false;
        bool atFieldStart = false;
        bool? whole = null;

        while (whole is null)
        {
            if (rest.Length % (64 * 1024) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            int next = ReadChar();

            if (next < 0)
            {
                whole = !inQuotes && fields == _recordColumns;
                break;
            }

            char c = (char)next;
            rest.Append(c);

            if (rest.Length >= _options.MaxFieldChars)
            {
                whole = true;
            }
            else if (inQuotes)
            {
                if (c == Dialect.Quote)
                {
                    if (PeekChar() == Dialect.Quote)
                    {
                        rest.Append((char)ReadChar());
                    }
                    else if (quotedLines == 0 || FieldCanEndHere())
                    {
                        inQuotes = false;
                    }
                }
                else if ((c == '\n' || (c == '\r' && PeekChar() != '\n')) && ++quotedLines > _options.MaxQuotedFieldLines)
                {
                    whole = false;
                }
            }
            else if (c == Dialect.Delimiter)
            {
                atFieldStart = true;

                if (++fields > _recordColumns)
                {
                    whole = false;
                }
            }
            else if (c is '\r' or '\n')
            {
                whole = fields == _recordColumns;
            }
            else
            {
                inQuotes = atFieldStart && c == Dialect.Quote;
                atFieldStart = false;
                quotedLines = 0;
            }
        }

        PushBack(rest.ToString());
        return whole.Value;
    }

    private void CompleteField(bool wasQuoted)
    {
        if (_cellCount >= _options.MaxColumns)
        {
            throw new TabularLimitException(nameof(CsvCursorOptions.MaxColumns), _options.MaxColumns,
                $"A row has more than the {_options.MaxColumns} columns allowed.");
        }

        if (_cellCount == _cells.Length)
        {
            Array.Resize(ref _cells, _cells.Length * 2);
        }

        // An empty field and a quoted empty field are the same absence. The distinction exists in the
        // syntax but not in the data, and a profile that counted them apart would be reporting on
        // punctuation rather than on content.
        _ = wasQuoted;

        string text;

        if (_pendingStart >= 0)
        {
            text = new string(_buffer, _pendingStart, _pendingLength);
            _pendingStart = -1;
        }
        else
        {
            text = _field.ToString();
            _field.Clear();
        }

        _cells[_cellCount++] = RawCell.FromText(text);
    }

    /// <summary>
    /// Refuses to read on from a position the cursor cannot account for.
    /// </summary>
    /// <remarks>
    /// Anything thrown part-way through a row leaves the reader inside that row, with what it already
    /// consumed gone from the stream: a cancellation, a ceiling, a malformed part. Reading on would
    /// present the remainder as a complete record, correctly numbered and quietly missing its
    /// beginning — worse than any refusal, because nothing about it looks wrong. The message said
    /// "cancelled" for a while after the flag stopped being about cancellation.
    /// </remarks>
    private void ThrowIfFaulted()
    {
        if (_faulted)
        {
            throw new InvalidOperationException(
                "A read failed part-way through a row, so this cursor cannot continue. "
                + "Open the file again to read it.");
        }
    }

    private void PushBack(string text)
    {
        // Replayed text belongs before anything already read ahead, since it was read earlier.
        if (_peeked >= 0)
        {
            text += (char)_peeked;
            _peeked = -1;
        }

        // Anything still unread keeps its place behind the replayed text.
        if (_pushbackPosition < _pushback.Count)
        {
            List<char> remaining = _pushback.GetRange(_pushbackPosition, _pushback.Count - _pushbackPosition);
            _pushback.Clear();
            _pushback.AddRange(text);
            _pushback.AddRange(remaining);
        }
        else
        {
            _pushback.Clear();
            _pushback.AddRange(text);
        }

        _pushbackPosition = 0;
    }

    /// <summary>Moves a pending run of the buffer into the field builder.</summary>
    private void FlushPending()
    {
        if (_pendingStart >= 0)
        {
            _field.Append(_buffer, _pendingStart, _pendingLength);
            _pendingStart = -1;
        }
    }

    /// <summary>Looks at the next character without consuming it, or -1 at the end.</summary>
    private int PeekChar()
    {
        if (_peeked < 0)
        {
            _peeked = ReadChar();
        }

        return _peeked;
    }

    private int ReadChar()
    {
        if (_peeked >= 0)
        {
            int peeked = _peeked;
            _peeked = -1;
            return peeked;
        }

        if (_pushbackPosition < _pushback.Count)
        {
            return _pushback[_pushbackPosition++];
        }

        if (_bufferPosition == _bufferLength)
        {
            // The refill overwrites the buffer a pending run points into.
            FlushPending();

            if (_endOfStream)
            {
                return -1;
            }

            _bufferLength = _reader.Read(_buffer, 0, _buffer.Length);
            _bufferPosition = 0;

            if (_bufferLength == 0)
            {
                _endOfStream = true;
                return -1;
            }
        }

        return _buffer[_bufferPosition++];
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _reader.Dispose();
    }
}
