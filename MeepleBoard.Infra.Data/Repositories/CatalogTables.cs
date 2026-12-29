using MeepleBoard.Domain.Entities;
using Microsoft.Data.SqlClient;
using System.Data;

namespace MeepleBoard.Infra.Data.Repositories
{
    /// <summary>
    /// The public catalogue tables, their shadow copies and the operations that keep them consistent:
    /// - "_Next" receives a new catalogue while the public one keeps serving searches;
    /// - "_Old" keeps the previous catalogue after a publication, so it can be restored;
    /// - publishing and restoring are ALTER TABLE ... SWITCH (metadata only) inside one transaction.
    /// Shadow tables are cloned from the live ones each time (columns and every index), so they always match the
    /// current schema, whatever later migrations change. Table names are constants: no input reaches the SQL.
    /// </summary>
    internal static class CatalogTables
    {
        public const string Catalog = "GameSearchCatalog";
        public const string Tokens = "GameSearchToken";
        public const string Next = "_Next";
        public const string Old = "_Old";
        /// <summary>Scratch tables of restore and token rebuild, so neither touches a catalogue waiting to be published.</summary>
        public const string Swap = "_Swap";
        public const string LockResource = "MeepleBoard:catalog";

        private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
        {
            Catalog, Tokens, Catalog + Next, Tokens + Next, Catalog + Old, Tokens + Old, Catalog + Swap, Tokens + Swap,
        };

        public static string Name(string table)
        {
            if (!Known.Contains(table)) throw new ArgumentOutOfRangeException(nameof(table));
            return "[dbo].[" + table + "]";
        }

        /// <summary>Drops <paramref name="target"/> if present and recreates it empty, with the columns and indexes of <paramref name="source"/>.</summary>
        public static async Task CloneAsync(SqlConnection connection, SqlTransaction? transaction, string source, string target, CancellationToken ct)
        {
            Name(source); Name(target);
            const string sql = """
                SET QUOTED_IDENTIFIER ON; SET ANSI_NULLS ON; SET ANSI_PADDING ON; SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON;
                DECLARE @ddl NVARCHAR(MAX) = CONCAT(N'DROP TABLE IF EXISTS dbo.', QUOTENAME(@target), N'; SELECT TOP 0 * INTO dbo.', QUOTENAME(@target), N' FROM dbo.', QUOTENAME(@source), N';');
                SELECT @ddl += CONCAT(N' ',
                    CASE WHEN i.is_primary_key = 1
                         THEN CONCAT(N'ALTER TABLE dbo.', QUOTENAME(@target), N' ADD CONSTRAINT ', QUOTENAME(@target + N'_' + i.name), N' PRIMARY KEY ', i.type_desc COLLATE DATABASE_DEFAULT, N' (')
                         ELSE CONCAT(N'CREATE ', CASE WHEN i.is_unique = 1 THEN N'UNIQUE ' END, i.type_desc COLLATE DATABASE_DEFAULT, N' INDEX ', QUOTENAME(i.name), N' ON dbo.', QUOTENAME(@target), N' (') END,
                    (SELECT STRING_AGG(CONCAT(QUOTENAME(c.name), CASE WHEN ic.is_descending_key = 1 THEN N' DESC' END), N', ') WITHIN GROUP (ORDER BY ic.key_ordinal)
                       FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                      WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0), N')',
                    (SELECT N' INCLUDE (' + STRING_AGG(QUOTENAME(c.name), N', ') + N')'
                       FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                      WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1),
                    CASE WHEN i.has_filter = 1 THEN N' WHERE ' + i.filter_definition END, N';')
                  FROM sys.indexes i
                 WHERE i.object_id = OBJECT_ID(N'dbo.' + QUOTENAME(@source)) AND i.index_id > 0 AND i.is_hypothetical = 0
                 ORDER BY i.index_id;
                EXEC sys.sp_executesql @ddl;
                """;
            await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = 120 };
            command.Parameters.Add(new SqlParameter("@source", SqlDbType.NVarChar, 128) { Value = source });
            command.Parameters.Add(new SqlParameter("@target", SqlDbType.NVarChar, 128) { Value = target });
            await command.ExecuteNonQueryAsync(ct);
        }

        /// <summary>
        /// Metadata-only move of all rows from one table to another (the target must be empty and identical).
        /// Low priority: it waits for running searches instead of making new ones queue behind it, and gives up
        /// (rolling the whole transaction back) after one minute.
        /// </summary>
        public static string Switch(string from, string to) =>
            $"ALTER TABLE {Name(from)} SWITCH TO {Name(to)} WITH (WAIT_AT_LOW_PRIORITY (MAX_DURATION = 1 MINUTES, ABORT_AFTER_WAIT = SELF));";

        public static async Task<bool> ExistsAsync(SqlConnection connection, SqlTransaction? transaction, string table, CancellationToken ct)
        {
            Name(table);
            await using var command = new SqlCommand("SELECT CASE WHEN OBJECT_ID(N'dbo.' + QUOTENAME(@t), N'U') IS NULL THEN 0 ELSE 1 END;", connection, transaction);
            command.Parameters.Add(new SqlParameter("@t", SqlDbType.NVarChar, 128) { Value = table });
            return (int)(await command.ExecuteScalarAsync(ct))! == 1;
        }

        public static async Task<int> CountAsync(SqlConnection connection, SqlTransaction? transaction, string table, CancellationToken ct)
        {
            if (!await ExistsAsync(connection, transaction, table, ct)) return 0;
            await using var command = new SqlCommand($"SELECT COUNT_BIG(*) FROM {Name(table)};", connection, transaction) { CommandTimeout = 120 };
            return (int)(long)(await command.ExecuteScalarAsync(ct))!;
        }

        public static async Task ExecuteAsync(SqlConnection connection, SqlTransaction? transaction, string sql, CancellationToken ct, int timeoutSeconds = 300)
        {
            await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = timeoutSeconds };
            await command.ExecuteNonQueryAsync(ct);
        }

        /// <summary>
        /// Catalogue lock, held by the transaction. Publishing, restoring and rebuilding tokens take it exclusively;
        /// details enrichment takes it shared around its writes, so neither overwrites the other.
        /// </summary>
        public static async Task AcquireLockAsync(SqlConnection connection, SqlTransaction transaction, bool exclusive, TimeSpan timeout, CancellationToken ct)
        {
            await using var command = new SqlCommand("""
                DECLARE @r INT;
                EXEC @r = sys.sp_getapplock @Resource = @resource, @LockMode = @mode, @LockOwner = N'Transaction', @LockTimeout = @timeout;
                SELECT @r;
                """, connection, transaction) { CommandTimeout = (int)timeout.TotalSeconds + 30 };
            command.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, 255) { Value = LockResource });
            command.Parameters.Add(new SqlParameter("@mode", SqlDbType.NVarChar, 32) { Value = exclusive ? "Exclusive" : "Shared" });
            command.Parameters.Add(new SqlParameter("@timeout", SqlDbType.Int) { Value = (int)timeout.TotalMilliseconds });
            var result = (int)(await command.ExecuteScalarAsync(ct))!;
            if (result < 0) throw new CatalogImportException("catalog_busy");
        }

        /// <summary>
        /// Writes search tokens for every row of <paramref name="sourceTable"/> into <paramref name="destinationTable"/>,
        /// with the same rule as before: words after the first (already covered by NormalizedName), 2–100 characters,
        /// keyed by BGG id and position.
        /// </summary>
        public static async Task<int> WriteTokensAsync(SqlConnection connection, SqlTransaction? transaction, string sourceTable, string destinationTable, int maximumTokenLength, CancellationToken ct)
        {
            const int batchSize = 2_000;
            var table = new DataTable();
            table.Columns.Add("BggId", typeof(int));
            table.Columns.Add("Token", typeof(string));
            table.Columns.Add("Position", typeof(short));
            using var bulkCopy = new SqlBulkCopy(connection, SqlBulkCopyOptions.TableLock, transaction)
            {
                DestinationTableName = Name(destinationTable), BulkCopyTimeout = 300, BatchSize = batchSize, EnableStreaming = true,
            };
            bulkCopy.ColumnMappings.Add("BggId", "BggId");
            bulkCopy.ColumnMappings.Add("Token", "Token");
            bulkCopy.ColumnMappings.Add("Position", "Position");
            var inserted = 0;
            var lastBggId = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var rows = new List<(int BggId, string Name)>(batchSize);
                await using (var read = new SqlCommand($"SELECT TOP (@n) BggId, NormalizedName FROM {Name(sourceTable)} WHERE BggId > @last ORDER BY BggId;", connection, transaction) { CommandTimeout = 120 })
                {
                    read.Parameters.Add(new SqlParameter("@n", SqlDbType.Int) { Value = batchSize });
                    read.Parameters.Add(new SqlParameter("@last", SqlDbType.Int) { Value = lastBggId });
                    await using var reader = await read.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct)) rows.Add((reader.GetInt32(0), reader.GetString(1)));
                }
                if (rows.Count == 0) break;
                foreach (var (bggId, normalizedName) in rows)
                {
                    if (bggId <= 0 || string.IsNullOrWhiteSpace(normalizedName)) continue;
                    var words = normalizedName.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    for (var index = 1; index < words.Length; index++)
                    {
                        var token = words[index];
                        if (token.Length < 2 || token.Length > maximumTokenLength) continue;
                        table.Rows.Add(bggId, token, checked((short)index));
                    }
                }
                if (table.Rows.Count >= batchSize)
                {
                    await bulkCopy.WriteToServerAsync(table, ct);
                    inserted += table.Rows.Count;
                    table.Clear();
                }
                lastBggId = rows[^1].BggId;
                if (rows.Count < batchSize) break;
            }
            if (table.Rows.Count > 0)
            {
                await bulkCopy.WriteToServerAsync(table, ct);
                inserted += table.Rows.Count;
            }
            return inserted;
        }
    }
}
