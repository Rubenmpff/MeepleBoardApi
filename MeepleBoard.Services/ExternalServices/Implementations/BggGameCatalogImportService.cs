using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Catalog;
using MeepleBoard.Services.DTOs;
using MeepleBoard.Services.ExternalServices.Interfaces;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace MeepleBoard.Services.ExternalServices.Implementations
{
    /// <summary>
    /// Reads the official BGG ranks dump (CSV, or a ZIP holding one CSV) uploaded by an administrator. Inspection rejects
    /// anything unsafe or not a dump before it is stored; reading yields the parsed rows for staging. The CSV rules
    /// (columns and aliases, parsing, name normalisation) are the ones the catalogue has always used.
    /// </summary>
    public class BggGameCatalogImportService
        : IBggGameCatalogImportService
    {
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, throwOnInvalidBytes: true);
        private const int MaximumNameLength = 500;

        public CatalogDumpInspection Inspect(Stream content, CatalogImportOptions options, CancellationToken cancellationToken = default)
        {
            if (!content.CanSeek) throw new ArgumentException("A seekable stream is required.", nameof(content));
            if (content.Length == 0) throw new CatalogImportException("csv_too_few_rows", 400);
            if (content.Length > options.MaxUploadBytes) throw new CatalogImportException("file_too_large", 413);

            content.Position = 0;
            var sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();
            content.Position = 0;

            int total = 0, valid = 0, invalid = 0;
            bool isZip;
            using (var csv = OpenCsv(content, options, out isZip))
            {
                foreach (var (_, row) in ReadLines(csv, options, cancellationToken))
                {
                    total++;
                    if (total > options.MaxRows) throw new CatalogImportException("csv_too_many_rows", 400);
                    if (row is null) invalid++; else valid++;
                }
            }
            content.Position = 0;

            if (valid < options.MinValidRows) throw new CatalogImportException("csv_too_few_rows", 400);
            if (invalid > total * options.MaxInvalidRatio) throw new CatalogImportException("csv_too_many_invalid", 400);
            return new CatalogDumpInspection(sha256, isZip, total, valid, invalid);
        }

        public IEnumerable<(int Line, CatalogDumpRow? Row)> Read(Stream content, CatalogImportOptions options, CancellationToken cancellationToken = default)
        {
            content.Position = 0;
            using var csv = OpenCsv(content, options, out _);
            foreach (var item in ReadLines(csv, options, cancellationToken))
                yield return item;
        }

        /// <summary>The CSV inside the upload, uncompressed, capped at <see cref="CatalogImportOptions.MaxUncompressedBytes"/>.</summary>
        private static Stream OpenCsv(Stream content, CatalogImportOptions options, out bool isZip)
        {
            Span<byte> magic = stackalloc byte[4];
            content.Position = 0;
            var read = content.ReadAtLeast(magic, 4, throwOnEndOfStream: false);
            content.Position = 0;
            isZip = read == 4 && magic[0] == (byte)'P' && magic[1] == (byte)'K' && magic[2] == 3 && magic[3] == 4;
            if (!isZip)
            {
                if (read >= 2 && magic[0] == (byte)'P' && magic[1] == (byte)'K') throw new CatalogImportException("zip_invalid", 400);
                return new CappedStream(content, options.MaxUncompressedBytes, leaveOpen: true);
            }

            ZipArchive archive;
            try { archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true); }
            catch (InvalidDataException) { throw new CatalogImportException("zip_invalid", 400); }

            try
            {
                if (archive.Entries.Count > options.MaxZipEntries) throw new CatalogImportException("zip_too_many_entries", 400);
                var files = archive.Entries
                    .Where(e => !string.IsNullOrEmpty(e.Name)) // directories
                    .Where(e => !e.FullName.StartsWith("__MACOSX/", StringComparison.Ordinal) && !e.Name.StartsWith("._", StringComparison.Ordinal))
                    .ToList();
                if (files.Any(e => e.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                   || e.Name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)
                                   || e.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)))
                    throw new CatalogImportException("zip_nested", 400);
                var csvs = files.Where(e => e.Name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)).ToList();
                if (csvs.Count == 0) throw new CatalogImportException("zip_no_csv", 400);
                if (csvs.Count > 1) throw new CatalogImportException("zip_multiple_csv", 400);
                var entry = csvs[0];
                if (entry.IsEncrypted) throw new CatalogImportException("zip_encrypted", 400);
                if (entry.Length > options.MaxUncompressedBytes) throw new CatalogImportException("zip_too_large_uncompressed", 400);
                if (entry.Length > Math.Max(entry.CompressedLength, 1) * (long)options.MaxCompressionRatio)
                    throw new CatalogImportException("zip_ratio", 400);
                Stream inner;
                try { inner = entry.Open(); }
                catch (InvalidDataException) { throw new CatalogImportException("zip_invalid", 400); }
                // The declared sizes can lie: the cap is enforced again on the bytes actually inflated.
                return new CappedStream(inner, options.MaxUncompressedBytes, leaveOpen: false, owner: archive);
            }
            catch
            {
                archive.Dispose();
                throw;
            }
        }

        private static IEnumerable<(int Line, CatalogDumpRow? Row)> ReadLines(Stream csv, CatalogImportOptions options, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(csv, StrictUtf8, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024, leaveOpen: true);
            var lines = new BoundedLineReader(reader, options.MaxLineChars);

            var header = lines.Next();
            if (header is not null && header.Length > 0 && header[0] == '\uFEFF') header = header[1..];
            if (string.IsNullOrWhiteSpace(header) || LooksLikeHtml(header) || header.Contains('\0'))
                throw new CatalogImportException("csv_header", 400);

            int idColumn, nameColumn, yearPublishedColumn, rankColumn, averageColumn, ratingsCountColumn, isExpansionColumn;
            try
            {
                var headers = BuildHeaderMap(header);
                idColumn = GetRequiredColumn(headers, "id");
                nameColumn = GetRequiredColumn(headers, "name");
                yearPublishedColumn = GetRequiredColumn(headers, "yearpublished");
                rankColumn = GetRequiredColumn(headers, "rank");
                averageColumn = GetRequiredColumn(headers, "average");
                ratingsCountColumn = GetRequiredColumn(headers, "usersrated");
                isExpansionColumn = GetRequiredColumn(headers, "is_expansion");
            }
            catch (InvalidOperationException)
            {
                throw new CatalogImportException("csv_header", 400);
            }

            var number = 0;
            while (lines.Next() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;
                number++;
                var parsed = ParseRow(line, idColumn, nameColumn, yearPublishedColumn, rankColumn, averageColumn, ratingsCountColumn, isExpansionColumn);
                yield return (number, ToDumpRow(parsed));
            }
        }

        private static CatalogDumpRow? ToDumpRow(BggCatalogCsvRow? row)
        {
            if (row is null || row.Name.Length > MaximumNameLength || row.Name.Contains('\0')) return null;
            var normalized = NormalizeSearchText(row.Name);
            if (normalized.Length == 0 || normalized.Length > MaximumNameLength) return null;
            // Ratings outside the BGG scale are not data the catalogue can show.
            var average = row.AverageRating is >= 0 and <= 10 ? row.AverageRating : null;
            return new CatalogDumpRow(row.BggId, row.Name, normalized, row.YearPublished, row.IsExpansion, average, row.RatingsCount, row.BggRank);
        }

        /// <summary>Lines of at most <c>max</c> characters (LF or CRLF); a longer one is refused before it is buffered.</summary>
        private sealed class BoundedLineReader(StreamReader reader, int max)
        {
            private readonly StringBuilder _line = new();
            private readonly char[] _buffer = new char[16 * 1024];
            private int _length, _position;

            public string? Next()
            {
                _line.Clear();
                while (true)
                {
                    if (_position == _length)
                    {
                        try { _length = reader.Read(_buffer, 0, _buffer.Length); }
                        catch (DecoderFallbackException) { throw new CatalogImportException("csv_encoding", 400); }
                        _position = 0;
                        if (_length == 0) return _line.Length > 0 ? _line.ToString() : null;
                    }
                    var start = _position;
                    var end = Array.IndexOf(_buffer, '\n', _position, _length - _position);
                    var stop = end < 0 ? _length : end;
                    if (_line.Length + (stop - start) > max + 1) throw new CatalogImportException("csv_line_too_long", 400);
                    _line.Append(_buffer, start, stop - start);
                    _position = end < 0 ? _length : end + 1;
                    if (end >= 0)
                    {
                        if (_line.Length > 0 && _line[^1] == '\r') _line.Length--;
                        if (_line.Length > max) throw new CatalogImportException("csv_line_too_long", 400);
                        return _line.ToString();
                    }
                }
            }
        }

        /// <summary>Read-only view that fails once more than <c>max</c> bytes came through (ZIP bombs, huge CSV).</summary>
        private sealed class CappedStream(Stream inner, long max, bool leaveOpen, IDisposable? owner = null) : Stream
        {
            private long _read;
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => _read; set => throw new NotSupportedException(); }
            public override int Read(byte[] buffer, int offset, int count) => Count(ReadInner(buffer, offset, count));
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            private int ReadInner(byte[] buffer, int offset, int count)
            {
                try { return inner.Read(buffer, offset, count); }
                catch (InvalidDataException) { throw new CatalogImportException("zip_invalid", 400); }
            }

            private int Count(int n)
            {
                _read += n;
                if (_read > max) throw new CatalogImportException(owner is null ? "file_too_large" : "zip_too_large_uncompressed", owner is null ? 413 : 400);
                return n;
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    if (!leaveOpen) inner.Dispose();
                    owner?.Dispose();
                }
                base.Dispose(disposing);
            }
        }

        private static BggCatalogCsvRow? ParseRow(
            string line,
            int idColumn,
            int nameColumn,
            int yearPublishedColumn,
            int rankColumn,
            int averageColumn,
            int ratingsCountColumn,
            int isExpansionColumn)
        {
            var columns =
                ParseCsvLine(line);

            if (!TryGetColumn(
                    columns,
                    idColumn,
                    out var idValue) ||
                !int.TryParse(
                    idValue,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var bggId) ||
                bggId <= 0)
            {
                return null;
            }

            if (!TryGetColumn(
                    columns,
                    nameColumn,
                    out var name) ||
                string.IsNullOrWhiteSpace(name))
            {
                return null;
            }

            int? yearPublished = null;

            if (TryGetColumn(
                    columns,
                    yearPublishedColumn,
                    out var yearPublishedValue) &&
                int.TryParse(
                    yearPublishedValue,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedYearPublished) &&
                parsedYearPublished > 0)
            {
                yearPublished = parsedYearPublished;
            }

            int? rank = null;

            if (TryGetColumn(
                    columns,
                    rankColumn,
                    out var rankValue) &&
                int.TryParse(
                    rankValue,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedRank) &&
                parsedRank > 0)
            {
                rank = parsedRank;
            }

            double? averageRating = null;

            if (TryGetColumn(
                    columns,
                    averageColumn,
                    out var averageValue) &&
                double.TryParse(
                    averageValue,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var parsedAverage) &&
                double.IsFinite(parsedAverage))
            {
                averageRating = parsedAverage;
            }

            int? ratingsCount = null;

            if (TryGetColumn(
                    columns,
                    ratingsCountColumn,
                    out var ratingsCountValue) &&
                int.TryParse(
                    ratingsCountValue,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var parsedRatingsCount) &&
                parsedRatingsCount >= 0)
            {
                ratingsCount = parsedRatingsCount;
            }

            var isExpansion = false;

            if (TryGetColumn(
                    columns,
                    isExpansionColumn,
                    out var isExpansionValue))
            {
                isExpansion =
                    isExpansionValue.Equals(
                        "1",
                        StringComparison.OrdinalIgnoreCase) ||
                    isExpansionValue.Equals(
                        "true",
                        StringComparison.OrdinalIgnoreCase);
            }

            return new BggCatalogCsvRow
            {
                BggId = bggId,
                Name = name.Trim(),
                YearPublished = yearPublished,
                BggRank = rank,
                AverageRating = averageRating,
                RatingsCount = ratingsCount,
                IsExpansion = isExpansion
            };
        }

        private static Dictionary<string, int> BuildHeaderMap(
            string headerLine)
        {
            return ParseCsvLine(headerLine)
                .Select((value, index) => new
                {
                    Name = NormalizeHeader(value),
                    Index = index
                })
                .GroupBy(
                    x => x.Name,
                    StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    x => x.Key,
                    x => x.First().Index,
                    StringComparer.OrdinalIgnoreCase);
        }

        private static int GetRequiredColumn(
            IReadOnlyDictionary<string, int> headers,
            string name)
        {
            var normalized =
                NormalizeHeader(
                    name);

            if (headers.TryGetValue(
                    normalized,
                    out var index))
            {
                return index;
            }

            var aliases =
                name switch
                {
                    "id" => new[]
                    {
                        "bggid",
                        "objectid"
                    },

                    "name" => new[]
                    {
                        "title"
                    },

                    "yearpublished" => new[]
                    {
                        "year",
                        "publicationyear"
                    },

                    "rank" => new[]
                    {
                        "bggrank",
                        "boardgamerank"
                    },

                    "average" => new[]
                    {
                        "averagerating"
                    },

                    "usersrated" => new[]
                    {
                        "ratingscount",
                        "numratings"
                    },

                    "is_expansion" => new[]
                    {
                        "isexpansion",
                        "expansion"
                    },

                    _ => Array.Empty<string>()
                };

            foreach (var alias in aliases)
            {
                if (headers.TryGetValue(
                        NormalizeHeader(alias),
                        out index))
                {
                    return index;
                }
            }

            throw new InvalidOperationException(
                $"O CSV BGG não contém a coluna obrigatória '{name}'.");
        }

        private static bool TryGetColumn(
            IReadOnlyList<string> columns,
            int index,
            out string value)
        {
            if (index < 0 ||
                index >= columns.Count)
            {
                value = string.Empty;
                return false;
            }

            value =
                columns[index].Trim();

            return true;
        }

        private static List<string> ParseCsvLine(
            string line)
        {
            var values =
                new List<string>();

            var current =
                new StringBuilder();

            var insideQuotes =
                false;

            for (var i = 0; i < line.Length; i++)
            {
                var character =
                    line[i];

                if (character == '"')
                {
                    if (insideQuotes &&
                        i + 1 < line.Length &&
                        line[i + 1] == '"')
                    {
                        current.Append('"');
                        i++;
                    }
                    else
                    {
                        insideQuotes =
                            !insideQuotes;
                    }

                    continue;
                }

                if (character == ',' &&
                    !insideQuotes)
                {
                    values.Add(
                        current.ToString());

                    current.Clear();

                    continue;
                }

                current.Append(
                    character);
            }

            values.Add(
                current.ToString());

            return values;
        }

        private static string NormalizeHeader(
            string value)
        {
            return value
                .Trim()
                .Trim('"')
                .Replace(
                    " ",
                    string.Empty)
                .Replace(
                    "-",
                    string.Empty)
                .Replace(
                    "_",
                    string.Empty)
                .ToLowerInvariant();
        }

        public static string NormalizeSearchText(
            string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            var decomposed =
                value
                    .Trim()
                    .ToLowerInvariant()
                    .Normalize(
                        NormalizationForm.FormD);

            var builder =
                new StringBuilder(
                    decomposed.Length);

            var previousWasSpace =
                false;

            foreach (var character in decomposed)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(character) ==
                    UnicodeCategory.NonSpacingMark)
                {
                    continue;
                }

                if (char.IsWhiteSpace(character))
                {
                    if (!previousWasSpace &&
                        builder.Length > 0)
                    {
                        builder.Append(' ');
                        previousWasSpace = true;
                    }

                    continue;
                }

                builder.Append(character);
                previousWasSpace = false;
            }

            return builder
                .ToString()
                .Trim()
                .Normalize(
                    NormalizationForm.FormC);
        }

        private static bool LooksLikeHtml(
            string value)
        {
            var text =
                value.TrimStart();

            return
                text.StartsWith(
                    "<!DOCTYPE html",
                    StringComparison.OrdinalIgnoreCase) ||
                text.StartsWith(
                    "<html",
                    StringComparison.OrdinalIgnoreCase);
        }
    }
}
