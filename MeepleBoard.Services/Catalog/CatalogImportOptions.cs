namespace MeepleBoard.Services.Catalog
{
    /// <summary>
    /// Limits and timings of the BGG catalogue import (section <c>CatalogImport</c>). The defaults leave a wide margin
    /// over the official ranks dump (about 170 000 rows, ~10 MB CSV, ~4 MB ZIP) and must be re-checked with a real dump.
    /// </summary>
    public sealed class CatalogImportOptions
    {
        public const string Section = "CatalogImport";

        public long MaxUploadBytes { get; set; } = 50L * 1024 * 1024;
        public long MaxUncompressedBytes { get; set; } = 300L * 1024 * 1024;
        public int MaxCompressionRatio { get; set; } = 50;
        public int MaxZipEntries { get; set; } = 10;
        public int MaxLineChars { get; set; } = 16 * 1024;
        public int MaxRows { get; set; } = 2_000_000;
        public int MinValidRows { get; set; } = 1000;
        public double MaxInvalidRatio { get; set; } = 0.05;
        public int BatchSize { get; set; } = 2000;

        /// <summary>A worker whose heartbeat is older than this is considered gone, and its run is taken over.</summary>
        public int StaleAfterSeconds { get; set; } = 120;
        public int HeartbeatSeconds { get; set; } = 30;
    }
}
