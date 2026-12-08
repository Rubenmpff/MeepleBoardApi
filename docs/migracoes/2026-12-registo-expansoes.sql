BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261019181810_AddPublicRankingConsent'
)
BEGIN
    ALTER TABLE [FriendRankingPreferences] ADD [PublicConsentAt] datetime2 NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261019181810_AddPublicRankingConsent'
)
BEGIN
    ALTER TABLE [FriendRankingPreferences] ADD [PublicConsentVersion] nvarchar(24) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261019181810_AddPublicRankingConsent'
)
BEGIN
    CREATE INDEX [IX_Matches_GameId_MatchDate] ON [Matches] ([GameId], [MatchDate]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261019181810_AddPublicRankingConsent'
)
BEGIN
    CREATE INDEX [IX_FriendRankingPreferences_Visibility_UserId] ON [FriendRankingPreferences] ([Visibility], [UserId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261019181810_AddPublicRankingConsent'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261019181810_AddPublicRankingConsent', N'9.0.2');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206091710_AddMatchExpansionsAndDeferredRating'
)
BEGIN
    ALTER TABLE [MatchJournalEntries] ADD [RatingDeferred] bit NOT NULL DEFAULT CAST(0 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206091710_AddMatchExpansionsAndDeferredRating'
)
BEGIN
    CREATE TABLE [MatchExpansions] (
        [MatchId] uniqueidentifier NOT NULL,
        [ExpansionId] uniqueidentifier NOT NULL,
        CONSTRAINT [PK_MatchExpansions] PRIMARY KEY ([MatchId], [ExpansionId]),
        CONSTRAINT [FK_MatchExpansions_Games_ExpansionId] FOREIGN KEY ([ExpansionId]) REFERENCES [Games] ([Id]) ON DELETE NO ACTION,
        CONSTRAINT [FK_MatchExpansions_Matches_MatchId] FOREIGN KEY ([MatchId]) REFERENCES [Matches] ([Id]) ON DELETE CASCADE
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206091710_AddMatchExpansionsAndDeferredRating'
)
BEGIN
    CREATE INDEX [IX_MatchExpansions_ExpansionId] ON [MatchExpansions] ([ExpansionId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206091710_AddMatchExpansionsAndDeferredRating'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261206091710_AddMatchExpansionsAndDeferredRating', N'9.0.2');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206194708_AddMatchClientRequest'
)
BEGIN
    ALTER TABLE [Matches] ADD [ClientRequestFingerprint] nvarchar(64) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206194708_AddMatchClientRequest'
)
BEGIN
    ALTER TABLE [Matches] ADD [ClientRequestId] uniqueidentifier NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206194708_AddMatchClientRequest'
)
BEGIN
    EXEC(N'CREATE UNIQUE INDEX [IX_Matches_CreatorId_ClientRequestId] ON [Matches] ([CreatorId], [ClientRequestId]) WHERE [ClientRequestId] IS NOT NULL');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261206194708_AddMatchClientRequest'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261206194708_AddMatchClientRequest', N'9.0.2');
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261208104341_AddNotificationPreferences'
)
BEGIN
    ALTER TABLE [AspNetUsers] ADD [NotifyFriendRequests] bit NOT NULL DEFAULT CAST(1 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261208104341_AddNotificationPreferences'
)
BEGIN
    ALTER TABLE [AspNetUsers] ADD [NotifyInvitations] bit NOT NULL DEFAULT CAST(1 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261208104341_AddNotificationPreferences'
)
BEGIN
    ALTER TABLE [AspNetUsers] ADD [NotifyMatchActivity] bit NOT NULL DEFAULT CAST(1 AS bit);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261208104341_AddNotificationPreferences'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261208104341_AddNotificationPreferences', N'9.0.2');
END;

COMMIT;
GO

