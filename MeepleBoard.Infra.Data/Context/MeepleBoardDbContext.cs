using MeepleBoard.Domain.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace MeepleBoard.Infra.Data.Context
{
    public class MeepleBoardDbContext
        : IdentityDbContext<User, IdentityRole<Guid>, Guid>
    {
        public MeepleBoardDbContext(
            DbContextOptions<MeepleBoardDbContext> options)
            : base(options)
        {
            ChangeTracker.QueryTrackingBehavior =
                QueryTrackingBehavior.TrackAll;
        }

        public DbSet<FriendRankingPreference> FriendRankingPreferences => Set<FriendRankingPreference>();
        public DbSet<FriendRankingMatchState> FriendRankingMatchStates => Set<FriendRankingMatchState>();
        public DbSet<FriendRankingDeclaration> FriendRankingDeclarations => Set<FriendRankingDeclaration>();
        public DbSet<FriendRankingContest> FriendRankingContests => Set<FriendRankingContest>();

        // ── Existentes ────────────────────────────────────────────────────────
        public DbSet<Game> Games { get; set; }

        // ── Catálogo leve para pesquisa ──────────────────────────────────────
        public DbSet<GameSearchCatalog> GameSearchCatalog { get; set; }

        // ── Índice auxiliar por palavras para autocomplete ───────────────────
        public DbSet<GameSearchToken> GameSearchTokens { get; set; }
        public DbSet<CatalogImportRun> CatalogImportRuns => Set<CatalogImportRun>();
        public DbSet<CatalogImportRow> CatalogImportRows => Set<CatalogImportRow>();
        public DbSet<CatalogImportFile> CatalogImportFiles => Set<CatalogImportFile>();
        public DbSet<CatalogPublication> CatalogPublications => Set<CatalogPublication>();
        public DbSet<AdminAuditEntry> AdminAuditEntries => Set<AdminAuditEntry>();

        public DbSet<GameSession> GameSessions { get; set; }
        public DbSet<GameSessionPlayer> GameSessionPlayers { get; set; }
        public DbSet<Match> Matches { get; set; }
        public DbSet<MatchPlayer> MatchPlayers { get; set; }
        public DbSet<MatchExpansion> MatchExpansions { get; set; }
        public DbSet<UserGameLibrary> UserGameLibraries { get; set; }
        public DbSet<RefreshToken> RefreshTokens { get; set; }
        public DbSet<EmailResendLog> EmailResendLogs { get; set; }
        public DbSet<Friendship> Friendships { get; set; }

        // ── Campanhas ─────────────────────────────────────────────────────────
        public DbSet<Campaign> Campaigns { get; set; }
        public DbSet<CampaignMember> CampaignMembers { get; set; }
        public DbSet<CampaignMatch> CampaignMatches { get; set; }
        public DbSet<MatchJournalEntry> MatchJournalEntries { get; set; }

        // ── Recursos dos jogos (links externos) ──────────────────────────────
        public DbSet<GameResource> GameResources { get; set; }
        public DbSet<GameResourceReport> GameResourceReports { get; set; }
        public DbSet<MatchExperiencePublication> MatchExperiencePublications { get; set; }
        public DbSet<ExperienceReport> ExperienceReports { get; set; }
        public DbSet<PublicationPhoto> PublicationPhotos { get; set; }
        public DbSet<UserBlock> UserBlocks { get; set; }
        public DbSet<UserReport> UserReports { get; set; }
        public DbSet<PhotoReport> PhotoReports { get; set; }
        public DbSet<LegalDocument> LegalDocuments { get; set; }
        public DbSet<LegalAcceptance> LegalAcceptances { get; set; }
        public DbSet<PersonalTag> PersonalTags { get; set; }
        public DbSet<LibraryEntryTag> LibraryEntryTags { get; set; }

        protected override void OnModelCreating(
            ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.ConfigureFriendRankings();

            modelBuilder.ApplyConfigurationsFromAssembly(
                typeof(MeepleBoardDbContext).Assembly
            );

            /* =========================================================
               MATCH
            ========================================================== */

            modelBuilder.Entity<Match>(b =>
            {
                b.HasKey(x => x.Id);

                b.HasOne(x => x.Game)
                    .WithMany(g => g.Matches)
                    .HasForeignKey(x => x.GameId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.HasOne(x => x.Winner)
                    .WithMany()
                    .HasForeignKey(x => x.WinnerId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.HasOne(x => x.GameSession)
                    .WithMany(s => s.Matches)
                    .HasForeignKey(x => x.GameSessionId)
                    .OnDelete(DeleteBehavior.SetNull);

                // Relação com CampaignMatch (opcional)
                b.HasMany(x => x.CampaignMatches)
                    .WithOne(cm => cm.Match)
                    .HasForeignKey(cm => cm.MatchId)
                    .OnDelete(DeleteBehavior.Cascade);

                // Entradas de diário
                b.HasMany(x => x.JournalEntries)
                    .WithOne(e => e.Match)
                    .HasForeignKey(e => e.MatchId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.Property(x => x.Notes)
                    .HasMaxLength(2000);

                b.Property(x => x.Tags)
                    .HasMaxLength(500);

                // One match per draft and creator: a repeated or simultaneous save of the same draft cannot create a second one.
                b.HasIndex(x => new { x.CreatorId, x.ClientRequestId })
                    .IsUnique()
                    .HasFilter("[ClientRequestId] IS NOT NULL");
            });

            // 7.4 personal tags: private to their owner. A tag is removed explicitly with the account (no cascade from the
            // user, so there is one cascade path); links go with the collection entry or with the tag.
            modelBuilder.Entity<PersonalTag>(b =>
            {
                b.HasKey(x => x.Id);
                b.Property(x => x.Name).HasMaxLength(PersonalTag.MaxLength).IsRequired();
                b.Property(x => x.NormalizedName).HasMaxLength(PersonalTag.MaxLength).IsRequired();
                b.HasIndex(x => new { x.UserId, x.NormalizedName }).IsUnique();
                b.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            });
            modelBuilder.Entity<LibraryEntryTag>(b =>
            {
                b.HasKey(x => new { x.LibraryEntryId, x.TagId });
                b.HasIndex(x => x.TagId);
                b.HasOne(x => x.LibraryEntry).WithMany().HasForeignKey(x => x.LibraryEntryId).OnDelete(DeleteBehavior.Cascade);
                b.HasOne(x => x.Tag).WithMany(t => t.Entries).HasForeignKey(x => x.TagId).OnDelete(DeleteBehavior.Cascade);
            });

            // Expansions used in a match: they go with the match; a game in use cannot be deleted.
            modelBuilder.Entity<MatchExpansion>(b =>
            {
                b.HasKey(x => new { x.MatchId, x.ExpansionId });
                b.HasIndex(x => x.ExpansionId);
                b.HasOne(x => x.Match).WithMany().HasForeignKey(x => x.MatchId).OnDelete(DeleteBehavior.Cascade);
                b.HasOne(x => x.Expansion).WithMany().HasForeignKey(x => x.ExpansionId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<MatchPlayer>(b =>
            {
                b.HasKey(x => x.Id);

                b.HasIndex(x => new
                {
                    x.MatchId,
                    x.UserId
                })
                .IsUnique();

                b.HasOne(x => x.Match)
                    .WithMany(m => m.MatchPlayers)
                    .HasForeignKey(x => x.MatchId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.User)
                    .WithMany(u => u.Matches)
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            /* =========================================================
               USER GAME LIBRARY
            ========================================================== */

            modelBuilder.Entity<UserGameLibrary>(b =>
            {
                b.HasOne(x => x.User)
                    .WithMany(u => u.UserGameLibraries)
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.Game)
                    .WithMany(g => g.UserGameLibraries)
                    .HasForeignKey(x => x.GameId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            /* =========================================================
               GAME
            ========================================================== */

            modelBuilder.Entity<Game>(b =>
            {
                b.Property(x => x.Description)
                    .HasMaxLength(10_000);

                b.HasMany(g => g.Expansions)
                    .WithOne(g => g.BaseGame)
                    .HasForeignKey(g => g.BaseGameId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            /* =========================================================
               GAME SEARCH CATALOG
            ========================================================== */

            modelBuilder.Entity<GameSearchCatalog>(b =>
            {
                b.HasKey(x => x.Id);

                /*
                 * Cada BGG ID só pode existir uma vez no catálogo.
                 *
                 * Isto evita duplicados durante sincronizações.
                 */
                b.HasIndex(x => x.BggId)
                    .IsUnique();

                /*
                 * Índice principal para autocomplete.
                 *
                 * É particularmente útil para pesquisas por prefixo:
                 *
                 * "ro"
                 * "roo"
                 * "root"
                 */
                b.HasIndex(x => x.NormalizedName);

                /*
                 * Ajuda nos endpoints onde queremos pesquisar
                 * especificamente jogos base ou expansões.
                 */
                b.HasIndex(x => new
                {
                    x.IsExpansion,
                    x.NormalizedName
                });

                /*
                 * Pode ajudar nas operações de atualização do catálogo,
                 * onde precisamos encontrar registos antigos.
                 */
                b.HasIndex(x => x.LastSyncedAt);

                /*
                 * Permite encontrar rapidamente jogos que:
                 *
                 * - ainda nunca foram enriquecidos através do BGG /thing;
                 * - possuem detalhes antigos e precisam de refresh.
                 *
                 * DetailsSyncedAt == null significa que o catálogo pode
                 * conter apenas os dados básicos provenientes do CSV.
                 */
                b.HasIndex(x => x.DetailsSyncedAt);

                /*
                 * Índice específico para o job de enriquecimento do catálogo.
                 *
                 * O job procura apenas registos ainda não enriquecidos e
                 * prioriza os jogos mais conhecidos/relevantes.
                 *
                 * O filtro reduz o índice aos registos com:
                 *
                 *   DetailsSyncedAt IS NULL
                 *
                 * e a ordem das colunas acompanha a prioridade utilizada em
                 * GetCandidatesForEnrichmentAsync:
                 *
                 *   RatingsCount DESC
                 *   BggRank ASC
                 *   AverageRating DESC
                 *   Name ASC
                 *   BggId ASC
                 */
                b.HasIndex(x => new
                {
                    x.RatingsCount,
                    x.BggRank,
                    x.AverageRating,
                    x.Name,
                    x.BggId
                })
                .HasFilter("[DetailsSyncedAt] IS NULL")
                .IsDescending(
                    true,
                    false,
                    true,
                    false,
                    false);

                b.Property(x => x.Name)
                    .IsRequired()
                    .HasMaxLength(500);

                b.Property(x => x.NormalizedName)
                    .IsRequired()
                    .HasMaxLength(500);

                b.Property(x => x.ThumbnailUrl)
                    .HasMaxLength(1000);

                /*
                 * A precisão é mais do que suficiente para ratings
                 * como 8.07069 sem usar um tipo exageradamente grande.
                 */
                b.Property(x => x.AverageRating)
                    .HasPrecision(8, 5);

                /*
                 * Nome explícito da tabela.
                 *
                 * Assim fica claro na BD que esta tabela é apenas
                 * infraestrutura de pesquisa e não a entidade Game.
                 */
                b.ToTable("GameSearchCatalog");
            });

            /* =========================================================
               GAME SEARCH TOKEN
            ========================================================== */

            modelBuilder.Entity<GameSearchToken>(b =>
            {
                /*
                 * Chave natural e compacta da tabela auxiliar.
                 *
                 * Um jogo só pode ter um token por posição lógica.
                 * Evitamos assim um Guid adicional em centenas de milhares
                 * de linhas e o índice extra que essa PK implicaria.
                 */
                b.HasKey(x => new
                {
                    x.BggId,
                    x.Position
                });

                /*
                 * Índice principal para pesquisa por início de palavra.
                 *
                 * Exemplo:
                 * "gal" -> token "galaxy"
                 *
                 * BggId vem a seguir para permitir encontrar rapidamente
                 * os jogos correspondentes aos tokens encontrados.
                 */
                b.HasIndex(x => new
                {
                    x.Token,
                    x.BggId
                });

                /*
                 * Não é necessário um índice separado em BggId:
                 * a chave primária começa por BggId e já cobre esse acesso.
                 */

                b.Property(x => x.Token)
                    .IsRequired()
                    .HasMaxLength(100);

                b.Property(x => x.Position)
                    .IsRequired();

                b.ToTable("GameSearchToken");
            });

            /* ==========================================================
               CATALOGUE IMPORTS (admin upload of the BGG ranks dump)
            ========================================================== */

            modelBuilder.Entity<CatalogImportRun>(b =>
            {
                b.HasKey(x => x.Id);
                b.Property(x => x.FileName).IsRequired().HasMaxLength(255);
                b.Property(x => x.Sha256).IsRequired().HasMaxLength(64).IsFixedLength().IsUnicode(false);
                b.Property(x => x.ErrorCode).HasMaxLength(64).IsUnicode(false);
                b.Property(x => x.Status).HasConversion<int>();
                b.HasIndex(x => x.Sha256);
                b.HasIndex(x => x.CreatedAt);
                // One active import at a time, enforced by the database (not only by the code).
                b.HasIndex(x => x.ActiveSlot).IsUnique().HasFilter("[ActiveSlot] IS NOT NULL");
                b.ToTable("CatalogImportRuns");
            });

            modelBuilder.Entity<CatalogImportRow>(b =>
            {
                b.HasKey(x => new { x.RunId, x.BggId });
                b.Property(x => x.Name).IsRequired().HasMaxLength(500);
                b.Property(x => x.NormalizedName).IsRequired().HasMaxLength(500);
                b.Property(x => x.AverageRating).HasPrecision(8, 5);
                b.ToTable("CatalogImportRows");
            });

            modelBuilder.Entity<CatalogImportFile>(b =>
            {
                b.HasKey(x => x.RunId);
                b.Property(x => x.Content).IsRequired();
                b.ToTable("CatalogImportFiles");
            });

            modelBuilder.Entity<CatalogPublication>(b =>
            {
                b.HasKey(x => x.Id);
                b.Property(x => x.Id).ValueGeneratedNever();
                b.ToTable("CatalogPublication");
                b.HasData(new { Id = 1, PreviousAvailable = false, UpdatedAt = new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc) });
            });

            modelBuilder.Entity<AdminAuditEntry>(b =>
            {
                b.HasKey(x => x.Id);
                b.Property(x => x.Action).IsRequired().HasMaxLength(64).IsUnicode(false);
                b.Property(x => x.TargetType).IsRequired().HasMaxLength(64).IsUnicode(false);
                b.Property(x => x.Outcome).IsRequired().HasMaxLength(32).IsUnicode(false);
                b.Property(x => x.Details).HasMaxLength(AdminAuditEntry.MaxDetails);
                b.HasIndex(x => x.OccurredAt);
                b.HasIndex(x => new { x.TargetType, x.TargetId });
                // Append-only: a trigger refuses UPDATE and DELETE (created in the migration).
                b.ToTable("AdminAuditEntries", t => t.HasTrigger("TR_AdminAuditEntries_AppendOnly"));
            });



            /* =========================================================
               GAME SESSION
            ========================================================== */

            modelBuilder.Entity<GameSession>(b =>
            {
                b.HasKey(x => x.Id);

                b.Property(x => x.Name)
                    .IsRequired()
                    .HasMaxLength(200);

                b.Property(x => x.Location)
                    .HasMaxLength(200);

                b.HasOne(x => x.Organizer)
                    .WithMany()
                    .HasForeignKey(x => x.OrganizerId)
                    .OnDelete(DeleteBehavior.Restrict);

                // Apagar um jogo não apaga sessões: o jogo previsto passa a «por definir».
                b.HasOne(x => x.PlannedGame)
                    .WithMany()
                    .HasForeignKey(x => x.PlannedGameId)
                    .OnDelete(DeleteBehavior.SetNull);

                b.HasMany(x => x.Players)
                    .WithOne(p => p.Session)
                    .HasForeignKey(p => p.SessionId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            modelBuilder.Entity<GameResource>(b =>
            {
                b.HasOne(r => r.Game).WithMany().HasForeignKey(r => r.GameId).OnDelete(DeleteBehavior.Cascade);
                b.HasOne(r => r.SuggestedBy).WithMany().HasForeignKey(r => r.SuggestedById).OnDelete(DeleteBehavior.SetNull);
                b.HasIndex(r => new { r.GameId, r.Status });
            });

            // One publication per diary entry, removed with it; reports go with the publication.
            modelBuilder.Entity<MatchExperiencePublication>(b =>
            {
                b.HasOne(p => p.JournalEntry).WithMany().HasForeignKey(p => p.JournalEntryId).OnDelete(DeleteBehavior.Cascade);
                b.HasIndex(p => p.JournalEntryId).IsUnique();
            });

            // Published photos go with the publication (and so with the diary entry); a photo deleted from the diary is removed
            // here by the service, since the diary keeps its photos as references, not rows.
            modelBuilder.Entity<PublicationPhoto>(b =>
            {
                b.HasOne(p => p.Publication).WithMany(p => p.Photos).HasForeignKey(p => p.PublicationId).OnDelete(DeleteBehavior.Cascade);
                b.HasIndex(p => new { p.PublicationId, p.PhotoUrl }).IsUnique();
            });

            modelBuilder.Entity<ExperienceReport>(b =>
            {
                b.HasOne(r => r.Publication).WithMany(p => p.Reports).HasForeignKey(r => r.PublicationId).OnDelete(DeleteBehavior.Cascade);
                b.HasOne(r => r.Reporter).WithMany().HasForeignKey(r => r.ReporterId).OnDelete(DeleteBehavior.Restrict);
                b.HasIndex(r => new { r.PublicationId, r.ReporterId });
            });

            // C12/D8: published versions of the legal documents and who accepted which version, when.
            modelBuilder.Entity<LegalDocument>(b =>
            {
                b.Property(x => x.Version).HasMaxLength(40).IsRequired();
                b.Property(x => x.Title).HasMaxLength(120).IsRequired();
                b.Property(x => x.Url).HasMaxLength(400).IsRequired();
                b.HasIndex(x => new { x.Kind, x.Version }).IsUnique();
            });
            modelBuilder.Entity<LegalAcceptance>(b =>
            {
                b.Property(x => x.Version).HasMaxLength(40).IsRequired();
                b.Property(x => x.Source).HasMaxLength(20).IsRequired();
                b.HasOne<LegalDocument>().WithMany().HasForeignKey(x => x.LegalDocumentId).OnDelete(DeleteBehavior.Restrict);
                b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
                b.HasIndex(x => new { x.UserId, x.LegalDocumentId }).IsUnique();
            });

            modelBuilder.Entity<UserBlock>(b =>
            {
                b.HasKey(x => new { x.BlockerId, x.BlockedId });
                b.HasOne(x => x.Blocker).WithMany().HasForeignKey(x => x.BlockerId).OnDelete(DeleteBehavior.Restrict);
                b.HasOne(x => x.Blocked).WithMany().HasForeignKey(x => x.BlockedId).OnDelete(DeleteBehavior.Restrict);
                b.HasIndex(x => x.BlockedId);
            });

            modelBuilder.Entity<UserReport>(b =>
            {
                b.HasOne(r => r.Reporter).WithMany().HasForeignKey(r => r.ReporterId).OnDelete(DeleteBehavior.Restrict);
                b.HasOne(r => r.ReportedUser).WithMany().HasForeignKey(r => r.ReportedUserId).OnDelete(DeleteBehavior.Restrict);
                b.HasIndex(r => new { r.ReportedUserId, r.ReporterId });
            });

            modelBuilder.Entity<PhotoReport>(b =>
            {
                b.HasOne(r => r.Reporter).WithMany().HasForeignKey(r => r.ReporterId).OnDelete(DeleteBehavior.Restrict);
                b.HasOne(r => r.JournalEntry).WithMany().HasForeignKey(r => r.JournalEntryId).OnDelete(DeleteBehavior.Cascade);
                b.HasIndex(r => new { r.JournalEntryId, r.ReporterId });
            });

            modelBuilder.Entity<GameResourceReport>(b =>
            {
                b.HasOne(r => r.Resource).WithMany(r => r.Reports).HasForeignKey(r => r.ResourceId).OnDelete(DeleteBehavior.Cascade);
                b.HasOne(r => r.User).WithMany().HasForeignKey(r => r.UserId).OnDelete(DeleteBehavior.Restrict);
                b.HasIndex(r => new { r.ResourceId, r.UserId });
            });

            modelBuilder.Entity<GameSessionPlayer>(b =>
            {
                b.HasKey(x => x.Id);

                b.HasIndex(x => new
                {
                    x.SessionId,
                    x.UserId
                })
                .IsUnique();

                b.HasOne(x => x.Session)
                    .WithMany(s => s.Players)
                    .HasForeignKey(x => x.SessionId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.User)
                    .WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.Property(x => x.JoinedAt)
                    .IsRequired();
            });

            /* =========================================================
               REFRESH TOKENS
            ========================================================== */

            modelBuilder.Entity<RefreshToken>(b =>
            {
                b.HasOne(x => x.User)
                    .WithMany(u => u.RefreshTokens)
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            /* =========================================================
               FRIENDSHIPS
            ========================================================== */

            modelBuilder.Entity<Friendship>(b =>
            {
                b.HasKey(x => x.Id);

                b.HasIndex(x => new
                {
                    x.UserAId,
                    x.UserBId
                })
                .IsUnique();

                b.ToTable(t =>
                    t.HasCheckConstraint(
                        "CK_Friendship_UserA_Not_UserB",
                        "[UserAId] <> [UserBId]"
                    ));

                b.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(x => x.UserAId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(x => x.UserBId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.HasOne<User>()
                    .WithMany()
                    .HasForeignKey(x => x.InitiatorId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.Property(x => x.Status)
                    .IsRequired();

                b.Property(x => x.CreatedAt)
                    .IsRequired();
            });

            /* =========================================================
               CAMPAIGN
            ========================================================== */

            modelBuilder.Entity<Campaign>(b =>
            {
                b.HasKey(x => x.Id);

                b.Property(x => x.Name)
                    .IsRequired()
                    .HasMaxLength(200);

                b.Property(x => x.Notes)
                    .HasMaxLength(5000);

                b.HasOne(x => x.Game)
                    .WithMany()
                    .HasForeignKey(x => x.GameId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.HasOne(x => x.Creator)
                    .WithMany()
                    .HasForeignKey(x => x.CreatorId)
                    .OnDelete(DeleteBehavior.Restrict);

                b.HasMany(x => x.Members)
                    .WithOne(m => m.Campaign)
                    .HasForeignKey(m => m.CampaignId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasMany(x => x.CampaignMatches)
                    .WithOne(cm => cm.Campaign)
                    .HasForeignKey(cm => cm.CampaignId)
                    .OnDelete(DeleteBehavior.Cascade);
            });

            /* =========================================================
               CAMPAIGN MEMBER
            ========================================================== */

            modelBuilder.Entity<CampaignMember>(b =>
            {
                b.HasKey(x => x.Id);

                // Índice: um utilizador por campanha.
                b.HasIndex(x => new
                {
                    x.CampaignId,
                    x.UserId
                });

                b.HasOne(x => x.Campaign)
                    .WithMany(c => c.Members)
                    .HasForeignKey(x => x.CampaignId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.User)
                    .WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            /* =========================================================
               CAMPAIGN MATCH
            ========================================================== */

            modelBuilder.Entity<CampaignMatch>(b =>
            {
                b.HasKey(x => x.Id);

                // Uma partida só pode estar associada uma vez à mesma campanha.
                b.HasIndex(x => new
                {
                    x.CampaignId,
                    x.MatchId
                })
                .IsUnique();

                b.Property(x => x.SessionTitle)
                    .HasMaxLength(200);

                b.HasOne(x => x.Campaign)
                    .WithMany(c => c.CampaignMatches)
                    .HasForeignKey(x => x.CampaignId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.Match)
                    .WithMany(m => m.CampaignMatches)
                    .HasForeignKey(x => x.MatchId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            /* =========================================================
               MATCH JOURNAL ENTRY
            ========================================================== */

            modelBuilder.Entity<MatchJournalEntry>(b =>
            {
                b.HasKey(x => x.Id);

                // Um jogador só pode ter uma entrada por partida.
                b.HasIndex(x => new
                {
                    x.MatchId,
                    x.UserId
                })
                .IsUnique();

                b.Property(x => x.Notes)
                    .HasMaxLength(3000);

                b.Property(x => x.Tags)
                    .HasMaxLength(500);

                b.Property(x => x.PhotoUrlsJson)
                    .HasMaxLength(5000);

                b.HasOne(x => x.Match)
                    .WithMany(m => m.JournalEntries)
                    .HasForeignKey(x => x.MatchId)
                    .OnDelete(DeleteBehavior.Cascade);

                b.HasOne(x => x.User)
                    .WithMany()
                    .HasForeignKey(x => x.UserId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
        }
    }
}