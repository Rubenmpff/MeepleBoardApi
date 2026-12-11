namespace MeepleBoard.Services.Mapping.Dtos
{
    /// <summary>C12/D8: a published version of a legal document.</summary>
    public record LegalDocumentDto(Guid Id, string Kind, string Version, string Title, string Url, bool RequiresAcceptance, DateTime PublishedAt);

    /// <summary>C12/D8: one person's position on a current document — accepted (which version, when) or still to accept.</summary>
    public record LegalStatusItemDto(LegalDocumentDto Document, bool Accepted, DateTime? AcceptedAt, string? AcceptedVersion);

    /// <summary>C12/D8: the current documents, what this person accepted, and whether anything must be accepted now.</summary>
    public record LegalStatusDto(IReadOnlyList<LegalStatusItemDto> Documents, bool Pending);

    public class AcceptLegalDto { public List<Guid> DocumentIds { get; set; } = new(); }

    public class PublishLegalDocumentDto
    {
        public string Kind { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public bool RequiresAcceptance { get; set; } = true;
    }
}
