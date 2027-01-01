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

**Pesquisa combinada** (`GameService.SearchSuggestionPageAsync`): o catálogo vem primeiro, com ordem, filtros e páginas do SQL. A seguir vêm os jogos locais (`Game`) que o catálogo não encontrou para o texto e, para quem tem sessão e escreve 3 ou mais letras, os jogos da listagem do BGG (`/search`) que o catálogo também não encontrou. A junção é feita pelo ID do BGG; se o mesmo jogo existir em mais de uma fonte, ganha o jogo local. Ter resultados locais nunca impede o BGG de ser consultado. A App carrega 10 de cada vez com o botão «Carregar mais jogos»; não há limite artificial de resultados (`MaxSearchItems` 5000 só protege a memória e é declarado como `truncated`).

Os filtros que precisam de detalhes (jogadores, nota mínima) excluem os jogos do BGG que não os têm, e esse número é declarado em `excludedByFilters`. As ordenações que precisam de detalhes (mais conhecidos, nota BGG) põem esses jogos no fim, declarados em `withoutSortData`. Tipo, relevância, ano e nome aplicam-se à lista inteira. Não se consultam os primeiros N jogos só para filtrar. O `/thing` (20 IDs por pedido) só é pedido para os jogos do BGG da página mostrada e serve apenas para mostrar capa e detalhes.

Como o resultado é exposto, de forma compatível com o APK instalado:
- `/count` devolve `total`, `external` (`ok`, `unavailable` ou `off`), `excludedByFilters`, `withoutSortData` e `truncated`;
- as listas devolvem os mesmos dados nos cabeçalhos `X-Search-External`, `X-Search-Excluded-By-Filters`, `X-Search-Without-Sort-Data` e `X-Search-Truncated`.

Pedidos ao BGG (`BggRequestBudget`, singleton partilhado por pesquisa, detalhes e expansões):
- máximo de 12 pedidos novos por minuto e 2 em simultâneo para toda a API;
- um único pedido partilhado entre pedidos iguais simultâneos;
- tempo-limite próprio de 20 s;
- pausa de 60 s após uma falha; uma falha (incluindo uma página que não é `<items>`) nunca é guardada como «sem jogos»;
- User-Agent `MeepleBoard/1.0`.

Cache limitada (`SizeLimit` 100 000 jogos):
- listagem por pesquisa: 6 h («sem jogos» 30 min);
- detalhes por jogo: 24 h;
- ligações de expansões: 6 h;
- conjunto combinado por pesquisa, filtros e ordenação: 2 min;
- IDs do catálogo por texto: 5 min.

Desligável com `Bgg:SearchFallback:Enabled=false`.

**Expansões de uma partida** (`GET /game/{id}/expansions`): devolve as expansões compatíveis que já estão no MeepleBoard e as que o BGG lista para o jogo base, incluindo jogos locais importados com outra base. As que ainda não foram importadas têm `id` nulo e o seu `bggId`. O cabeçalho `X-Expansions-External` distingue «o BGG não tem expansões» (`ok` com lista vazia) de «o BGG não respondeu» (`unavailable`).

Criar, editar e `PATCH …/expansions` aceitam `expansionBggIds`. Estas expansões são importadas (`ResolveMatchExpansionsAsync`) **antes** de qualquer escrita da partida, para que nenhum pedido externo corra dentro de uma transação SQL. Uma expansão que o BGG não lista para esse jogo é recusada. Se o BGG não responder, nada é gravado e a App pede para tentar de novo.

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

**Conformidade com o BGG.** A aprovação do token (11/02/2026) não é tratada como autorização para todas as utilizações dos dados. As páginas oficiais (termos da XML API, licença comercial, política de dados) recusam leitura automática (403). Não foram verificadas aqui, e não se contornou essa restrição. Têm de ser lidas por uma pessoa com sessão iniciada no BGG antes de qualquer decisão. Não se faz scraping: só se usam a XML API com token e o dump publicado pelo BGG.

Já feito:
- pedidos limitados e em cache (ver acima);
- User-Agent identificado;
- nada é importado por pesquisar;
- atribuição «Dados dos jogos do BoardGameGeek» com o logótipo «Powered by BGG» e ligação para o BGG nos resultados da pesquisa, no seletor de jogos da partida, na ficha do jogo (ligação para a página BGG do jogo) e no «Sobre»;
- a tradução de descrições do BGG está **suspensa** e não existe código para ela.

Perguntas para confirmação oficial do BGG (antes de uso comercial e antes de importar o dump completo):
1. A aprovação do token cobre cada uso atual: pesquisa ao vivo, guardar a ficha dos jogos escolhidos, sincronização diária, capas e o catálogo local?
2. O ficheiro de rankings (dump) está coberto por essa aprovação, ou precisa de autorização própria?
3. Uso comercial (anúncios, subscrição, preço, app paga) exige a licença comercial do BGG? Em que condições e com que custos?
4. Podem aparecer anúncios ao lado de dados do BGG?
5. Quanto tempo se pode guardar a cópia local (catálogo e fichas) e com que frequência deve ser atualizada?
6. Tokens de pesquisa, normalização de nomes, rankings combinados ou uma tradução das descrições contam como «modificação» dos dados? A tradução é permitida?
7. As capas podem ser mostradas a partir dos servidores do BGG (hotlinking) ou devem ser guardadas? Alguma delas pode ser guardada?
8. Onde e como deve aparecer a atribuição: em cada lista, em cada ficha, ou basta no «Sobre»? O logótipo atual é o correto?
9. O token de QA está registado como uso não comercial? É preciso um token próprio para produção?
10. Os limites de pedidos atuais (12 por minuto, 2 em simultâneo) estão dentro do que o BGG espera?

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
