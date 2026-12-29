namespace MeepleBoard.Domain.Entities
{
    /// <summary>
    /// Life of one BGG catalogue import (admin upload of the official ranks dump):
    /// Queued → Staging → Building → ReadyToPublish → Published (→ RolledBack); Failed and Cancelled on the way.
    /// The public catalogue changes only at Publish (one atomic table switch); every earlier step works on
    /// staging and shadow tables, so a failure never leaves the public catalogue half-updated.
    /// </summary>
    public enum CatalogImportStatus
    {
        Queued = 0,
        Staging = 1,
        Building = 2,
        ReadyToPublish = 3,
        Published = 4,
        RolledBack = 5,
        Failed = 6,
        Cancelled = 7,
    }

    public class CatalogImportRun
    {
        private CatalogImportRun()
        {
            FileName = string.Empty;
            Sha256 = string.Empty;
        }

        public CatalogImportRun(Guid createdByUserId, string fileName, long fileSize, string sha256, int totalLines, int validRows, int invalidRows)
        {
            Id = Guid.NewGuid();
            CreatedByUserId = createdByUserId;
            FileName = fileName;
            FileSize = fileSize;
            Sha256 = sha256;
            TotalLines = totalLines;
            ValidRows = validRows;
            InvalidRows = invalidRows;
            Status = CatalogImportStatus.Queued;
            ActiveSlot = 1;
            CreatedAt = UpdatedAt = DateTime.UtcNow;
        }

        public Guid Id { get; private set; }
        public Guid CreatedByUserId { get; private set; }
        public string FileName { get; private set; }
        public long FileSize { get; private set; }
        /// <summary>SHA-256 of the uploaded file (hex): the same file is never published twice; a failed one is resumed.</summary>
        public string Sha256 { get; private set; }
        public CatalogImportStatus Status { get; private set; }
        /// <summary>1 while the run holds the single "active import" slot (unique filtered index); null otherwise.</summary>
        public byte? ActiveSlot { get; private set; }
        /// <summary>Data lines in the file (header excluded), counted when the upload was validated.</summary>
        public int TotalLines { get; private set; }
        public int ValidRows { get; private set; }
        public int InvalidRows { get; private set; }
        /// <summary>Data lines already copied to staging: the resume point (each batch commits with it).</summary>
        public int StagedLines { get; private set; }
        public int NewGames { get; private set; }
        public int UpdatedGames { get; private set; }
        public int KeptGames { get; private set; }
        public int CatalogRows { get; private set; }
        public int TokenRows { get; private set; }
        /// <summary>Stable code of the last failure (never internal details).</summary>
        public string? ErrorCode { get; private set; }
        /// <summary>Which worker is processing the run; with <see cref="HeartbeatAt"/> it prevents two workers.</summary>
        public Guid? WorkerToken { get; private set; }
        public DateTime? HeartbeatAt { get; private set; }
        public DateTime CreatedAt { get; private set; }
        public DateTime UpdatedAt { get; private set; }
        public DateTime? StagedAt { get; private set; }
        public DateTime? ReadyAt { get; private set; }
        public DateTime? PublishedAt { get; private set; }
        public DateTime? RolledBackAt { get; private set; }
        public DateTime? FinishedAt { get; private set; }
    }

    /// <summary>One validated dump line, keyed by run and BGG id (re-staging a batch never duplicates).</summary>
    public class CatalogImportRow
    {
        private CatalogImportRow()
        {
            Name = string.Empty;
            NormalizedName = string.Empty;
        }

        public Guid RunId { get; private set; }
        public int BggId { get; private set; }
        public string Name { get; private set; }
        public string NormalizedName { get; private set; }
        public int? YearPublished { get; private set; }
        public bool IsExpansion { get; private set; }
        public double? AverageRating { get; private set; }
        public int? RatingsCount { get; private set; }
        public int? BggRank { get; private set; }
    }

    /// <summary>
    /// The uploaded file, kept only until its rows are staged, so an interrupted job can resume without a new
    /// upload (the container's disk does not survive a restart). Deleted when staging completes or the run ends.
    /// </summary>
    public class CatalogImportFile
    {
        private CatalogImportFile()
        {
            Content = Array.Empty<byte>();
        }

        public CatalogImportFile(Guid runId, byte[] content)
        {
            RunId = runId;
            Content = content;
        }

        public Guid RunId { get; private set; }
        public byte[] Content { get; private set; }
    }

    /// <summary>Single row (Id = 1): which run is public and whether the previous catalogue can be restored.</summary>
    public class CatalogPublication
    {
        private CatalogPublication() { }

        public int Id { get; private set; }
        public Guid? LiveRunId { get; private set; }
        public Guid? PreviousRunId { get; private set; }
        public bool PreviousAvailable { get; private set; }
        public DateTime? PublishedAt { get; private set; }
        public DateTime UpdatedAt { get; private set; }
    }
}
