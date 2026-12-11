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

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261211091805_AddLegalDocuments'
)
BEGIN
    CREATE TABLE [LegalDocuments] (
        [Id] uniqueidentifier NOT NULL,
        [Kind] int NOT NULL,
        [Version] nvarchar(40) NOT NULL,
        [Title] nvarchar(120) NOT NULL,
        [Url] nvarchar(400) NOT NULL,
        [RequiresAcceptance] bit NOT NULL,
        [PublishedAt] datetime2 NOT NULL,
        [PublishedById] uniqueidentifier NOT NULL,
        CONSTRAINT [PK_LegalDocuments] PRIMARY KEY ([Id])
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261211091805_AddLegalDocuments'
)
BEGIN
    CREATE TABLE [LegalAcceptances] (
        [Id] uniqueidentifier NOT NULL,
        [UserId] uniqueidentifier NOT NULL,
        [LegalDocumentId] uniqueidentifier NOT NULL,
        [Kind] int NOT NULL,
        [Version] nvarchar(40) NOT NULL,
        [Source] nvarchar(20) NOT NULL,
        [AcceptedAt] datetime2 NOT NULL,
        CONSTRAINT [PK_LegalAcceptances] PRIMARY KEY ([Id]),
        CONSTRAINT [FK_LegalAcceptances_AspNetUsers_UserId] FOREIGN KEY ([UserId]) REFERENCES [AspNetUsers] ([Id]) ON DELETE CASCADE,
        CONSTRAINT [FK_LegalAcceptances_LegalDocuments_LegalDocumentId] FOREIGN KEY ([LegalDocumentId]) REFERENCES [LegalDocuments] ([Id]) ON DELETE NO ACTION
    );
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261211091805_AddLegalDocuments'
)
BEGIN
    CREATE INDEX [IX_LegalAcceptances_LegalDocumentId] ON [LegalAcceptances] ([LegalDocumentId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261211091805_AddLegalDocuments'
)
BEGIN
    CREATE UNIQUE INDEX [IX_LegalAcceptances_UserId_LegalDocumentId] ON [LegalAcceptances] ([UserId], [LegalDocumentId]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261211091805_AddLegalDocuments'
)
BEGIN
    CREATE UNIQUE INDEX [IX_LegalDocuments_Kind_Version] ON [LegalDocuments] ([Kind], [Version]);
END;

IF NOT EXISTS (
    SELECT * FROM [__EFMigrationsHistory]
    WHERE [MigrationId] = N'20261211091805_AddLegalDocuments'
)
BEGIN
    INSERT INTO [__EFMigrationsHistory] ([MigrationId], [ProductVersion])
    VALUES (N'20261211091805_AddLegalDocuments', N'9.0.2');
END;

COMMIT;
GO

