using System.Globalization;
using System.Text;

namespace MeepleBoard.Domain.Entities
{
    /// <summary>
    /// 7.4: a private label a person gives to games of their own collection («Para levar», «A dois»). Only its owner ever
    /// sees it: never friends, shared collections, rankings or statistics. Not the diary tags of a match, which are shared.
    /// </summary>
    public class PersonalTag
    {
        public const int MaxPerPerson = 30, MaxLength = 30, MaxPerGame = 10;

        private PersonalTag() { }

        public PersonalTag(Guid userId, string name)
        {
            if (userId == Guid.Empty) throw new ArgumentException("Utilizador inválido.");
            Id = Guid.NewGuid();
            UserId = userId;
            CreatedAt = DateTime.UtcNow;
            Rename(name);
        }

        public Guid Id { get; private set; }
        public Guid UserId { get; private set; }
        public virtual User? User { get; private set; }
        public string Name { get; private set; } = "";
        /// <summary>Without case or accents: «Festa» and «festa» are the same label.</summary>
        public string NormalizedName { get; private set; } = "";
        public DateTime CreatedAt { get; private set; }
        public virtual ICollection<LibraryEntryTag> Entries { get; private set; } = new List<LibraryEntryTag>();

        public void Rename(string? name)
        {
            var clean = Clean(name);
            if (clean.Length < 1 || clean.Length > MaxLength) throw new ArgumentException($"Uma etiqueta tem de 1 a {MaxLength} caracteres.");
            Name = clean;
            NormalizedName = Normalize(clean);
        }

        public static string Clean(string? name) => string.Join(' ', (name ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        public static string Normalize(string name)
        {
            var decomposed = Clean(name).Normalize(NormalizationForm.FormD);
            var kept = decomposed.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray();
            return new string(kept).Normalize(NormalizationForm.FormC).ToLowerInvariant();
        }
    }

    /// <summary>A personal tag on one entry of its owner's collection; goes with the entry or with the tag.</summary>
    public class LibraryEntryTag
    {
        private LibraryEntryTag() { }

        public LibraryEntryTag(Guid libraryEntryId, Guid tagId)
        {
            if (libraryEntryId == Guid.Empty || tagId == Guid.Empty) throw new ArgumentException("Etiqueta ou jogo inválido.");
            LibraryEntryId = libraryEntryId;
            TagId = tagId;
        }

        public Guid LibraryEntryId { get; private set; }
        public virtual UserGameLibrary? LibraryEntry { get; private set; }
        public Guid TagId { get; private set; }
        public virtual PersonalTag? Tag { get; private set; }
    }
}
