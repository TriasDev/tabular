# Formats

Which kind of file it is comes from its bytes, never its name. What each kind reads as — and, at
the end, [what each format holds when written](#what-each-format-holds-when-written):

## An xlsx number is a date by its format

An xlsx cell stores a date as a number, a serial count of days, and says it is a date only through
its cell format: a number whose format is a date or time one — a built-in date format, or a custom
code with day, month, year, hour or second in it — reads as a date, any other as a number. A cell
that names no format (no `s`) has format 0, as the specification says; Excel's format 0 is General,
so in Excel's files such a cell is a number. A cell can also state a date as ISO text (`t="d"`).

Serials count from 1 January 1900, or from 1 January 1904 where the workbook says so. The 1900
system counts a 29 February 1900 that never was, as Excel does: serial 59 is 28 February 1900, 61 is
1 March, and 60 — that non-day, at any time of it — is no date, so the cell keeps its number, as does
a serial outside the calendar. An import into a date field reports it as `value.type-mismatch` at
its cell, and the profile counts it as a number in a date column.


A workbook guesses dates from number formats; a `.ods` cell states its type beside its value, so
there is nothing to guess. `float`, `percentage` and `currency` read as numbers — a value that is no
finite number, such as `NaN` or `1e400`, reads as the cell's text, as an xlsx one does —, `date` as a date,
`time` as a duration — under a day, a time of day on 31 December 1899, the day an xlsx time-only
cell reads on; a day or longer, on the day LibreOffice shows, counted from its null date of
30 December 1899 (its calendar has no 29 February 1900, so one day is 31 December and sixty days
28 February); a spreadsheet that states another null date in its calculation settings (LibreOffice
offers 1 January 1904) has all its durations counted from that day — and `boolean` as a
boolean. Anything else is text: the cell's `office:string-value` when it has one, else its paragraphs
joined by a line feed, comments left out. Paragraph text is read with ODF's white-space rule, as
LibreOffice shows it: a space, tab or line end written as a character is one space, a run of them
folds to one, and none counts at a paragraph's start or after a tab or line break — only
`text:s`, `text:tab` and `text:line-break` state white space that is the value's. A formula reads as the value the writer cached. ODF has no
error type; LibreOffice marks a failed formula in an extension attribute, and it reads as an error
carrying the text the cell shows — `#N/A`, `#REF!`, or LibreOffice's own `Err:502`.

A row or cell repeated by attribute is expanded only when it holds a value; the million empty rows
LibreOffice declares after the last one cost nothing. Covered cells of a merge read as empty. Hidden
sheets and rows read like any other, as in xlsx. A sheet is a table of the spreadsheet itself: a
sub-table inside a cell, or the table a DDE link caches, is not one, and its text is not the cell's.

## A sheet says whether it is hidden

`SheetInfo.Visibility`, and `SheetProfile.Visibility` beside it, say whether the author left a sheet
showing: `Visible`, `Hidden`, or `VeryHidden` (an xlsx sheet only code can show again). An xlsx sheet's
comes from its `state`, an ods table's from its style's `table:display`; a csv's single sheet is
always visible. Hidden sheets are still listed and read — lookup lists, instructions and calculations
in a template are data too — so a screen offering sheets, or an upload picking one, decides what to
do with them. A chart sheet, macro sheet or dialog sheet holds no cells and is not listed at all.

## An archive reads as one workbook

A zip that is not itself a workbook, a tar, or a tar compressed with gzip is read as one workbook: its sheets are the sheets of every file in it
that can be read as a table — csv, xlsx and ods — in the order of their paths, each with its file's
path as `SheetInfo.Source` and its own `Format`. A csv file is named after its file; a workbook's
sheets keep their names, and `Source` tells two `Sheet1` apart. `Source` is the path exactly as the
archive stores it, never normalised — a tar's `/a.csv` and `a.csv` are two files, and a zip's
`../up.csv` keeps its `..` — because normalising would merge files the archive keeps apart; nothing is
written to disk, so a path that climbs out of the archive is only a name. Files are judged by their
bytes, as a file on its own is.

- **Left out without a word:** directories, links and other entries that are not files, hidden files
  and folders (`.DS_Store`, anything whose name starts with a dot, macOS `._` files) and `__MACOSX/`.
- **Skipped with a reason** in `FileProfile.SkippedEntries`: an encrypted file, a gzip-compressed file, a nested zip or tar, another
  OpenDocument type, a legacy `.xls`, an XML document, a binary file, and a workbook that is damaged
  or of a kind not read (`.xlsb`). Nested archives are not opened. While an archive is listed its own
  limits apply: a zip inside it is classified with the archive's `ArchiveCursorOptions.MaxEntries` (or
  a workbook's `MaxPackageEntries`, where that is larger), so a plain zip with more entries than a
  workbook may hold but within the archive's bound is skipped as a nested archive, not refused; a
  workbook's `MaxPackageEntries` applies once it is opened. A file whose path repeats an
  earlier one's is skipped too (`DuplicatePath`): its sheets could not be told apart from the first's,
  which is read.
- **Refused:** an archive with nothing readable in it, as `format.unsupported`.

A csv file is read as a stream straight out of the archive, never unpacked, with its dialect
decided from its own head; moving back to it reads it again from its first row. A workbook has to be
read with random access, so it is copied into memory while its sheets are read — one at a time, up to
`ArchiveCursorOptions.MaxEmbeddedWorkbookBytes` (256 MB by default, and any size a server can
afford: the copy is held in pieces, not one array). A mapping plan made from an archive records the
sheet's `Source`, and an import refuses the archive as `structure.sheet-changed` when another file now
stands at the plan's index.

A tar reads the same way, plain or compressed with gzip (`.tar.gz`, `.tgz`): `FileProfile.Format` is
`Tar` for both, `Source` is the entry's path as written, long paths (PAX and GNU) included. A plain
tar's files are read where they lie, workbooks included — nothing is copied. A compressed tar can only
be read from its start: opening it decompresses it once to list its sheets, and reading a sheet
decompresses it again up to that file, unless the cursor is moving forward through the archive
anyway — so reading the sheets in the order the archive stores them costs one pass. A tar cut off or
damaged anywhere, or missing the zero block that ends it, is refused as `format.truncated` or
`format.corrupt`; a tar holding a GNU sparse file, which cannot be read past, as `format.unsupported`.
Old v7 tars, which carry no magic, are not recognised.

## A gzip file reads as the file inside it

A file compressed with gzip — `data.csv.gz`, `report.xlsx.gz`, `table.ods.gz` — is read as the file
it holds: a csv file's one sheet, or a workbook's sheets. `FileProfile.Format` is `Gzip`; each sheet
keeps the inner file's `Format`. The sheet's `Source` is the file name the gzip header stores (the
`gzip` tool stores it; .NET's `GZipStream` does not), and `null` when it stores none — so a mapping
plan does not depend on the name a caller passes. A csv sheet is named after that stored name, or
after the file without its `.gz`.

A csv file is decompressed as it is read, never unpacked; moving back to its sheet decompresses it
again. A workbook is decompressed into memory once, up to `ArchiveCursorOptions.MaxEmbeddedWorkbookBytes`.
What a file expands to is bounded by `ArchiveCursorOptions.MaxUncompressedBytes`, counted while
decompressing.

Every gzip member's checksum and size are checked, so a file cut off or damaged anywhere is refused
as `format.truncated` or `format.corrupt` — never read as a shorter file, which is what .NET's own
`GZipStream` does with a cut-off one. The same holds for zip entries, which .NET's `ZipArchive` reads
without checking either: a csv inside a zip, a workbook inside one, an xlsx's sheets and other parts
and an ods's content part are held to the CRC-32 and size the zip's directory states once they are
read to their end, and a damaged one is refused as `format.corrupt` rather than read as other
values or another number of rows. A file of several members (`cat a.gz b.gz`, bgzip) reads as one
file; bytes after the last member that do not start another are ignored, as the `gzip` tool does.

Not read: a zip archive inside a gzip file, a file compressed twice, and a gzip file inside a zip
archive — skipped there as `Compressed`.

## A csv file's dialect is detected, or stated

A csv file's encoding and delimiter are decided from its head (`CsvCursorOptions.DialectProbeBytes`,
64 KB): the encoding from a byte order mark, else valid UTF-8, else Windows-1252; the delimiter as the
one of `,` `;` tab `|` that divides the first records the same way. Where a caller knows better, it
states any part of it in `CsvCursorOptions`, each on its own — `Delimiter`, `Encoding` and `Quote`
(otherwise `"`):

```csharp
TabularOpenOptions options = new() { Csv = new CsvCursorOptions { Delimiter = ';' } };
using ITabularCursor cursor = TabularFile.Open(stream, name, options);
```

What is stated wins, and the sheet's `Dialect` reports it as `DialectSource.Specified`; the rest is
still detected and reported as `Detected`, `ByteOrderMark` or `Fallback`. A stated encoding wins over
a byte order mark as well: a mark of that encoding is skipped, never read as content, and the mark of
another encoding is read as the characters its bytes are in the stated one. Stating the dialect does not
switch off the checks that refuse a file that is not csv at all (a legacy `.xls`, an XML document, a
binary file): it is still refused as `format.unsupported`. The same options apply to
every csv file in an archive and to a gzip-compressed one.

## Malformed input is repaired, and the repair is counted

Files that people upload are not well-formed. A 572 MB real-world export carries quotes inside
unquoted fields (`100 21"st AVE`), text after a closing quote (`"C" Road`), and 302 quotes that
are never closed. Refusing such a file is defensible and useless; one bad address must not fail an
import of five million rows.

So the reader recovers — and counts what it recovered in `CursorDiagnostics`. A silent recovery is
indistinguishable from correct reading, and *that* is the defect: left unbounded, those 302 quotes
swallow about 39,000 records without a word.

Two repairs, both counted. A lone `"` that opens a field swallows the records after it, up to the next
quote that can close it; those records are read as records again (`RecoveredStrayQuotes`). What gives
them away is their width. In a table of five columns or more, a quoted field that spans lines is read
as records when

- a whole line inside it is exactly as wide as the table; or
- it holds a record's worth of delimiters, and taken as one value it leaves a record that is not as
  wide as the table; or
- it holds a record's worth of delimiters, and both the line it opens on and the line it closes on,
  read as records, are as wide as the table —

unless the line it opens on would then be wider than the table. Any other value of several lines is
kept, however many delimiters it holds.
Past a line ending a quote also closes a field only where a field can end, so an inch mark in the
swallowed text (`135"th`) does not close it. Behind that, a quoted field longer than 100 lines, or
one the file ends inside, is abandoned the same way (`RecoveredUnterminatedQuotes`); that bound is
what protects tables narrower than five columns, where the width test is off.

A repair is a guess, and a guess can be wrong: a cell of several lines, one of them holding exactly
four commas, in a table of five columns, looks like a stray quote and the record it swallowed, and is
split. A caller
for whom one misread row is worse than a refused file — a few rows typed by a person, each turned into
work — reads with `CsvCursorOptions.QuoteMode = CsvQuoteMode.Strict` instead:

```csharp
TabularOpenOptions options = new() { Csv = new CsvCursorOptions { QuoteMode = CsvQuoteMode.Strict } };
```

Strict mode reads quotes as RFC 4180 does. A quoted field holds any number of lines and delimiters,
bounded only by `MaxFieldChars`; a quoted field the file ends inside, and text after a closing quote
(`"C" Road`), are refused as `format.corrupt`, the message naming the row — and, in an archive, the
file. A quote never closed and followed by more than `MaxFieldChars` characters reaches that limit
first and is refused as `limit.exceeded`, the message naming the row and the open quote. Whitespace before an
opening quote and after a closing one — any whitespace a cell is trimmed of, a no-break space
included — is not part of the field, so `1, "Payroll", "monthly, HR"` is three values; in the default
mode the quotes after a space are text, and the last value is split at its comma. That whitespace
counts towards `MaxFieldChars` until the quote is read, and `Quote` may not be whitespace in strict
mode. A quote inside a field that does not start with one (`21"st AVE`) is text in both modes.
Nothing is repaired, so `Diagnostics.IsClean` stays true.

## What each format holds when written

A value a format cannot hold exactly is refused with a `TabularWriteException` that names the sheet,
row and column; nothing is rounded or cut silently. The rules are the same for every format wherever
they can be, so the same data fails the same way whichever format is chosen. See [Exporting](exporting.md).

| | csv | zip of csv | xlsx | ods |
|---|---|---|---|---|
| Sheets | one, its name not written | any number, each `<name>.csv` | any number | any number |
| Rows per sheet, header included | 2,147,483,647 (the largest row number the reader gives) | the same | 1,048,576 | 1,048,576 |
| Columns per sheet | 1 to 16,384 | 1 to 16,384 | 1 to 16,384 | 1 to 16,384 |
| Styles, layout, widths | ignored | ignored | yes | yes |
| Row outline (grouping) | ignored | ignored | `outlineLevel` on each row, with the summary position and the collapsed state | nested `table:table-row-group` elements; no summary position (LibreOffice draws the button on a group's first row) |
| Distinct styles per file | | | 4,096 | 4,096 |
| Merged ranges per sheet | written as the value and empty fields | the same | 65,536 | no limit |
| Text per cell | 16 M chars (the reader's field limit) | 16 M chars | 32,767 chars | 16 M chars, and the escaped text within the reader's token limit |
| Line breaks in one text | 100 (the reader's quoted-field limit); no limit with `QuoteMode = Strict` | the same | no limit | no limit |
| Dates | any `DateTime`, ISO or the culture's pattern | the same | from 1900-01-01 | any |
| Numbers | as written, in the culture | as written, in the culture | a double cell: a long or decimal only if a double holds it exactly (at most 15 significant digits for a decimal) | the same as xlsx |

What holds for all four:

- A `double` must be finite and within 15 significant digits (`write.not-finite`, `write.precision-loss`):
  that is what reads back as itself.
- Time is kept to whole milliseconds; a `DateTime`'s `Kind` is not kept; a `DateOnly` reads back as a
  `DateTime` at midnight.
- Text cannot hold the control characters XML 1.0 forbids (all but tab, line feed and carriage return)
  or an unpaired surrogate (`write.invalid-character`), csv included.
- A sheet's name is 1 to 31 characters, none of `[ ] : * ? / \`, no apostrophe at either end, not
  `History`, unique ignoring case; a zip sheet's name may not hold `< > " |` or end with a dot or a space.
  A header is not empty, neither starts nor ends with whitespace, and is unique in its sheet ignoring case.
- Csv: a text of several lines the reader would take for a stray quote is refused
  (`write.ambiguous-line-breaks`) rather than written to be read back as several records. In a sheet of
  five columns or more that is a text with a line in its middle as wide as a record — four commas in
  five columns —, or whose first and last line both complete one in the column they stand in. With
  `CsvWriterOptions.QuoteMode = CsvQuoteMode.Strict` it is written, for a reader that reads strictly.
- Csv's culture also picks the delimiter when none is set (`;` where the decimal separator is a comma),
  and a culture is accepted only if its numbers and dates read back through the import's own reader.
- Other programs may show a value differently from the one stored (an xlsx date before 1900-03-01,
  a date before 1582-10-15, a number of more than 15 digits after a re-save). The stored value is
  unchanged; see [Known issues](KNOWN-ISSUES.md#writing-what-does-not-come-back-exactly-as-written).
