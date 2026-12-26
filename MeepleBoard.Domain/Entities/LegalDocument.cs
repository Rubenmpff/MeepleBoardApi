namespace MeepleBoard.Domain.Entities
{
    /// <summary>C12/D8: what a legal document is about. Privacy is informative only (never accepted).</summary>
    public enum LegalDocumentKind { Terms = 0, CommunityRules = 1, Privacy = 2 }

    /// <summary>
    /// C12/D8: one published version of a legal document, managed by an administrator. The text lives at <see cref="Url"/>
    /// (the app never ships a definitive text of its own). The current version of a kind is the latest published; a new
    /// version that requires acceptance asks everyone again at their next entry.
    /// </summary>
    public class LegalDocument
    {
        private LegalDocument() { }

        public LegalDocument(LegalDocumentKind kind, string version, string title, string url, bool requiresAcceptance, Guid publishedById)
        {
            if (string.IsNullOrWhiteSpace(version) || version.Trim().Length > 40) throw new ArgumentException("Versão inválida.");
            if (string.IsNullOrWhiteSpace(title) || title.Trim().Length > 120) throw new ArgumentException("Título inválido.");
            if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var link) || link.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("O endereço do documento tem de ser https.");
            Id = Guid.NewGuid(); Kind = kind; Version = version.Trim(); Title = title.Trim(); Url = link.ToString();
            // Privacy is informative: it is shown, never accepted.
            RequiresAcceptance = kind != LegalDocumentKind.Privacy && requiresAcceptance;
            PublishedAt = DateTime.UtcNow; PublishedById = publishedById;
        }

        public Guid Id { get; private set; }
        public LegalDocumentKind Kind { get; private set; }
        public string Version { get; private set; } = string.Empty;
        public string Title { get; private set; } = string.Empty;
        public string Url { get; private set; } = string.Empty;
        public bool RequiresAcceptance { get; private set; }
        public DateTime PublishedAt { get; private set; }
        public Guid PublishedById { get; private set; }
    }

    /// <summary>
    /// C12/D8: a person accepted one exact version, at a moment, from a place in the app. Only ever created by that
    /// person's own action — never inferred for accounts that existed before the document (no retroactive acceptance).
    /// </summary>
    public class LegalAcceptance
    {
        private LegalAcceptance() { }

        public LegalAcceptance(Guid userId, LegalDocument document, string source)
        {
            Id = Guid.NewGuid(); UserId = userId; LegalDocumentId = document.Id; Kind = document.Kind; Version = document.Version;
            Source = source == "registration" ? "registration" : "prompt"; AcceptedAt = DateTime.UtcNow;
        }

        public Guid Id { get; private set; }
        public Guid UserId { get; private set; }
        public Guid LegalDocumentId { get; private set; }
        public LegalDocumentKind Kind { get; private set; }
        public string Version { get; private set; } = string.Empty;
        /// <summary>«registration» (when creating the account) or «prompt» (asked at an entry).</summary>
        public string Source { get; private set; } = "prompt";
        public DateTime AcceptedAt { get; private set; }
    }
}
