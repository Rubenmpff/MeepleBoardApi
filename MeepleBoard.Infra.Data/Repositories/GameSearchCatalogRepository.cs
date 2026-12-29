using MeepleBoard.Domain.Entities;
using MeepleBoard.Domain.Interfaces;
using MeepleBoard.Infra.Data.Context;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using System.Data;

namespace MeepleBoard.Infra.Data.Repositories
{
    public class GameSearchCatalogRepository
        : IGameSearchCatalogRepository
    {
        private const int MaxSearchLimit = 100;
        private const int SqlBatchSize = 200;
        private const int MaximumNameLength = 500;
        private const int MaximumTokenLength = 100;

        private readonly MeepleBoardDbContext _context;

        public GameSearchCatalogRepository(
            MeepleBoardDbContext context)
        {
            _context = context;
        }

        public async Task<GameSearchCatalog?> GetByBggIdAsync(
            int bggId,
            CancellationToken cancellationToken = default)
        {
            if (bggId <= 0)
            {
                return null;
            }

            return await _context.GameSearchCatalog
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.BggId == bggId,
                    cancellationToken);
        }

        public async Task<Dictionary<int, GameSearchCatalog>> GetByBggIdsAsync(
            IReadOnlyCollection<int> bggIds,
            CancellationToken cancellationToken = default)
        {
            if (bggIds == null ||
                bggIds.Count == 0)
            {
                return new Dictionary<int, GameSearchCatalog>();
            }

            var ids =
                bggIds
                    .Where(x => x > 0)
                    .Distinct()
                    .ToArray();

            if (ids.Length == 0)
            {
                return new Dictionary<int, GameSearchCatalog>();
            }

            var result =
                new Dictionary<int, GameSearchCatalog>(
                    ids.Length);

            foreach (var batch in ids.Chunk(SqlBatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();

                var games =
                    await _context.GameSearchCatalog
                        .Where(x =>
                            EF.Constant(batch)
                                .Contains(x.BggId))
                        .ToListAsync(
                            cancellationToken);

                foreach (var game in games)
                {
                    result[game.BggId] = game;
                }
            }

            return result;
        }

        public async Task<HashSet<int>> GetMatchingBggIdsAsync(
            string normalizedQuery,
            CancellationToken cancellationToken = default)
        {
            var searchTerm = normalizedQuery?.Trim() ?? "";
            if (searchTerm.Length < 2 || searchTerm.Length > MaximumNameLength) return [];
            var sql = CandidatesSql + "SELECT m.[BggId] AS [Value] FROM #SearchMatches AS m OPTION (RECOMPILE);";
            var ids = await _context.Database
                .SqlQueryRaw<int>(sql, SearchParameters(searchTerm, null, null, null).ToArray<object>())
                .ToListAsync(cancellationToken);
            return ids.ToHashSet();
        }

        public async Task<List<GameSearchCatalog>> SearchAsync(
            string normalizedQuery,
            int offset = 0,
            int limit = 10,
            bool? isExpansion = null,
            int? playerCount = null,
            double? minBggRating = null,
            string sort = "relevance",
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(normalizedQuery))
            {
                return new List<GameSearchCatalog>();
            }

            var searchTerm = normalizedQuery.Trim();

            if (searchTerm.Length < 2 ||
                searchTerm.Length > MaximumNameLength)
            {
                return new List<GameSearchCatalog>();
            }

            var safeOffset = Math.Max(0, offset);

            var safeLimit = Math.Clamp(
                limit,
                1,
                MaxSearchLimit);

            var normalizedSort = NormalizeSort(sort);

            /*
             * Escapamos os caracteres especiais do LIKE para que a pesquisa
             * trate %, _, [ e \ como texto normal introduzido pelo utilizador.
             */
            var titlePrefix = EscapeLikePattern(searchTerm) + "%";
            var tokenPrefix = EscapeLikePattern(searchTerm) + "%";

            /*
             * A ordenação é escolhida apenas entre valores internos conhecidos.
             * Nunca é inserido SQL fornecido pelo utilizador.
             */
            var orderBy = normalizedSort switch
            {
                "most_known" => """
                    ISNULL(g.[RatingsCount], 0) DESC,
                    CASE WHEN g.[NormalizedName] = @searchTerm THEN 1 ELSE 0 END DESC,
                    m.[MatchType] DESC,
                    ISNULL(g.[BggRank], 2147483647) ASC,
                    ISNULL(g.[AverageRating], 0) DESC,
                    g.[Name] ASC,
                    g.[BggId] ASC
                    """,

                "bgg_rating" => """
                    ISNULL(g.[AverageRating], 0) DESC,
                    ISNULL(g.[RatingsCount], 0) DESC,
                    CASE WHEN g.[NormalizedName] = @searchTerm THEN 1 ELSE 0 END DESC,
                    m.[MatchType] DESC,
                    ISNULL(g.[BggRank], 2147483647) ASC,
                    g.[Name] ASC,
                    g.[BggId] ASC
                    """,

                "year_desc" => """
                    ISNULL(g.[YearPublished], -2147483648) DESC,
                    CASE WHEN g.[NormalizedName] = @searchTerm THEN 1 ELSE 0 END DESC,
                    m.[MatchType] DESC,
                    ISNULL(g.[RatingsCount], 0) DESC,
                    ISNULL(g.[BggRank], 2147483647) ASC,
                    g.[Name] ASC,
                    g.[BggId] ASC
                    """,

                "name_asc" => """
                    g.[Name] ASC,
                    CASE WHEN g.[NormalizedName] = @searchTerm THEN 1 ELSE 0 END DESC,
                    m.[MatchType] DESC,
                    ISNULL(g.[RatingsCount], 0) DESC,
                    g.[BggId] ASC
                    """,

                _ => """
                    CASE WHEN g.[NormalizedName] = @searchTerm THEN 1 ELSE 0 END DESC,
                    m.[MatchType] DESC,
                    ISNULL(g.[RatingsCount], 0) DESC,
                    ISNULL(g.[BggRank], 2147483647) ASC,
                    ISNULL(g.[AverageRating], 0) DESC,
                    g.[Name] ASC,
                    g.[BggId] ASC
                    """
            };

            /*
             * Materializamos primeiro os candidatos numa tabela temporária.
             *
             * Razão:
             * - os dois ramos (NormalizedName e Token) conseguem usar os seus índices;
             * - eliminamos duplicados antes do JOIN/ranking;
             * - o SQL Server obtém estatísticas reais sobre #SearchMatches;
             * - evitamos o plano instável observado com UNION ALL + GROUP BY + JOIN
             *   dentro do mesmo CTE;
             * - título tem prioridade sobre token (MatchType 2 > 1).
             */
            var sql = CandidatesSql + """
                SELECT
                    g.[Id],
                    g.[AverageRating],
                    g.[BggId],
                    g.[BggRank],
                    g.[CreatedAt],
                    g.[DetailsSyncedAt],
                    g.[IsCooperative],
                    g.[IsExpansion],
                    g.[LastSyncedAt],
                    g.[MaxPlayers],
                    g.[MinPlayers],
                    g.[Name],
                    g.[NormalizedName],
                    g.[RatingsCount],
                    g.[SupportsCampaign],
                    g.[ThumbnailUrl],
                    g.[YearPublished]
                """ + FilteredMatchesSql + $"""
                ORDER BY
                    {orderBy}
                OFFSET @offset ROWS
                FETCH NEXT @limit ROWS ONLY
                OPTION (RECOMPILE);
                """;

            var parameters = SearchParameters(searchTerm, isExpansion, playerCount, minBggRating)
                .Append(new SqlParameter("@offset", SqlDbType.Int) { Value = safeOffset })
                .Append(new SqlParameter("@limit", SqlDbType.Int) { Value = safeLimit })
                .ToArray();

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                await LogSearchDiagnosticsAsync(
                    titlePrefix,
                    tokenPrefix,
                    cancellationToken);

                Console.WriteLine(
                    $"[SEARCH] Repository START | query={searchTerm} | offset={safeOffset} | limit={safeLimit} | sort={normalizedSort}");

                Console.WriteLine(
                    $"[SEARCH] SQL START | query={searchTerm}");

                var stopwatch = System.Diagnostics.Stopwatch.StartNew();

                var results = await _context.GameSearchCatalog
                    .FromSqlRaw(
                        sql,
                        parameters)
                    .AsNoTracking()
                    .ToListAsync(
                        cancellationToken);

                stopwatch.Stop();

                Console.WriteLine(
                    $"[SEARCH] SQL END | query={searchTerm} | {stopwatch.ElapsedMilliseconds}ms | count={results.Count}");

                Console.WriteLine(
                    $"[SEARCH] Repository END | query={searchTerm} | offset={safeOffset} | count={results.Count}");

                return results;
            }
            catch (SqlException ex)
                when (
                    cancellationToken.IsCancellationRequested &&
                    ex.Message.Contains(
                        "Operation cancelled by user",
                        StringComparison.OrdinalIgnoreCase))
            {
                throw new OperationCanceledException(
                    "A pesquisa foi cancelada porque o pedido deixou de ser atual.",
                    ex,
                    cancellationToken);
            }
        }


        /// <summary>Candidates for a search term: names first (MatchType 2), then word starts (1), without duplicates.</summary>
        private const string CandidatesSql = """
                SET NOCOUNT ON;

                CREATE TABLE #SearchMatches
                (
                    [BggId] INT NOT NULL PRIMARY KEY,
                    [MatchType] TINYINT NOT NULL
                );

                INSERT INTO #SearchMatches
                (
                    [BggId],
                    [MatchType]
                )
                SELECT
                    c.[BggId],
                    CAST(2 AS tinyint)
                FROM [dbo].[GameSearchCatalog] AS c
                WHERE c.[NormalizedName] LIKE @titlePrefix ESCAPE '\';

                INSERT INTO #SearchMatches
                (
                    [BggId],
                    [MatchType]
                )
                SELECT DISTINCT
                    t.[BggId],
                    CAST(1 AS tinyint)
                FROM [dbo].[GameSearchToken] AS t
                WHERE t.[Token] LIKE @tokenPrefix ESCAPE '\'
                  AND NOT EXISTS
                  (
                      SELECT 1
                      FROM #SearchMatches AS existing
                      WHERE existing.[BggId] = t.[BggId]
                  );

                """;

        /// <summary>The same filters for the page and for the total (FILT-TOTAL01).</summary>
        private const string FilteredMatchesSql = """
                FROM #SearchMatches AS m
                INNER JOIN [dbo].[GameSearchCatalog] AS g
                    ON g.[BggId] = m.[BggId]
                WHERE
                    (
                        @isExpansion IS NULL
                        OR g.[IsExpansion] = @isExpansion
                    )
                    AND
                    (
                        @playerCount IS NULL
                        OR @playerCount <= 0
                        OR
                        (
                            @playerCount = 5
                            AND g.[MinPlayers] IS NOT NULL
                            AND g.[MaxPlayers] IS NOT NULL
                            AND g.[MaxPlayers] >= 5
                        )
                        OR
                        (
                            @playerCount <> 5
                            AND @playerCount > 0
                            AND g.[MinPlayers] IS NOT NULL
                            AND g.[MaxPlayers] IS NOT NULL
                            AND g.[MinPlayers] <= @playerCount
                            AND g.[MaxPlayers] >= @playerCount
                        )
                    )
                    AND
                    (
                        @minBggRating IS NULL
                        OR
                        (
                            g.[AverageRating] IS NOT NULL
                            AND g.[AverageRating] >= @minBggRating
                        )
                    )
                """;

        private static IEnumerable<SqlParameter> SearchParameters(string searchTerm, bool? isExpansion, int? playerCount, double? minBggRating)
        {
            var titlePrefix = EscapeLikePattern(searchTerm) + "%";
            var tokenPrefix = EscapeLikePattern(searchTerm) + "%";
            return new[]
            {
                new SqlParameter(
                    "@titlePrefix",
                    SqlDbType.NVarChar,
                    MaximumNameLength + 1)
                {
                    Value = titlePrefix
                },

                new SqlParameter(
                    "@tokenPrefix",
                    SqlDbType.NVarChar,
                    MaximumTokenLength + 1)
                {
                    Value = tokenPrefix
                },

                new SqlParameter(
                    "@searchTerm",
                    SqlDbType.NVarChar,
                    MaximumNameLength)
                {
                    Value = searchTerm
                },

                new SqlParameter(
                    "@isExpansion",
                    SqlDbType.Bit)
                {
                    Value = isExpansion.HasValue
                        ? isExpansion.Value
                        : DBNull.Value
                },

                new SqlParameter(
                    "@playerCount",
                    SqlDbType.Int)
                {
                    Value = playerCount.HasValue
                        ? playerCount.Value
                        : DBNull.Value
                },

                new SqlParameter(
                    "@minBggRating",
                    SqlDbType.Float)
                {
                    Value = minBggRating.HasValue
                        ? minBggRating.Value
                        : DBNull.Value
                }
            };
        }

        /// <summary>
        /// FILT-TOTAL01: how many catalog games the search finds with the same candidates and filters as SearchAsync.
        /// </summary>
        public async Task<int> CountAsync(
            string normalizedQuery,
            bool? isExpansion = null,
            int? playerCount = null,
            double? minBggRating = null,
            CancellationToken cancellationToken = default)
        {
            var searchTerm = normalizedQuery?.Trim() ?? "";
            if (searchTerm.Length < 2 || searchTerm.Length > MaximumNameLength) return 0;
            var sql = CandidatesSql + "SELECT COUNT(*) AS [Value]\n" + FilteredMatchesSql + "OPTION (RECOMPILE);";
            try
            {
                var rows = await _context.Database
                    .SqlQueryRaw<int>(sql, SearchParameters(searchTerm, isExpansion, playerCount, minBggRating).ToArray<object>())
                    .ToListAsync(cancellationToken);
                return rows.Count == 0 ? 0 : rows[0];
            }
            catch (SqlException ex)
                when (cancellationToken.IsCancellationRequested &&
                      ex.Message.Contains("Operation cancelled by user", StringComparison.OrdinalIgnoreCase))
            {
                throw new OperationCanceledException("A contagem foi cancelada porque o pedido deixou de ser atual.", ex, cancellationToken);
            }
        }

        private async Task LogSearchDiagnosticsAsync(
            string titlePrefix,
            string tokenPrefix,
            CancellationToken cancellationToken)
        {
            var connection =
                _context.Database.GetDbConnection();

            var openedHere = false;

            try
            {
                if (connection.State != ConnectionState.Open)
                {
                    var openWatch =
                        System.Diagnostics.Stopwatch.StartNew();

                    await connection.OpenAsync(
                        cancellationToken);

                    openWatch.Stop();

                    openedHere = true;

                    Console.WriteLine(
                        $"[SEARCH-DIAG] CONNECTION OPEN | {openWatch.ElapsedMilliseconds}ms");
                }
                else
                {
                    Console.WriteLine(
                        "[SEARCH-DIAG] CONNECTION ALREADY OPEN");
                }

                await using (
                    var titleCommand =
                        connection.CreateCommand())
                {
                    titleCommand.CommandText =
                        """
                        SELECT COUNT_BIG(*)
                        FROM [dbo].[GameSearchCatalog] AS c
                        WHERE c.[NormalizedName] LIKE @titlePrefix ESCAPE '\';
                        """;

                    var parameter =
                        titleCommand.CreateParameter();

                    parameter.ParameterName =
                        "@titlePrefix";

                    parameter.DbType =
                        DbType.String;

                    parameter.Size =
                        MaximumNameLength + 1;

                    parameter.Value =
                        titlePrefix;

                    titleCommand.Parameters.Add(
                        parameter);

                    var watch =
                        System.Diagnostics.Stopwatch.StartNew();

                    var count =
                        Convert.ToInt64(
                            await titleCommand.ExecuteScalarAsync(
                                cancellationToken));

                    watch.Stop();

                    Console.WriteLine(
                        $"[SEARCH-DIAG] TITLE PREFIX | {watch.ElapsedMilliseconds}ms | count={count}");
                }

                await using (
                    var tokenCommand =
                        connection.CreateCommand())
                {
                    tokenCommand.CommandText =
                        """
                        SELECT COUNT_BIG(*)
                        FROM [dbo].[GameSearchToken] AS t
                        WHERE t.[Token] LIKE @tokenPrefix ESCAPE '\';
                        """;

                    var parameter =
                        tokenCommand.CreateParameter();

                    parameter.ParameterName =
                        "@tokenPrefix";

                    parameter.DbType =
                        DbType.String;

                    parameter.Size =
                        MaximumTokenLength + 1;

                    parameter.Value =
                        tokenPrefix;

                    tokenCommand.Parameters.Add(
                        parameter);

                    var watch =
                        System.Diagnostics.Stopwatch.StartNew();

                    var count =
                        Convert.ToInt64(
                            await tokenCommand.ExecuteScalarAsync(
                                cancellationToken));

                    watch.Stop();

                    Console.WriteLine(
                        $"[SEARCH-DIAG] TOKEN PREFIX | {watch.ElapsedMilliseconds}ms | count={count}");
                }
            }
            catch (Exception ex)
                when (
                    ex is not OperationCanceledException)
            {
                /*
                 * Diagnóstico nunca deve impedir a pesquisa real.
                 */
                Console.WriteLine(
                    $"[SEARCH-DIAG] FAILED | {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                if (openedHere &&
                    connection.State ==
                    ConnectionState.Open)
                {
                    await connection.CloseAsync();
                }
            }
        }

        public async Task<List<GameSearchCatalog>> GetCandidatesForEnrichmentAsync(
            int limit,
            CancellationToken cancellationToken = default)
        {
            var safeLimit =
                Math.Clamp(
                    limit,
                    1,
                    10_000);

            return await _context.GameSearchCatalog
                .AsNoTracking()
                .Where(game =>
                    game.DetailsSyncedAt == null)
                .OrderByDescending(game =>
                    game.RatingsCount ?? 0)
                .ThenBy(game =>
                    game.BggRank ?? int.MaxValue)
                .ThenByDescending(game =>
                    game.AverageRating ?? 0)
                .ThenBy(game =>
                    game.Name)
                .ThenBy(game =>
                    game.BggId)
                .Take(safeLimit)
                .ToListAsync(
                    cancellationToken);
        }

        public async Task AddAsync(
            GameSearchCatalog game,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(game);

            await _context.GameSearchCatalog
                .AddAsync(
                    game,
                    cancellationToken);
        }

        public async Task AddRangeAsync(
            IEnumerable<GameSearchCatalog> games,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(games);

            await _context.GameSearchCatalog
                .AddRangeAsync(
                    games,
                    cancellationToken);
        }

        public Task UpdateAsync(
            GameSearchCatalog game,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(game);

            _context.GameSearchCatalog.Update(
                game);

            return Task.CompletedTask;
        }

        /// <summary>
        /// Saves tracked changes (detail enrichment) under the shared catalogue lock, so a publication or restore of the
        /// catalogue, which takes the lock exclusively, never runs in the middle of this commit.
        /// </summary>
        public async Task<int> CommitAsync(
            CancellationToken cancellationToken = default)
        {
            if (!_context.Database.IsSqlServer() || _context.Database.CurrentTransaction != null)
                return await _context.SaveChangesAsync(cancellationToken);
            var strategy = _context.Database.CreateExecutionStrategy();
            return await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
                await CatalogTables.AcquireLockAsync(
                    (SqlConnection)_context.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(),
                    exclusive: false, TimeSpan.FromSeconds(60), cancellationToken);
                // Accept: a retry after a lost connection saves the same tracked changes again.
                var saved = await _context.SaveChangesAsync(acceptAllChangesOnSuccess: false, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                _context.ChangeTracker.AcceptAllChanges();
                return saved;
            });
        }

        public void ClearTracking()
        {
            _context.ChangeTracker.Clear();
        }

        private static string EscapeLikePattern(
            string value)
        {
            ArgumentNullException.ThrowIfNull(value);

            return value
                .Replace(@"\", @"\\")
                .Replace("%", @"\%")
                .Replace("_", @"\_")
                .Replace("[", @"\[");
        }

        private static string NormalizeSort(
            string? sort)
        {
            return sort?
                .Trim()
                .ToLowerInvariant() switch
            {
                "most_known" => "most_known",
                "bgg_rating" => "bgg_rating",
                "year_desc" => "year_desc",
                "name_asc" => "name_asc",
                _ => "relevance"
            };
        }
    }
}