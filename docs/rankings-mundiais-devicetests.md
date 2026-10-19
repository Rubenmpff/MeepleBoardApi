# Rankings Amigos / Mundial — entrega em DeviceTests

Implementado e verificado localmente em 19/10/2026. Sem push, merge ou publicação. Apenas o host `tools/DeviceTestApi` regista os endpoints de rankings. A correção normal da recusa de acesso à coleção, descrita abaixo, também ficou apenas no código e nos commits locais.

## Contrato e privacidade

`GET /MeepleBoard/friend-rankings/games/{gameId}` aceita `scope=friends|world`; omitir significa `friends`. Conserva `metric=matches|wins`, `period=30days|year|all`, `timeZone` e `limit` até 50. Amigos conserva a paginação por `offset`. Mundial usa calendário UTC para todos os observadores (Amigos conserva o fuso escolhido); os limites devolvidos são os efetivos. Mundial só aceita `offset=0` e devolve `nextCursor` opaco para a página seguinte.

- Preferências existentes mantidas. `Off` continua a ser o valor por omissão, mesmo na base de dados. Nenhuma declaração histórica é criada.
- `PUT /preferences` só aceita `Public` com `consentVersion: "public-v1"`. Regista instante e versão do consentimento. A app mostra o alcance antes de «Guardar como Público». Cancelar não guarda.
- Público partilha nome de apresentação e totais de todos os jogos/períodos, incluindo partidas privadas. Não publica imagem de perfil nem abre partidas, perfis privados, coleções privadas, avaliações, notas ou fotografias. Público também é elegível entre amigos aceites, sem bloqueios e ativos.
- Só eu e Amigos podem consultar Mundial sem aparecer nele: `myRow` é separado e tem `position: null`. Desligado não consulta listas. Público sem partidas elegíveis também não recebe uma posição inventada.
- Mais partidas inclui todos os modos. Mais vitórias inclui apenas competitivo, vitórias explícitas e resultados declarados atuais sem contestações abertas; devolve partidas competitivas e número de resultados elegíveis separadamente. Não mede habilidade.

## Posição, bloqueios e continuação

A consulta SQL agrega e executa `RANK()` sobre TODOS os participantes públicos ativos elegíveis, antes dos bloqueios. Empates conservam a regra 1,2,2,4; o total de partidas não desempata vitórias. A ordenação dentro do empate usa nome e ID estável, sem alterar a posição. O Mundial com apenas uma pessoa elegível pode ter posição 1; Amigos conserva a regra de não inventar comparação sem outro amigo.

Só depois se filtram bloqueios em qualquer sentido, ainda no SQL, antes da paginação. A resposta contém apenas a página visível e o resumo próprio. Não envia linhas ocultas, marcadores de bloqueio, contagens de ocultos ou total global (`total: null`). A procura de mais uma linha serve apenas para determinar se há outra página VISÍVEL. Identidade e totais bloqueados nunca chegam ao cliente. Os saltos podem permitir inferência indireta, como aprovado; a posição global não fica congelada no tempo.

O cursor tem autenticação e encriptação AES-GCM com chave efémera do processo. Está vinculado à pessoa autenticada, jogo, medida, período, fuso, tamanho da página e instante de referência. Expira após dez minutos; reiniciar a API invalida-o. Não contém identificadores nem revisões legíveis pelo cliente.

Cada página volta a consultar o SQL, dentro da transação serializável já usada pelos rankings. Uma revisão SHA-256 da lista global relevante, consentimentos e política do observador é comparada com a revisão protegida pelo cursor. Alterações de totais, nomes, elegibilidade, visibilidade ou bloqueios invalidam a continuação com 409 e sem linhas antigas; a app limpa a página e pede atualização. Revogar e voltar a aderir também altera o consentimento e invalida a continuação antiga. Suspensão/eliminação excluem a pessoa e invalidam páginas anteriores quando alteram a comparação. Numa corrida, uma leitura que se serializou antes da revogação pode concluir com esse estado; pedidos iniciados depois respeitam a revogação. Não existe cache de agregados. A app limpa dados ao perder foco/ir para segundo plano e relê ao regressar.

Como qualquer resposta já recebida, uma captura ou cópia anterior não pode ser retirada; não há subscrição em tempo real. A garantia é sobre novas consultas e paginação, não sobre apagar dados já vistos.

As leituras mundiais têm um limite de 120 pedidos por minuto por pessoa, sem fila; excesso responde 429. A partição é distinta de Amigos, que não passa a consumir esse limite. Escritas/declarações não recebem este limitador de leitura.

## Migração aplicada apenas em DeviceTests

`20261019181810_AddPublicRankingConsent` acrescenta:

- `PublicConsentAt` e `PublicConsentVersion`, ambos opcionais, em `FriendRankingPreferences`;
- índice `(Visibility, UserId)` nas preferências;
- índice `(GameId, MatchDate)` nas partidas, conservando o índice anterior por GameId.

Nenhum `UPDATE`, eliminação de registos ou inferência de consentimento. O modelo/snapshot e as operações da migração foram auditados antes da aplicação. Não foi alterado o script de publicação QA. Declarações, revisões e contestações existentes são reutilizadas, sem novos mecanismos sociais.

## Erro 500 na coleção privada: causa normal e regressão

A causa estava em `MeepleBoardApi/Controllers/UserGameLibraryController.cs`, não no anfitrião: `Forbid(ex.Message)` interpreta a mensagem como nome de um esquema de autenticação inexistente. O mesmo defeito foi reproduzido num host independente, ambiente Testing, com o controlador/serviço normais, sem filtros DeviceTests nem SQL.

A correção no próprio controlador devolve HTTP 403 e apenas a mensagem da recusa. Não altera a decisão de autorização no serviço. A adaptação provisória exclusiva de DeviceTests foi retirada; não existe filtro para disfarçar o defeito. O teste de regressão falhou com 500 antes da correção e passou depois: anónimo recebe 401, terceiros não autorizados recebem 403 sem dados da coleção, o próprio conserva acesso, amigos aceites podem ler FriendsOnly e coleções Public continuam acessíveis. Ficou num commit separado, apenas local.

## Resultados automáticos

- **10 verificações de isolamento/modelo/migração** em `tests/FriendRankings.Tests` passaram.
- **17 testes HTTP/serviço/modelo de coleção** em `tests/Library.Tests` passaram, incluindo a regressão no controlador normal.
- **8 grupos SQL/HTTP mundiais** em `verify-world-rankings.cjs` passaram: consentimento, visibilidades, desconhecidos, Público entre amigos, posições entre observadores, fronteira de ano em UTC entre fusos, empates, cursor e adulteração, bloqueios nos dois sentidos, paginação filtrada, revogação, suspensão, eliminação, concorrência, projeção mínima e limitação de frequência.
- O mesmo verificador confirma que aderir a Público não amplia a projeção do perfil existente, mantém coleção privada/histórico reservado inacessíveis e não altera diários. Contestar sem amizade só é permitido a participantes da mesma partida; desconhecidos do ranking não ganham acesso.
- **13 grupos SQL/HTTP de regressão dos rankings entre amigos** passaram: revisões, lote atómico, concorrência com alteração da partida, contestações/resolução e preservação de avaliações/estatísticas.
- Todos os grupos SQL/HTTP usam pessoas novas da etiqueta `rankings` e removem o conjunto no fim. Não foi executado o setup de contas para roteiro nativo.
- Comparação do roteiro original antes e depois: **zero diferenças** face ao snapshot de 18/10. Os dados sintéticos da medição foram anulados integralmente. Contas preparadas preservadas.

Comandos dos verificadores: `node tools/DeviceTestApi/verify-world-rankings.cjs` e `node tools/DeviceTestApi/verify-friend-rankings.cjs`. Importar estes ficheiros não executa trabalho.

## Custo SQL com dados sintéticos

Medição em SQL Server local DeviceTests, com a mesma consulta do endpoint: **2 000 participantes públicos**, **100 000 partidas no jogo consultado** e **100 000 noutro jogo**, com declarações e resultados explícitos. Inserção e consulta dentro de uma única transação sempre anulada; nenhum dado de produção ou pessoa preparada foi usado. O medidor recusa qualquer servidor diferente de `127.0.0.1,14339` ou base diferente de `MeepleBoard_DeviceTests`.

Quatro execuções por caso: uma de aquecimento e três medidas, sem cache de agregados na app. Páginas de 30; o SQL procura até 31 linhas para a continuação. Offsets internos 0,990,1980, correspondentes a primeira/intermédia/última página. A API só permite chegar a estes offsets através dos cursores autorizados.

| Medida / período | Mediana inicial | Intermédia | Última | Leituras lógicas por execução |
| --- | ---: | ---: | ---: | ---: |
| Partidas / Sempre | 299,9 ms | 294,8 ms | 282,6 ms | 25 718–29 656 |
| Partidas / 30 dias | 202,2 ms | 205,7 ms | 204,7 ms | 33 077–37 015 |
| Vitórias / Sempre | 259,6 ms | 254,2 ms | 259,3 ms | 25 624–29 562 |
| Vitórias / 30 dias | 199,5 ms | 202,1 ms | 202,2 ms | 33 106–37 044 |

As 36 amostras medidas ficaram entre 199,1 e 366,3 ms. O plano de execução real confirmou utilização de `IX_Matches_GameId_MatchDate`. A última página devolveu 20 linhas e a inicial/intermédia até 31, sem materializar a lista mundial na aplicação.

Artefactos locais ignorados: `.device-tests/world-rankings-benchmark.json` e `world-rankings-query-plan.xml`. Executar o binário DeviceTests com `--benchmark-world` e a ligação local validada reproduz a medição; não inicia o servidor nem deixa as contas sintéticas gravadas.

Isto mede uma consulta de cada vez, com cache SQL aquecida e esta distribuição de dados. Não é um ensaio de carga concorrente, rede móvel ou capacidade de produção. A agregação/revisão continua a percorrer os dados relevantes por consulta; não há promessa de custo constante ao crescer. Medir de novo antes de qualquer publicação ou escala superior.

## App e validação nativa

A app conserva os componentes atuais e Amigos como âmbito inicial. Resultados da app e roteiro nativo curto em `MeepleBoardApp/docs/validacao-rankings-mundiais-devicetests.md`. Nove capturas WebKit reais e bundle iOS/Hermes não equivalem a testes nativos. A validação no iPhone, acessibilidade nativa e o cartão de partilha continuam pendentes. A API local foi reiniciada para carregar o código: o próximo teste no iPhone requer novo início de sessão, sem recriar contas.
