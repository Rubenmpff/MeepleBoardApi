using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Services.Catalog;

namespace MeepleBoard.Services.ExternalServices.Interfaces
{
    /// <summary>What inspection learnt about an uploaded dump.</summary>
    public sealed record CatalogDumpInspection(string Sha256, bool IsZip, int TotalLines, int ValidRows, int InvalidRows);

    /// <summary>
    /// Reads the official BGG ranks dump (CSV, or a ZIP holding one CSV) that an administrator uploads.
    /// It never writes to the catalogue: staging and publication belong to <see cref="ICatalogImportService"/>.
    /// </summary>
    public interface IBggGameCatalogImportService
    {
        /// <summary>
        /// Validates the whole file (container, size, encoding, header, line length, row counts) and computes its SHA-256.
        /// Throws <c>CatalogImportException</c> with a stable code when the file is refused.
        /// </summary>
        CatalogDumpInspection Inspect(Stream content, CatalogImportOptions options, CancellationToken cancellationToken = default);

        /// <summary>Data lines of an inspected file in order (1-based, blank lines skipped); null rows are invalid lines.</summary>
        IEnumerable<(int Line, CatalogDumpRow? Row)> Read(Stream content, CatalogImportOptions options, CancellationToken cancellationToken = default);
    }
}
