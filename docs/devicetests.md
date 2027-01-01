# DeviceTests

Ambiente isolado onde se desenvolve e testa, incluindo no iPhone. Usa os controladores, serviços, Identity e repositórios reais da API, com dados fictícios. Arranque e paragem: `MeepleBoardApp/docs/ambientes.md`.

## O que é diferente da API normal

`tools/DeviceTestApi/Program.cs` usa `CreateEmptyBuilder`: não lê `appsettings`, user-secrets nem a ligação SQL habitual.

| Área | DeviceTests |
| --- | --- |
| Base | `MeepleBoard_DeviceTests`, SQL Server 2022 em Docker no Mac (`127.0.0.1:14339`), LocalDB `MeepleBoardDeviceTests` no Windows |
| JWT | Chave gerada em cada arranque: depois de reiniciar a API é preciso voltar a entrar |
| Email | Ficheiros em `.device-tests/outbox`, sem envio |
| Fotografias | Ficheiros em `.device-tests/photos`, servidos pelo endpoint protegido |
| BGG | `OfflineCatalog`: catálogo em SQL, sem chamadas ao BGG |
| Push | Desligado |
| Jobs | Sem Hangfire. Só o fecho automático das sessões corre, a cada minuto. O `SessionCleanupJob` não corre, por isso sessões agendadas sem confirmações ficam «Agendada». |
| Saúde | `GET /device-test/health` → `environment: DeviceTests`, `database: MeepleBoard_DeviceTests`, `externalDelivery: false` |

## Proteções

- A ligação vem só do ficheiro indicado em `MEEPLE_DEVICE_TEST_SQL_FILE`, com o servidor aprovado em `MEEPLE_DEVICE_TEST_SQL_SERVER` (no Mac, só `127.0.0.1,14339`). Exige a base exatamente `MeepleBoard_DeviceTests`, autenticação SQL e encriptação; recusa `AttachDbFilename` e `UserInstance`. O certificado autoassinado só é aceite neste endereço local.
- A base tem a marca `MeepleBoardDeviceTestsOwner = MeepleBoardDeviceTestApi-v1`. Uma base existente sem a marca é recusada antes das migrações. Nunca marcar uma base desconhecida.
- No arranque, o anfitrião compara modelo e snapshot e audita cada migração antes de a aplicar. Não usa `EnsureCreated`.
- No Mac sem configuração externa, o arranque é recusado; `--audit-only` corre sem SQL.
- Os scripts de verificação recusam continuar se a saúde não confirmar DeviceTests.

## Primeira preparação no Mac

O contentor e os ficheiros locais foram criados à mão a 2026-10-06; não há script para isto (pendência). Numa máquina nova, o resultado tem de ser:

- contentor `meepleboard-device-tests-sql`, imagem `mcr.microsoft.com/mssql/server` fixada por digest em `.device-tests/sql-image.txt` (plataforma `linux/amd64`, emulada no Apple Silicon, sem suporte oficial da Microsoft), limite de 4 GB;
- volume `meepleboard-device-tests-data` montado em `/var/opt/mssql`;
- etiqueta `meepleboard.device-tests=true`;
- porta `127.0.0.1:14339 → 1433`, nunca exposta à rede;
- `.device-tests/docker.env` com `ACCEPT_EULA`, `MSSQL_PID` e `MSSQL_SA_PASSWORD`;
- `.device-tests/sql-connection.txt` com `Server`, `Database=MeepleBoard_DeviceTests`, `User ID`, `Password`, `Encrypt`, `TrustServerCertificate` e `Connect Timeout`.

A pasta `.device-tests` tem permissões 700 e os ficheiros 600. Não usar `docker inspect` completo: mostra a palavra-passe. Não reutilizar o contentor `meeple_sql` nem o `docker-compose.yml`, que pertencem à configuração habitual.

## Contas de teste

Criadas pelo anfitrião. As palavras-passe são geradas e ficam **só** no Mac, em ficheiros de `.device-tests/` ignorados pelo Git. Nunca as copiar para documentos, mensagens ou commits.

| Conta | Finalidade | Credenciais |
| --- | --- | --- |
| `autor@meepleboard.test` (Teste-autor) | Conta principal do roteiro do iPhone; amiga das três seguintes | `accounts.json` |
| `participante@meepleboard.test` | Segunda pessoa do roteiro: convites, partidas partilhadas, Companhia; tem amigos fictícios com o Wingspan | `accounts.json` |
| `alheio@meepleboard.test` | Pessoa sem acesso: confirma recusas de leitura | `accounts.json` |
| `membro@meepleboard.test` | Membro de sessões e campanhas sem participar nas partidas | `accounts.json` |
| `admin@meepleboard.test` | Administrador: moderação, recursos, recálculos; sem amigos | `accounts.json` |
| `amiga-*`, `amigo-*`, `pedido-pendente`, `desconhecido` | Casos de «Amigos que têm o jogo» (visíveis e não visíveis) | `accounts.json` |
| `eliminar@meepleboard.test` | Conta descartável para a eliminação pelo administrador; recriada no arranque | `disposable-account.json` |
| «sessao-organiza», «sessao-convidada» | Verificador de terminar e cancelar sessões | `session-close-accounts.json` |
| «conta-fica-a», «conta-fica-b» | Verificador da eliminação pela própria pessoa | `account-deletion-accounts.json` |
| Ana, Bruno, Carla, Duarte e admin próprio | Validação manual da comunidade no iPhone | `community-validation-setup.json` |
| Pessoas do cartão de partilha | Validação manual do cartão | `share-card-validation.json` |
| Pessoas dos rankings | Validação manual dos rankings (quando preparadas) | `rankings-validation.json` |

As quatro contas do roteiro (`autor`, `participante`, `alheio`, `membro`) têm os dados usados no iPhone. **Nenhum verificador escreve nelas**, e qualquer escrita manual (incluindo aceitar termos no futuro D8) precisa de autorização.

Dados fictícios fixos: jogos «Meeple Teste Competitivo», «Meeple Teste Cooperativo» e «Meeple Teste Solo» (IDs BGG inventados 990001–990003, sem descrição) e o jogo real Wingspan (BGG 266192) com duas expansões, duração e idade, sem descrição, imagem nem avaliações BGG copiadas. Tudo é reposto em cada arranque.

## Ficheiros locais em `.device-tests/`

Nada desta pasta é versionado. Contém credenciais (`accounts.json`, `*-accounts.json`, `*-people.json`, `*-validation*.json`, `docker.env`, `sql-connection.txt`), fixtures dos verificadores (`*-fixture.json`), emails (`outbox/`, com ligações e tokens), fotografias (`photos/`), a quarentena de fotografias, a fotografia do roteiro (`roteiro-snapshot.json`), a cópia da limpeza de 2026-10-18 e os resultados da medição dos rankings.

## Verificadores

Em `tools/DeviceTestApi/*.cjs`, com a API DeviceTests a correr:

- Correr um verificador: `node tools/DeviceTestApi/<nome>.cjs`. Correr o conjunto principal: `./scripts/verify-device-tests.sh`.
- Verificar a sintaxe só com `node --check <ficheiro>`, nunca com `require` nem `node -e`: cada verificador começa com `if (require.main !== module) return;`, e os novos também.
- Os que escrevem usam `disposable.cjs` (`DisposableFixture`): pessoas novas em cada execução, tudo removido no fim, também em falha ou Ctrl+C; restos com mais de 30 minutos são varridos na execução seguinte.
- Nunca usam as contas do roteiro nem as dos conjuntos de validação manual.

| Área | Verificadores |
| --- | --- |
| Catálogo e biblioteca | `verify-catalog-search`, `verify-game-paging`, `verify-library-statuses`, `verify-game-page`, `verify-game-friends`, `verify-game-resources`, `verify-bgg-community` (precisa da amostra BGG local; o arranque aplica-a aos jogos de teste com o mesmo ID BGG); na app, `verify-bgg-recommendations` importa os jogos da amostra pela importação da API (fixture `/device-test/disposable/bgg-sample-games`, sem pedidos ao BGG), e confere pesquisa, biblioteca, página do jogo, filtros e «Escolher um jogo»; os jogos criados saem com a pessoa descartável |
| Sessões | `verify-session-writes`, `-dates`, `-required-friend`, `-invite-friends`, `-match-details`, `-campaign-reading`, `-close`, `-auto-close`, `verify-planned-game-journey` |
| Partidas, diário e fotografias | `verify-local-photos`, `verify-photo-metadata`, `verify-journal-note`, `verify-publication-photos`, `verify-own-experience`, `verify-ratings-experiences`, `verify-durations`, `verify-match-records` (expansões, «Avaliar depois», «por indicar», partidas antigas) |
| Estatísticas | `verify-statistics`, `verify-company`, `verify-company-context`, `verify-company-companions` |
| Contas e comunidade | `verify-auth-recovery`, `verify-login-protection`, `verify-logout-push`, `verify-token-lifetime`, `verify-online-visibility`, `verify-logout-all`, `verify-offline-logout`, `verify-account-flows`, `verify-account-deletion`, `verify-own-account-deletion`, `verify-community` |
| Rankings e cartão | `verify-friend-rankings`, `verify-world-rankings`, `verify-match-card-export` (lê PNG exportados com `image-metadata.swift`) |
| Ferramentas | `verify-disposable` (prova a limpeza), `verify-roteiro-cleanup` |

Verificações SQL do anfitrião: `--verify` foi retirado a 2026-12-08 (os cenários integrados escreviam nas contas do roteiro; todos os verificadores usam pessoas descartáveis) e `--verify-sql=schema|writes|dates|rule|invites` (só leitura).

Os quatro `verify-session-*-sql.ps1` são a verificação SQL das sessões no Windows (o `start-device-test-api.ps1` não tem os modos `--verify-sql`) e mantêm-se. Não são corridos desde 2026-10-06.

`verify-account-deletion.cjs` cria atividade temporária na conta `autor`; não o correr sem necessidade (o mesmo caminho está coberto por `verify-own-account-deletion`).

## Conjuntos de validação manual

Pessoas próprias para validar no iPhone, mantidas até `teardown` e nunca varridas automaticamente:

```sh
node tools/DeviceTestApi/community-validation.cjs setup      # bloqueio, denúncias, moderação, suspensão
node tools/DeviceTestApi/share-card-validation.cjs setup     # cartão de partilha
node tools/DeviceTestApi/rankings-validation.cjs setup       # rankings de jogadores (ainda não preparado)
node tools/DeviceTestApi/rankings-validation.cjs preview     # conjunto temporário para capturas, limpo no fim
```

Cada um tem `teardown`, que remove só esse conjunto. Os passos de cada validação estão nas pendências da app.

## Proteção dos dados do roteiro

- `node tools/DeviceTestApi/roteiro-snapshot.cjs save|compare` compara o conteúdo das quatro contas do roteiro (amigos, coleção, sessões, campanhas, partidas, diários). Só lê. Referência: 2026-10-18 07:47 UTC. Correr `compare` antes e depois de qualquer trabalho que possa escrever dados.
- `roteiro-cleanup.cjs` remove uma lista fixa de registos com cópia recuperável. Usado uma vez, a 2026-10-18, para retirar 9 sessões e 7 partidas criadas por versões antigas dos verificadores: lista em `roteiro-cleanup-2026-10-18.json`, cópia em `.device-tests/roteiro-cleanup-backup-2026-10-18T13-51-36-247Z.json`. Para desfazer: `node tools/DeviceTestApi/roteiro-cleanup.cjs restore <cópia>`.
- Ainda existem sessões «Agendada» com datas passadas nas contas do roteiro («Rule pending …», «Amizade SQL …»), anteriores à fotografia de referência. Não mexer.

## Fotografias em quarentena

21 ficheiros órfãos de verificadores antigos estão em `.device-tests/photos-quarantine/2026-10-18T16-07-17-045Z/`, com `inventory.json` (tamanho e SHA-256). Repor: `node tools/DeviceTestApi/photo-quarantine.cjs restore 2026-10-18T16-07-17-045Z`. Apagar definitivamente aguarda decisão.

## Outras ferramentas

- `fetch-bgg-sample.sh`: amostra XML do BGG (precisa de `Bgg__Token`), guardada em `.device-tests/`; é o ponto de partida da classificação BGG e dos filtros dependentes.
- `--benchmark-world`: mede os rankings de jogadores com dados sintéticos numa transação sempre anulada: o Mundial com 2 000 pessoas e 200 000 partidas, e os Amigos de quem tem 300 amigos entre 50 000 contas. Resultado em `.device-tests/world-rankings-benchmark.json`.
- `scripts/audit-real-copy.sql`: auditoria só de leitura de uma futura cópia restaurada da base real (`MeepleBoard_RealCopy`); recusa outro nome de base.
