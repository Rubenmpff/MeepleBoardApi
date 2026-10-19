# Rankings entre amigos — implementação isolada em DeviceTests

**Extensão atual:** [Amigos / Mundial e Público, implementados só em DeviceTests](rankings-mundiais-devicetests.md). O contrato abaixo documenta a primeira entrega entre amigos; o relatório da extensão prevalece quanto a âmbitos, visibilidade Pública e paginação mundial.

Implementado em 19/10/2026. As rotas e o intercetor de revisões são registados **só por `tools/DeviceTestApi/Program.cs`**, que cria o ambiente DeviceTests e valida a ligação exclusiva `MeepleBoard_DeviceTests`. O arranque habitual da API não regista esta funcionalidade. Não há autorização de integração ou publicação.

## Dados e migração

`20261019161601_AddFriendRankings` adiciona apenas quatro tabelas e índices:

- `FriendRankingPreferences`: preferência global por pessoa (`Off`, `Private`, `Friends`); ausência de linha significa desligado.
- `FriendRankingMatchStates`: revisões de participação e resultado por partida, com `rowversion` SQL.
- `FriendRankingDeclarations`: uma declaração por pessoa/partida, associada às revisões vistas. Nenhuma confirmação histórica é inferida.
- `FriendRankingContests`: motivos, revisão contestada e resolução/retirada explícita por quem contestou. Não existe prazo nem decisão administrativa.

A migração foi auditada e aplicada **apenas em DeviceTests**. Não foi acrescentada ao script de publicação QA. Nenhuma migração foi aplicada em QA/produção. O modelo e o snapshot EF correspondem. AutoMapper não foi alterado.

As tabelas não alteram diários, avaliações, publicações, fotografias nem os agregados existentes. Confirmações e contestações deixam os endpoints existentes de estatísticas e avaliação pessoal idênticos; isso é comparado no verificador.

## Contrato autenticado

Prefixo: `/MeepleBoard/friend-rankings`.

| Método e rota | Alcance |
| --- | --- |
| `GET /availability` | Disponibilidade autenticada no host isolado. |
| `GET/PUT /preferences` | Só a preferência da pessoa autenticada; sem ID de terceiros no comando. |
| `GET /games/{gameId}` | `metric=matches|wins`, `period=30days|year|all`, `timeZone`, `offset`, `limit` (máximo 50); devolve totais, posição própria e limites temporais calculados pela API. |
| `GET /history` | Só partidas em que a pessoa participa, com jogo/período/paginação e `includeConfirmed`; dados concretos e revisões, sem campos do diário. |
| `GET /matches/{id}` | Resumo permitido ao participante, revisões, estado próprio e contestações abertas. Datas com UTC explícito. |
| `POST /confirmations` | Até 50 partidas distintas; escolhas separadas e revisões explícitas. Validação e gravação atómicas. Conflito devolve 409; não existe sucesso parcial. Repetir não duplica contagens. |
| `POST /declarations/remove` | Retirar apenas resultado ou participação e resultado próprios; nunca apaga o diário. |
| `POST /matches/{id}/contests` | Só participantes; motivo obrigatório, explicação opcional até 300 caracteres. Suspende resultados para vitórias e conserva participações. |
| `POST /matches/{id}/correction` | Só o criador que participa; resultado e modo explícitos, com as regras de resultados já existentes e revisão concorrente. Não altera avaliações fechadas. |
| `POST /contests/{id}/close` | Só o próprio contestante: resolver após correção relevante ou retirar por engano. Não declara pelos restantes nem restaura confirmações antigas. |

A comparação inclui o próprio e apenas amigos **aceites**, ativos, sem bloqueio em qualquer direção e com opção `Friends`. Quem escolhe `Private` pode comparar-se, mas não aparece aos amigos. Desligar, suspender ou eliminar deixa de dar acesso/visibilidade. Não há cache de agregados; a leitura consistente valida as permissões e os dados na mesma transação. Posições são pessoais, calculadas antes da paginação, com empates `1, 2, 2, 4`. Sem outro amigo com partidas elegíveis, não se inventa uma competição individual.

`matches` inclui todos os modos. `wins` inclui só competitivo explícito e distingue N partidas de R resultados elegíveis; desconhecido, legado sem resultado explícito e modo desconhecido não se tornam vitórias por inferência. Partilha apenas totais, não IDs/datas/valores ou detalhes das partidas dos amigos.

## Revisões e concorrência

O intercetor do host compara valores persistidos, inclusive nos percursos atuais que anexam entidades sem tracking. Resultado, modo e composição da mesa invalidam resultados; jogo/data efetiva invalidam também participação. Remover e voltar a adicionar um jogador não restaura a declaração antiga. Pontos sem alteração do resultado, notas, fotografias, avaliações e duração não invalidam.

Confirmações em lote e alterações concorrentes usam transações, locks consistentes e revisões. Retentativas após conflito transacional descartam tracking da tentativa anulada. Confirmar uma revisão antiga falha integralmente. Controladores existentes também devolvem 409 para conflitos otimistas de revisão neste host.

Eliminar uma conta retira as suas declarações e preferência e apaga identidade/texto da sua contestação, conservando o estado mínimo de integridade. Uma contestação sem resolução continua a excluir resultados, mesmo que a pessoa deixe a app, seja suspensa ou elimine a conta. Não há quórum de confirmações para partidas sem contestação.

## Verificação concluída

- 13 suites isoladas da API, incluindo oito verificações novas de ambiente/esquema.
- 13 grupos SQL/HTTP em `verify-friend-rankings.cjs`: autorização real, visibilidade, filtros, empates, histórico, integridade de avaliações/estatísticas, invalidação, correção/contestação/retirada, bloqueios, suspensão, eliminação, conflito após revisão e concorrência real sobre um lote de várias partidas.
- Os conjuntos descartáveis desses testes são removidos no fim, incluindo jogos, partidas e metadados próprios. Não se usam contas dos roteiros preparados.
- Roteiro existente comparado antes/depois com o snapshot de 18/10: **zero diferenças**.

`node tools/DeviceTestApi/verify-friend-rankings.cjs` executa só o verificador novo. A revisão visual e o roteiro nativo estão em `MeepleBoardApp/docs/validacao-rankings-devicetests.md`.
