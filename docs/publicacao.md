# Publicação: QA e produção

Nada do trabalho de outubro e novembro de 2026 está em QA nem em produção. Cada passo abaixo precisa de autorização própria.

## Fluxo

| Ambiente | API | App |
| --- | --- | --- |
| QA | Push para `develop` publica automaticamente no Azure App Service `meepleboard-api-qa` (`.github/workflows/deploy-meepleboard-api-qa.yml`, Windows, .NET 9). Também por `workflow_dispatch`. | Build com `EXPO_PUBLIC_API_MODE=qa` e `EXPO_PUBLIC_QA_API_URL` |
| Produção | Sem fluxo automático; etapa própria | Build EAS `production` com `EXPO_PUBLIC_API_MODE=production` e `EXPO_PUBLIC_PRODUCTION_API_URL` (https obrigatório) |

Ordem: primeiro a API (a app depende dos endpoints novos), depois a app. A API não aplica migrações no arranque. A CI corre os testes isolados antes de publicar e, se algum falhar, não publica; o primeiro run no GitHub confirma o script (não foi possível corrê-lo localmente sem PowerShell).

Estado conhecido: `origin/develop` = `3af0f8b`; última migração esperada no QA: `20260823134606_IncreaseGameSearchCatalogNameLength`. O trabalho está em `integracao/2026-10` (API e app), ainda por integrar.

## Pendência obrigatória antes do QA

**O script `docs/migracoes/2026-10-integracao-idempotente.sql` está incompleto.** Foi gerado a 2026-10-19 com as 16 migrações até `20261018163245_AddPublicationPhotos` e não inclui:

- `20261019161601_AddFriendRankings`
- `20261019181810_AddPublicRankingConsent`
- `20261206091710_AddMatchExpansionsAndDeferredRating` (etapa 5.1: tabela `MatchExpansions` e coluna `MatchJournalEntries.RatingDeferred`; só acrescenta, auditada no arranque do DeviceTests)
- `20261206194708_AddMatchClientRequest` (chave de idempotência do registo: colunas anuláveis `Matches.ClientRequestId` e `Matches.ClientRequestFingerprint` e índice único filtrado por criador; só acrescenta, auditada no arranque do DeviceTests)
- `20261208104341_AddNotificationPreferences` (NOT01: colunas `AspNetUsers.NotifyInvitations`, `NotifyFriendRequests` e `NotifyMatchActivity`, por omissão 1 para as contas existentes continuarem a receber tudo; só acrescenta)
- `20261211091805_AddLegalDocuments` (C12/D8: tabelas novas `LegalDocuments` e `LegalAcceptances`; não cria documentos nem aceitações — as contas existentes ficam sem aceitação registada e são chamadas a aceitar na próxima entrada quando o administrador publicar uma versão; só acrescenta)
- `20261224083945_AddPersonalTags` (7.4: tabelas novas `PersonalTags` e `LibraryEntryTags`; não cria nem altera linhas existentes; as ligações vão com a etiqueta ou com a entrada da coleção, e as etiquetas são apagadas explicitamente com a conta)

O script destas seis está em `docs/migracoes/2026-12-registo-expansoes.sql` a partir de `20261019181810_AddPublicRankingConsent`, mas o que vale é o script completo gerado a partir da última migração do QA.

As tabelas dos rankings de jogadores fazem parte do modelo e do histórico de migrações, e os endpoints estão na API normal desde a etapa 7.1. O script tem de ser gerado de novo, a partir da última migração realmente aplicada no QA, antes de qualquer publicação:

```sh
dotnet ef migrations script <última-migração-do-QA> --idempotent \
  --project MeepleBoard.Infra.Data --startup-project MeepleBoardApi \
  --output docs/migracoes/<data>-integracao-idempotente.sql
```

Depois, rever o script com os mesmos critérios da tabela abaixo e confirmar que termina em `20261206091710_AddMatchExpansionsAndDeferredRating` (19 migrações a partir de `20260823134606`).

## Migrações por aplicar no QA

| # | Migração | Efeito |
| --- | --- | --- |
| 1 | `20260823200024_AddGameSearchTokens` | Tabela `GameSearchToken` (índice de pesquisa) |
| 2 | `20260823200922_ReduceGameSearchTokenLength` | `Token` 500 → 100 caracteres |
| 3 | `20260824063025_OptimizeGameSearchTokenKey` | Recria `GameSearchToken` com chave composta (`DROP TABLE` + `CREATE TABLE`) |
| 4 | `20261006120000_AddMatchCreator` | `Matches.CreatorId` anulável, sem preencher antigos |
| 5 | `20261006130000_AddCatalogPendingDetailsIndex` | Índice filtrado em `GameSearchCatalog` |
| 6 | `20261006140000_PreserveJournalHalfRatings` | `MatchJournalEntries.PersonalRating` int → float |
| 7 | `20261006150000_AddExplicitMatchOutcomes` | 4 colunas anuláveis de modo e resultado |
| 8 | `20261012080128_AddSessionCloseTime` | `ClosesAt`; `ClosedAutomatically` (default 0) |
| 9 | `20261012081445_AddGameResources` | Recursos e relatos de recursos |
| 10 | `20261014100853_AddGameResourceExpansionThumbnail` | 2 colunas anuláveis em `GameResources` |
| 11 | `20261014164836_AddGameSheetAndSessionPlannedGame` | Ficha BGG em `Games`; `GameSessions.PlannedGameId` (FK `SET NULL`) |
| 12 | `20261016083156_AddDurationMethodAndSharing` | `Matches.DurationMethod`; `ContributesDurationStats` (default 0) |
| 13 | `20261016183656_AddRatingCountsAndExperiencePublications` | Contadores MeepleBoard em `Games` (default 0); publicações e denúncias de experiências |
| 14 | `20261016201449_AddUserDeletedAt` | `AspNetUsers.DeletedAt` |
| 15 | `20261018075754_AddBlocksReportsAndSuspension` | `UserBlocks`, `UserReports`, `PhotoReports`; 7 colunas de suspensão em `AspNetUsers` |
| 16 | `20261018163245_AddPublicationPhotos` | `PublicationPhotos` |
| 17 | `20261019161601_AddFriendRankings` | 4 tabelas dos rankings de jogadores |
| 18 | `20261019181810_AddPublicRankingConsent` | Consentimento público nas preferências; índices `(Visibility, UserId)` e `(GameId, MatchDate)` |

**Riscos revistos (para as 16 primeiras; rever as duas últimas ao gerar):**

- Só `GameSearchToken` é recriada; é um índice derivado do catálogo e volta com o `BggSearchTokenRebuildJob`. Até lá, a pesquisa do catálogo fica incompleta.
- `Token` 500 → 100 falha (e reverte tudo) se já houver tokens maiores.
- `PersonalRating` int → float alarga sem perda, mas reescreve a tabela com bloqueio exclusivo.
- O índice filtrado de `GameSearchCatalog` é criado sem `ONLINE`: bloqueia importações enquanto é construído. Não correr com uma importação BGG a decorrer.
- Colunas `NOT NULL` com constante por omissão só alteram metadados no Azure SQL. Nenhum `UPDATE`, `DELETE` ou mudança de nome.
- O script é uma única transação: entram todas ou nenhuma.
- **O código de `develop` não funciona com o esquema novo** (`PersonalRating` passa a float). Voltar ao código antigo exige também restaurar a base.

## Sequência no QA

1. Confirmar a última migração aplicada: `SELECT TOP 5 [MigrationId] FROM [__EFMigrationsHistory] ORDER BY [MigrationId] DESC;`. Se não for a esperada, gerar o script a partir dela; se faltar alguma anterior, parar.
2. Registar o ponto de retorno: o commit publicado no QA e a hora UTC antes do passo 3 (restauro para um momento anterior do Azure SQL). Se o nível da base não o garantir, exportar um `.bacpac`.
3. Aplicar o script regenerado numa janela calma, sem importação BGG a decorrer.
4. Confirmar que a última migração é a esperada e o número de linhas novas no histórico.
5. Definições do App Service: confirmar que `Seed__AdminPassword` e `Seed__UserPassword`, se existirem, têm maiúscula, minúscula, algarismo e símbolo (senão o seeder não cria essas contas); retirar `Jwt__ExpiryHours`, se existir (deixou de ser lida; a validade é `Jwt__ExpiryMinutes`, 30 por omissão); criar `ReverseProxy__TrustForwardedHeaders = true` (sem isto, todos os pedidos parecem vir do proxy e partilham os mesmos limites); criar `Bgg__Token` (e `Bgg__CatalogPageUrl`, se usado) com o valor atual de `BoardGameGeek__ApplicationToken`; retirar a antiga só depois de verificar.
6. Integrar a API em `develop` (squash) e confirmar que o workflow terminou sem erros.
7. Correr o `BggSearchTokenRebuildJob` e `POST /MeepleBoard/game/rankings/recompute` (administrador).
8. Verificar com contas de teste do QA: saúde e entrada; que um `X-Forwarded-For` inventado não escapa ao limite de entrada (6.º pedido com 429) e que pedidos de ligações diferentes têm contadores próprios; pesquisa, registar e avaliar uma partida, nota privada, publicar e retirar uma fotografia, bloquear e denunciar, eliminar uma conta de teste.
9. App: integrar em `main` (squash), build com `EXPO_PUBLIC_API_MODE=qa` e repetir o essencial do passo 8 no aparelho.

**Recuperação:** se o script falhar, a transação reverte por inteiro; corrigir e repetir. Se a publicação falhar depois de migrar, restaurar a base para antes do passo 3, publicar de novo o commit anterior por `workflow_dispatch` e repor `BoardGameGeek__ApplicationToken`. Os dados escritos no QA entretanto perdem-se, por isso a janela deve ser curta. Se só a pesquisa ou os contadores estiverem errados, repetir o passo 7.

**Contas de teste do QA:** não estão documentadas neste repositório. Definir quais existem e onde ficam as credenciais (fora do Git) antes do passo 8.

## Produção

Mesmo método do QA (migração aplicada, cópia de segurança, script, verificações), numa etapa própria. Antes: verificar no App Service que as ligações de uso único da eliminação de conta saem em `https` (cabeçalhos encaminhados), a versão do runtime .NET, a retenção das cópias do Azure SQL e dos registos, e a existência (sem ver valores) de `Bgg__Token` e das credenciais do Brevo e do Cloudinary. Inventariar e reprocessar as fotografias existentes no Cloudinary (metadados e PR02) só com autorização.

## Cópia da base real (futuro)

Os dados reais estão no ambiente habitual original (PC Windows), cuja ligação efetiva não está identificada; os user-secrets deste Mac apontam para `localhost:1433`, base `MeepleBoardDb`. Antes de qualquer migração real:

1. Obter uma cópia consistente, com origem, formato, versão SQL e histórico de migrações identificados.
2. Restaurar para `MeepleBoard_RealCopy`, num destino isolado, sem `WITH REPLACE`, e correr `scripts/audit-real-copy.sql`.
3. Rever e aplicar as migrações só à cópia e auditar de novo (resultados antigos, zeros, meios pontos, privacidade).
4. Arrancar a API contra a cópia só com um perfil que desligue jobs, emails, push e escrita no Cloudinary original. Esse perfil ainda não existe. Nunca apontar o DeviceTests nem o arranque normal à cópia.
