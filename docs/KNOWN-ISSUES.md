# Known limitations

Behaviour of `TriasDev.Tabular` — reading and writing — that is wrong at the edges, or looser than it
reads, and has not been changed yet — each with what would make it matter, so you can tell whether it affects your files. None
of them loses or silently alters data in files an ordinary producer writes; where one could, it says
so and links the issue that tracks it.

Found a case that belongs here, or one of these that bites you? Open an issue; a real file that hits
an entry is the best reason to fix it.

---

## Correctness at the edges

### A stray quote closed at a field boundary can join records, and a value can be split
A quote that opens a field and is closed on a later line by a quote followed by a delimiter or a
line ending is read as one field spanning lines, as RFC 4180 says — unless its lines have the width of
the table's records, which marks it as a stray quote (#20, #10, #215; the rule is in
[formats](formats.md#malformed-input-is-repaired-and-the-repair-is-counted)). Widths do not settle
every case:

- **Joined.** A stray quote closed before it has swallowed a record's worth of delimiters keeps its
  lines together, and so does one whose lines are all of another width than the table where joining
  them happens to leave a record of the right one. In tables narrower than five columns the width test
  is off, and only the 100-line bound catches a stray quote.
- **Split.** A genuine value with a line in its middle exactly as wide as a record, or whose first and
  last line both complete one, is split and counted. The writer refuses such a text
  (`write.ambiguous-line-breaks`) unless it writes for a strict reader (`CsvWriterOptions.QuoteMode`).
  In a file whose records are not as wide as its header — a delimiter
  at the end of every line but the first — a genuine value holding a record's worth of delimiters is split too.

Where the text fits both readings it is split, because a split is counted in
`RecoveredStrayQuotes` and joined records would pass without a word. A caller who cannot afford either
reads with `CsvQuoteMode.Strict`, which never repairs and refuses instead (#198).

**Matters when** a producer writes lone quotes into fields often enough for two of them to meet at a
field boundary, or free text of several lines holds lists as long as the table is wide. Neither the
real-world nor the synthetic 5M-row fixture has such a case.

### `applyNumberFormat="0"` is ignored
The attribute says the format is not applied. Honouring it would change whether a styled cell is read
as a date.

### Relationship targets are not percent-decoded
Parts are found through the package relationships, and targets are resolved against their folder,
`../` included. A target that percent-encodes its name (`sheet%201.xml`) is not decoded, so it is
looked up literally and not found. No producer seen writes one.

### A whitespace-only string is dropped one way and kept the other
A shared string of spaces without `xml:space="preserve"` is dropped, because that path reads with
`XmlReader` and `IgnoreWhitespace`. The same content written inline is kept, because the scanner has
no such notion. Same value, two answers, depending only on how the writer chose to store it.


### Rows that repeat a row number are read as successive rows
A worksheet that writes every cell in a `<row>` of its own, all carrying `r="1"`, is read as that many
rows, each with one cell; LibreOffice joins them into one. Row numbers here never go backwards or
repeat, so a message never points at a row twice. Seen once, in one writer's output. Matters if a
producer that writes this way turns up among real files.

### An OpenDocument error cell carries the writer's text, not an Excel code
LibreOffice writes a formula that failed with its own wording — `Err:502` where Excel would say
`#VALUE!` — and recalculates on saving, so a workbook converted to `.ods` can hold different errors,
and different values in volatile or unsupported formulas, than the original. Read as written; a
caller comparing the two formats sees the writer's differences, not the reader's.

### Flat OpenDocument (`.fods`) and Excel 2003 XML are not read
Both are a spreadsheet as one plain XML document, without the zip. A file that opens with an XML
declaration — in UTF-8, or in UTF-16 after its byte order mark — is refused as unsupported rather
than read as csv. Matters if anyone sends one.

---

## Contracts looser than they read

### A date must carry two separators, or a month in words and a four-digit year at its end

`DateReading.LooksLikeOne` requires two of `-`, `/`, `.`, or a colon, before a parse is attempted.
That is what refuses a decimal (`1.5` reads as the fifth of January under en-US) and a day-and-month
(`3/15` takes the current year). A date with its month in words — `17 SEP 1992`,
`September 17, 1992` — counts its spaces as separators too, but only when it ends in a year of four
digits, because the parser completes `Mon 17 Sep` with the current year just as it does `3/15`. So
`17 SEP 92` and `1992 SEP 17` are text.

A month and a year alone (`MAY-19`) and a day and a month alone (`8-MAR`) stay text whatever the
spelling: the cultures disagree on what they mean — under en-US `MAY-19` is the nineteenth of May this
year, under de-DE it is May 2019 — and a guess would import a date the file may never have held.

A genuine `0001-01-01` is refused for the neighbouring reason: year one is the marker that the text
named no year.

**Matters when** a customer exports dates with a two-digit year in words, or months without days. The
fix for the first is a parse against the culture's year-bearing patterns rather than a shape test; the
second needs a reading the caller chooses, not one the library guesses.

### Dates cannot carry a range
`MinValue`/`MaxValue` compare numbers, so a range on a date field is refused by the validator
(`mapping.constraint-type-mismatch`) rather than silently judged against zero, as it once was. Date
ranges — the obvious second use — cannot be expressed yet.

**Matters as soon as** a caller wants one. Fix with a date-typed range constraint.

### A csv file's `MoveToSheet` does not rewind
The interface documents "positions before its first row"; the cursor `TabularFile.Open` gives for a
csv file returns `index == 0` and stays where it is. Analysing and then extracting through one cursor instance reads a csv from
wherever it stopped. A csv inside an archive does rewind: the archive reopens its file.

### `IsBlank` ignores the binding's empty-equivalents
A row whose every mapped cell holds `k.A.` is not skipped. It is counted as produced and handed over
as a valid row of entirely absent values.

### `RowError.RawValue` is the trimmed value
The spec says the value "as it appeared in the file". Trimming is on by default, so a value failing a
length rule *because of* its spaces is reported without them, pointing at something that looks right.

### `ValidateOnly` returns a full-length span of absent values
Indistinguishable from a row where every field was legitimately empty.

### `MappedValue` accessors throw, and say nothing about it
`Date` on a decimal value throws; `Integer` on a large one throws. `RawCell` documents exactly this
hazard for the identical design. `MappedValue.Absent` also reports `Type == Text`, so an absent value
is indistinguishable from an absent text value.

### `MappedValue.FromDate` loses the time of day in `Text`
Every length, pattern and allowed-value constraint sees `Text`, so a datetime is validated against a
date-only string while `Date` still carries the ticks.

### The package ceiling counts bytes off the wire, not memory
`MaxUncompressedBytes` sums the entries' declared sizes. Text decoded to UTF-16 doubles, and a buffer
that grows to hold a token peaks at three times its content. The scanner buffer and the csv field
have their own ceilings, which carry most of this weight, but the package ceiling by itself is not
the bound it appears to be.

### A pattern constraint is bounded per value, not per run
A pattern runs on .NET's non-backtracking engine, whose time is linear in the value and which has no
clock. One using a lookaround or a backreference falls back to the backtracking engine, bounded at
100 ms a value, and a million rows at 100 ms each is a run measured in hours. Compilation is not bounded at all: a
pattern with large counted quantifiers costs time and memory before any value is seen.

**Matters when** patterns become admin-authored or config-driven rather than domain-authored.

### Per-column allowances multiply by the column count
Each column keeps ten first values, sixty-four frequency keys and up to a hundred and twenty located
outliers, each an unbounded string. The column count is now bounded by the format's last column, so
the product is bounded — but it is 16,384 times those allowances.

### A workbook's own strings have no length ceiling
Sheet names, relationship targets and number-format codes are taken straight from the package with a
ceiling on how many there may be and none on how long each may be. Measured: 4,096 sheets — exactly
the permitted number — with 400,000-character names is a 1.65 MB upload that retains 3,125 MB for the
cursor's whole life.

This is the third appearance of one mistake: **a ceiling on the number of things rather than on their
size.** It was fixed for the shared string table, which has both, and left standing on its three
siblings.

**Matters when** somebody sends a file built to do this. An ordinary export cannot reach it.

### A sheet whose part is missing aborts the analysis
`MoveToSheet` throws rather than returning false, so a workbook declaring a sheet whose part is absent
fails the whole pass instead of skipping it.

---

## Deliberate choices

Decided, not deferred — listed so they are not mistaken for gaps.

- **Reading is synchronous.** Parsing is processor work over a buffered stream, and a row cannot be a
  `ReadOnlySpan<T>` and be awaited at once. See the remarks on `ITabularCursor`. Writing is the
  opposite: it writes into memory synchronously and touches the target stream only asynchronously (except closing it after a failed `Create`).
- **No comment syntax in csv.** The format does not define one. Add it if the files we receive use it.
- **The header is the first row.** No heuristic looks elsewhere; `MappingPlan.HeaderRowIndex` is where
  a user says otherwise.
- **`"C" Road` is repaired without a diagnostic.** The repair is lossy, and unlike an unterminated
  quote it is not counted. Whether it should be is a judgement, not an oversight. `CsvQuoteMode.Strict`
  refuses it.

## Writing: what does not come back exactly as written

By design, and the same in every format:

- Leading and trailing whitespace in text is trimmed on reading; empty and whitespace-only text reads as no value.
- Time is truncated to whole milliseconds.
- `DateTime.Kind` is not kept: the wall-clock value comes back as `Unspecified`.
- A `DateOnly` comes back as a `DateTime` at midnight.
- With `CsvWriterOptions.FormulaGuard`, text starting with `=`, `+`, `-`, `@`, tab or CR comes back with a leading `'`.
- With `CsvWriterOptions.QuoteMode = CsvQuoteMode.Strict`, a text of several lines can come back split into records unless the import reads with `CsvQuoteMode.Strict` too. The import counts it as a repair.
- A double comes back as a decimal — the import has no double type — and only with the at most 15 significant digits the writer accepts.

Read back through this library, xlsx and ods follow the same rules and add no exception of their own. Other programs differ, mostly in how they display a value — LibreOffice, in two cases, in the value itself:

- LibreOffice does not emulate Excel's 1900 leap-year bug: a date before 1900-03-01 written to xlsx shows one day early there (Excel and this library read it correctly).
- ods: column widths are rounded to whole characters; text holding a carriage return is written twice, as paragraphs for display and as office:string-value for the exact value.
- LibreOffice shows dates before 1582-10-15 in the Julian calendar: 0001-01-01 written appears as 0001-01-03, 1500-03-01 as 1500-02-20. The stored value is unchanged and reads back exactly through this library.
- LibreOffice (and Excel) keep 15 significant digits when they re-save a number: a 16-digit integer such as 9007199254740992 comes back as 9007199254740990 after opening and saving the file there. Write identifiers longer than 15 digits as text.

A workbook column is never narrower than its header, but the header is measured without the font at hand, so the
estimate errs wide: by a character or two for ASCII headers, and by more for other scripts — a lowercase letter
outside ASCII counts as wide as an "m", anything else as a whole em (a CJK ideograph fits about right; Cyrillic
and accented headers get visibly more room than they need). Declare a width to get a closer fit; a declared width
is only ever raised, never lowered. The data is not measured: a value wider than its header and its declared width
still shows cut off (or as `#####` for a number or date) until the column is widened.

Reading ods back with this library, an all-empty row is passed over rather than handed out, so the import does not count it as skipped; the rows after it keep their numbers.

TabularExport picks a column type by overload resolution, and some lambdas do not resolve: a char property becomes an integer column (its code point); ulong, `p => default` and a lambda returning null are ambiguous; an int or long with a DecimalImportField is ambiguous between decimal and double; TimeSpan, DateTimeOffset, Guid and enums have no overload and fail with a misleading "cannot convert to string" (CS0029). Convert explicitly (`.ToString()`, `.UtcDateTime`, …); write enums and identifiers as text.

### A zip of csv sheets

- `TabularFormat.Zip` writes every sheet as `<sheet name>.csv` in one zip — csv sheets only, each exactly the csv file that sheet alone would be (`CsvWriterOptions` apply to every entry). Use it for several sheets past the xlsx row limit, or wherever csv is wanted but one file holds several tables.
- Sheet names follow the workbook rules and, since they become file names, may not hold `< > " |` or end with a dot or a space. Names are stored as UTF-8.
- Reading the zip back gives the same sheets by name. Their order follows the entries' paths, not the order they were written in.
- The zip is written by the library's own streaming zip writer — asynchronously, so it can go straight into an ASP.NET Core response — with zip64 past 4 GB.

## Styles

- Styles are for xlsx and ods; csv ignores them, so one code path writes every format.
- Format codes are a subset of Excel's (see `NumberFormat` and `DateFormat`); anything else is refused when parsed, never at write time.
- Separators in a date format show as written (`dd/mm/yyyy` shows slashes in every locale); the decimal point and thousands separator of a number format follow the reader's locale.
- A `StyleId` belongs to the writer that returned it; passing it to another writer is refused with an `ArgumentException` (the default `StyleId`, the unstyled cell, is accepted by every writer).
- At most 4096 distinct styles per file. Declare the styles once (`static readonly`) and register each once per writer. A style rule that returns a 4,097th is refused at its cell (`write.too-many-styles`); a 4,097th registered by hand is an `InvalidOperationException`.

### Sheet layout

- `SheetOptions` sets a header style, frozen rows and columns, and an auto-filter on the header row through the last row written; csv ignores it. A declared export takes its `SheetOptions` once on its builder (`.Sheet(...)`) and applies them to every sheet it writes.
- `writer.Merge(rows, columns)` makes the next cell the top-left of a merged range. The writer skips the covered positions — the row's next write lands after the range, later rows skip it too — and writes them itself. The import reads a merged range as its value in the top-left cell and empty cells elsewhere; csv writes exactly that.
- A merge must end inside the sheet: ending a sheet (or the file) while a range still has rows to cover is refused.
- xlsx holds at most 65,536 merged ranges per sheet; the next is refused with `write.too-many-merges`.
- xlsx with `SummaryRows.Below` and `ShownLevels`: a hidden group that ends the sheet has no row below it to carry its "+". Excel writes a cell-less row there, but the reader would hand that back as one more, empty row (and the import would count it as skipped), so the writer leaves it out: the group's rows open hidden, but its button shows "−" over them. End the sheet with a level-0 row, such as a grand total, and the button is right.
- xlsx with `SummaryRows.Above` and `ShownLevels`, opened in LibreOffice: LibreOffice reads a group's collapsed state from the row after the group, not from the parent row Excel reads it from, so the writer marks both. Where it cannot mark the row after, LibreOffice opens the group's rows hidden but with a "−" over them; Excel is right in every case:
  - A hidden group that ends the sheet has no row after it, and for the same reason as above none is written. End the sheet with a level-0 row and both programs show "+".
  - A hidden group followed by a row that heads a shown group of its own — a parent holding a hidden subgroup, followed by a parent with shown children (levels 0, 1, 2, 0, 1 with `ShownLevels = 2`). Excel reads the mark on that second parent as the state of its own group and would open it collapsed, so the writer leaves it unmarked. There is no workaround short of a row between them at the level of the second parent, before its children.
  - A level that jumps by more than one (0 → 2): LibreOffice makes a group for each level, both over the same rows, and takes the mark on the row after them as the state of the outer group. With levels 0, 2, 0 and `ShownLevels = 2`, LibreOffice shows the level-1 group collapsed ("+") where Excel shows it expanded over its hidden level-2 rows ("−"), and the level-2 group opens with "−" over hidden rows once the outer one is expanded. The same rows are hidden in both. Write the levels one step at a time to avoid it.

### Data by column

- `ColumnBatch` takes one list per column (arrays, `List<T>`, any `IReadOnlyList<T>` such as a protobuf repeated field) and writes them as rows, typed, without copying; reuse one batch per sheet — `Reset` keeps its slots.
- The lists must not change until the batch is written; `Reset` drops them.
- A style rule should return styles declared once (`static readonly`): the same instance costs a reference compare per cell. A rule that builds a new style per cell still writes a correct file, more slowly.
- A very wide xlsx is large when read back: 10,000 rows × 5,000 columns is about 1.6 GB of sheet XML, which still fits the reader's default `MaxUncompressedBytes` (2 GiB); past roughly 13,000 rows of that width, raise it to read the file back (ods defaults to 8 GiB and holds 4 GB for the same data).
