# Arquitetura da API

ASP.NET Core 9 com EF Core 9 sobre SQL Server. Prefixo de todas as rotas: `/MeepleBoard`.

## Projetos

| Projeto | Responsabilidade |
| --- | --- |
| `MeepleBoardApi` | Anfitrião HTTP: `Program.cs`, controladores, autorização e respostas |
| `MeepleBoard.Services` | Serviços, calculadoras, DTOs, perfis AutoMapper, integrações externas, jobs e validadores |
| `MeepleBoard.Domain` | Entidades, regras próprias das entidades e contratos dos repositórios |
| `MeepleBoard.Infra.Data` | `DbContext`, configuração, migrações e repositórios |
| `MeepleBoard.CrossCutting` | Injeção de dependências, configuração do Identity, middlewares e seeder de utilizadores |
| `tools/DeviceTestApi` | Anfitrião isolado de testes e verificadores (ver [devicetests.md](devicetests.md)) |
| `tools/StatisticsChecks` | Verificações determinísticas das calculadoras, sem base de dados |
| `tests/*.Tests` | Testes isolados, um executável por área |

## Convenções

| Pasta | Regra |
| --- | --- |
| `MeepleBoardApi/Controllers` | Delegam num serviço através da interface. Pequenos records de pedido podem ficar no controlador. Recusas devolvem 403 com a mensagem, nunca `Forbid(mensagem)`. |
| `Services/Implementations` e `Services/Interfaces` | Um serviço por ficheiro, sempre com interface. Não usam o `DbContext`: leem e gravam pelos repositórios. |
| `Services/Calculators` | Funções puras e estáticas (`StatisticsCalculator`, `CompanyCalculator`, `GameDurationCalculator`, `JournalPhotoReference`), sem interface. |
| `Services/Mapping/Dtos` | DTOs, um ficheiro por área. Namespace `MeepleBoard.Services.DTOs` nos ficheiros novos; os antigos mantêm o seu. |
| `Services/Mapping/AutoMapper` | Perfis. Tipos auto-referenciados levam `MaxDepth`. |
| `Domain/Entities` | Uma entidade por ficheiro, com as suas regras (`MatchOutcomeRules`, avaliação fechada, anonimização). |
| `Domain/Interfaces` | Contratos dos repositórios; projeções de leitura no ficheiro da interface que as devolve. |
| `Infra.Data/Repositories` | Operações que gravam várias tabelas usam uma transação dentro da estratégia de execução do EF (ver `UserRepository.AnonymizeAsync`). |

Não se criam interfaces, repositórios, abstrações ou pastas só para preencher a estrutura. Erros para a app usam códigos estáveis, não frases para comparar.

**Mensagens de erro:** os controladores respondem com `this.Of(ex)` (`Controllers/ClientMessage.cs`), nunca com `ex.Message`. A mensagem só passa se a exceção foi lançada pelo próprio código do MeepleBoard (textos escritos para pessoas); exceções do .NET, do EF Core ou de outras bibliotecas recebem «Não foi possível concluir o pedido.» e ficam no registo com o tipo, o método e o caminho. Exceções não tratadas seguem para o `ExceptionMiddleware`.

## Pipeline

- Autenticação JWT Bearer. `OnTokenValidated` confirma a conta (existe, não eliminada, não suspensa, token posterior a `TokensRevokedAt`).
- `UseForwardedHeaders` primeiro (só com `ReverseProxy:TrustForwardedHeaders`, ver `ClientAddress.cs`) e depois `UseIpRateLimiting` com as regras da secção `RateLimiting`.
- `ExceptionMiddleware`: qualquer exceção não tratada responde 500 em JSON com uma mensagem genérica, sem mensagem, tipo nem stack da exceção; pedidos abortados pelo cliente não contam como erro. `LastActiveMiddleware` regista a última atividade. A renovação do token é só por `POST /auth/refresh-token` (o antigo `TokenAutoRefreshMiddleware`, por cookie, foi removido a 2026-12-04).
- Hangfire com armazenamento SQL e painel protegido (Development e QA exigem credenciais com palavra-passe de 16 ou mais caracteres).
- As migrações **não** são aplicadas no arranque.
- Development e QA criam utilizadores de teste pelo `UserSeeder`; os perfis são criados em todos os ambientes.

## Jobs (Hangfire)

| Job | Quando | O que faz |
| --- | --- | --- |
| `UserCleanupJob` | Diário | Remove contas não confirmadas; apaga o texto das denúncias de contas eliminadas ao fim de 90 dias |
| `SessionCleanupJob` | De hora a hora | Apaga sessões agendadas sem convidados aceites depois do prazo efetivo |
| `SessionAutoCloseJob` | A cada 5 minutos | Termina sessões no fim previsto |
| `MatchCleanupJob` | De hora a hora | Fecha diários expirados |
| `BGGSyncJob` | Diário | Atualiza dados e ficha BGG dos jogos |
| `BggSearchTokenRebuildJob` | Manual | Reconstrói o índice de pesquisa do catálogo numa transação (a pesquisa vê sempre o índice anterior completo ou o novo) |
| `PhotoDeletionJob` | Por pedido | Novas tentativas de apagar fotografias no Cloudinary |
| `GameImageRefreshJob` | Por pedido | Vai buscar ao BGG a capa de um jogo sem capa (pedida pela última partida do Início), no máximo uma vez a cada 6 horas por jogo; duas novas tentativas |
| `BggGameCatalogImportJob` | Por pedido (upload do administrador) e no arranque | Prepara a importação do dump BGG (staging e catálogo-sombra) e limpa o staging; retoma do checkpoint após interrupção. Nunca publica |
| `BggCatalog*EnrichmentJob` | Por pedido | Enriquecimento de detalhes do catálogo (com o bloqueio partilhado do catálogo) |

## Integrações externas (só nomes das chaves)

| Serviço | Configuração |
| --- | --- |
| SQL Server | `ConnectionStrings:DefaultConnection` |
| JWT | `JWT_KEY` (32 ou mais caracteres), `Jwt:Issuer`, `Jwt:Audience`, `Jwt:ExpiryMinutes` (30 por omissão) |
| Email (Brevo) | `Brevo:ApiKey`, `Email:SenderEmail`, `Email:SenderName` |
| Fotografias (Cloudinary) | `CLOUDINARY_CLOUD_NAME`, `CLOUDINARY_API_KEY`, `CLOUDINARY_API_SECRET` (a secção `Cloudinary:*` do appsettings não as substitui) |
| BoardGameGeek | `Bgg:BaseUrl`, `Bgg:Token` (`Bgg__Token` em variável de ambiente), `Bgg:SearchFallback:*` (opcional), `CatalogImport:*` (opcional, limites da importação) |
| Push | Serviço HTTP da Expo; tokens guardados por utilizador |
| OAuth | `Authentication:Google:*`, `Authentication:Apple:*` (só registados com credenciais) |
| Hangfire | Credenciais do painel |

Nenhum valor está versionado. `appsettings.json` tem as chaves vazias. `appsettings.Development.json` está versionado só com configuração de registos; nunca pôr segredos nele. Localmente usar user-secrets ou variáveis de ambiente; em QA e produção, as definições do App Service.

## Catálogo BGG e pesquisa

A pesquisa de jogos (`/game/suggestions`, `/count`, `/base-search`, `/expansion-suggestions`) usa o catálogo local `GameSearchCatalog` (e os tokens `GameSearchToken`): texto, filtros, ordenação, páginas e total na mesma fonte. Os jogos reais (`Game`) só são criados quando alguém escolhe um (`POST /game/import/{bggId}`), com a ficha completa pela XML API.

**Fallback BGG** (`BggSearchFallback`): só quando o catálogo não tem **nenhum** título para a pesquisa (com 3 ou mais letras), pergunta ao BGG (`/search` e `/thing` para os 40 melhores títulos, 3 pedidos no máximo). Filtros, ordenação, páginas e total aplicam-se a esse conjunto com as mesmas regras do catálogo; nada é importado. Proteções: cache por pesquisa (6 h; «sem jogos» 30 min), uma consulta partilhada por pedidos simultâneos iguais, máximo de 12 consultas novas por minuto e 2 em paralelo para toda a API, tempo-limite próprio de 20 s (cancelar um pedido não desperdiça a consulta), pausa de 60 s após uma falha (uma falha nunca é guardada como «sem jogos»). A App já espera pela pausa na escrita (400–450 ms), cancela pedidos antigos e só pesquisa com 2 ou 3 letras. Desligável com `Bgg:SearchFallback:Enabled=false`.

**Importação do dump** (só administradores, sem ecrã na App; `MeepleBoard/admin/bgg/catalog`):

| Rota | O que faz |
| --- | --- |
| `POST imports` (multipart `file`) | Valida o CSV ou ZIP (tamanho ≤ 50 MB, ZIP com um único CSV, sem arquivos dentro, sem cifra, ≤ 300 MB descomprimido e rácio ≤ 50:1, UTF-8, cabeçalho do dump, linhas ≤ 16 KB, ≥ 1000 jogos válidos e ≤ 5 % de linhas inválidas), calcula o SHA-256 e põe em fila |
| `GET imports`, `GET imports/{id}`, `GET state`, `GET audit` | Estado, histórico e auditoria (só leitura) |
| `POST imports/{id}/publish` | Publica o catálogo preparado (troca atómica `ALTER TABLE SWITCH`) |
| `POST rollback` | Repõe o catálogo anterior (uma vez) |
| `POST previous/discard` | Liberta o espaço do catálogo anterior |
| `POST imports/{id}/resume`, `/cancel` | Retoma uma falhada ou cancela |

Regras: uma importação ativa de cada vez; o ficheiro fica na base só até ao fim do staging; o mesmo ficheiro já publicado é recusado e, se falhou, é retomado; uma interrupção retoma do último lote gravado (no arranque ou quando o heartbeat do worker fica parado 2 minutos); jogos que o dump já não lista e os detalhes enriquecidos são mantidos; rollback e descarte são recusados enquanto há uma importação ativa. Publicação, rollback, estado e auditoria acontecem na mesma transação, com bloqueio exclusivo do catálogo; o enriquecimento grava com o bloqueio partilhado. A auditoria (`AdminAuditEntries`) não aceita UPDATE nem DELETE (trigger). Exemplo: `curl -H "Authorization: Bearer …" -F file=@boardgames_ranks.zip …/MeepleBoard/admin/bgg/catalog/imports`.

Verificação local com SQL: `dotnet run --project tools/CatalogImportChecks --no-launch-profile` (cria e apaga uma base descartável no SQL dos DeviceTests).

**Licenciamento BGG por esclarecer antes de uso comercial** (a aprovação de 11/02/2026 cobre a XML API):
1. O ficheiro de rankings (dump) está coberto por essa aprovação, ou precisa de autorização própria?
2. Uso comercial (anúncios, subscrição, preço) exige a licença comercial do BGG? Em que condições?
3. Quanto tempo se pode guardar a cópia local do catálogo e com que frequência deve ser atualizada?
4. Tokens de pesquisa, normalização de nomes e rankings combinados contam como «modificação» dos dados?
5. Onde deve aparecer a atribuição nos resultados da pesquisa (catálogo e fallback)?
6. O token de QA está registado como uso não comercial?

## Dados

- 42 migrações em `MeepleBoard.Infra.Data/Migrations`. Para QA e produção gera-se um script idempotente a partir da última migração aplicada nesse ambiente; ver [publicacao.md](publicacao.md).
- Os `Down` de `PreserveJournalHalfRatings` e `AddExplicitMatchOutcomes` recusam conversões destrutivas. A recuperação faz-se por restauro da base, não por downgrade.

## Dívida técnica conhecida

- **AutoMapper 14** com o aviso NU1903 (GHSA-rvv3-g6hj-g44x). Mitigado por `MaxDepth(3)` em `Game → GameDto`, com teste de regressão em `GameResources.Tests`; a 14.x não terá correção. Decisão de 2026-10-17: manter. A substituição por mapeamentos explícitos está estimada em cerca de 1,5 dias (8 mapeamentos em uso, 33 chamadas `Map` em 7 serviços e 5 no anfitrião DeviceTests, 6 projetos de teste), com testes de equivalência antes da troca e comparação byte a byte das respostas em DeviceTests.
- Pacotes ASP.NET Core 2.x e TourmalineCore retirados a 2026-12-05 (os tipos vêm do framework partilhado `Microsoft.AspNetCore.App`); fornecedor Apple atualizado para 9.4.1 (IdentityModel 8). O único aviso de vulnerabilidade que resta é o do AutoMapper.
- .NET 9 termina suporte a 10 de novembro de 2026.

Estas pendências estão no inventário (`MeepleBoardApp/docs/pendencias-funcionais.md`) e na etapa 3 do plano.

## Testes

Cada projeto em `tests/` é um executável próprio (não usar `dotnet test`):

```sh
dotnet run --project tests/Authorization.Tests --no-launch-profile
```

Projetos: `Accounts`, `AuthRecovery`, `Authorization`, `ErrorHandling`, `LoginProtection`, `Campaigns`, `Community`, `Experiences`, `FriendRankings`, `GameDurations`, `GameResources`, `Library`, `MatchShare`, `Photos`, `PlayerScores`, `Sessions`. Correm em Kestrel num porto efémero, com serviços reais, repositórios em memória e serviços externos simulados; não leem segredos nem abrem SQL. As verificações com SQL real são os verificadores do DeviceTests.

A CI (`.github/workflows/deploy-meepleboard-api-qa.yml`) corre todos os projetos de `tests/` e o `tools/StatisticsChecks` em Release, num job `test`; a publicação no QA só acontece se o build e os testes passarem. Os verificadores com SQL real continuam a ser corridos à mão no DeviceTests.
