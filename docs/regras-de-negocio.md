# Regras de negócio

Regras aplicadas pela API. A app mostra apenas o que o servidor permite; nenhuma regra depende só da interface. Quando uma regra existe apenas no anfitrião DeviceTests, isso está indicado.

Convenções: «amigo» é sempre uma amizade aceite. «Bloqueio» é um bloqueio em qualquer sentido entre duas pessoas. As datas são guardadas em UTC.

## 1. Contas e autenticação

- **Registo e palavra-passe:** email, nome de utilizador e palavra-passe. A app e o Identity exigem o mesmo (desde 2026-12-05): pelo menos 8 caracteres, uma maiúscula (A-Z), uma minúscula (a-z), um algarismo (0-9) e um caráter que não seja nenhum destes. A palavra-passe é validada e enviada tal como foi escrita, sem retirar espaços, no registo, na entrada e na nova palavra-passe. Só se aplica a palavras-passe novas.
- **Entrar:** só com email confirmado. Uma conta inexistente e uma palavra-passe errada recebem a mesma resposta («Invalid credentials»); o aviso de email por confirmar só aparece com a palavra-passe certa.
- **Recuperar palavra-passe e reenviar confirmação:** respondem da mesma forma, haja ou não conta (S1, 2026-12-04). Pedido aceite, incluindo sem conta, conta por confirmar na recuperação ou já confirmada no reenvio: 200 com `code: email_request_accepted`. Limite atingido: 429 com `code: too_many_requests`. Endereço vazio: 400. Uma falha real do envio continua a ser 500. Limites: 60 segundos entre pedidos e 3 por dia, por endereço (`EmailRequestThrottle`, contado antes de procurar a conta, só com o hash do endereço normalizado, em memória) e por conta (`EmailResendLogs`, persistente). Limites aceites: o tempo de resposta não é igual (só há envio quando há conta) e o contador por endereço recomeça quando a API reinicia e não é partilhado entre instâncias.
- **Tokens:** JWT de acesso com 30 minutos (`Jwt:ExpiryMinutes`, entre 5 e 120) e refresh token de 7 dias, trocado por um novo em cada renovação; um refresh token usado deixa de servir, e com pedidos simultâneos só o primeiro renova. A app renova sozinha antes de o token expirar, por isso quem a usa não volta a entrar enquanto renovar dentro dos 7 dias. Em cada pedido autenticado, `OnTokenValidated` confirma que a conta existe, não foi eliminada nem está suspensa e que o token foi emitido depois de `TokensRevokedAt`.
- **Terminar sessão** (`POST /auth/logout`, com `refreshToken` e `expoPushToken` opcionais): revoga o refresh token desse dispositivo, só se for da própria conta, e retira o token de push se ainda for o desse dispositivo. Responde 200 em qualquer caso; as outras sessões e telemóveis da conta ficam.
- **Terminar sessão sem Internet:** a app termina logo a sessão local e guarda só o hash SHA-256 do refresh token (não serve para renovar) e o token de push. No arranque seguinte com rede envia-os a `POST /auth/offline-logout` (sem sessão, 20 pedidos em 10 minutos por IP), que revoga esse refresh token e retira o token de push se ainda for o desse telemóvel; responde sempre 204. Limite: se a app não voltar a abrir com rede, o refresh token só deixa de valer quando expirar (7 dias) e as notificações continuam até outra conta registar o telemóvel.
- **Token de push:** pertence a uma só conta. Ao registá-lo, é retirado de qualquer outra conta que o tivesse, para um telemóvel nunca receber notificações de outra pessoa. `logout-all` (não usado pela app) termina todas as sessões da conta: revoga os refresh tokens, recusa logo os access tokens já emitidos e retira o token de push; as outras contas não são afetadas.
- **Ligações nos emails:** `meepleboard://confirm-email` e `meepleboard://reset-password`. Os URLs web de `meepleboard.com` estão fixos no `AuthService`, e o domínio não está registado.
- **Perfis:** `Admin`. Listar, consultar, criar, editar e apagar utilizadores é só para administradores. `users/me`, `push-token`, `library-privacy` e `duration-sharing` servem a própria conta.
- **Login externo:** os fornecedores Google e Apple só são registados quando têm credenciais. A app não os usa.
- **Tentativas de entrada falhadas** (`LoginAttemptGuard`, contadas pelo endereço de email antes de procurar a conta, por isso um endereço sem conta comporta-se igual): 5 falhas do mesmo cliente para o mesmo endereço em 15 minutos bloqueiam esse cliente para esse endereço durante 15 minutos (429 `too_many_attempts`, mesmo com a palavra-passe certa); 20 falhas para o mesmo endereço, de qualquer cliente, bloqueiam clientes novos durante 15 minutos, mas não os que entraram com sucesso nessa conta nos últimos 30 dias. Assim, falhas de outra pessoa não impedem a dona da conta de entrar a partir da sua ligação habitual. Os contadores estão em memória (recomeçam ao reiniciar e não são partilhados entre instâncias).
- **Limites por endereço IP** (secção `RateLimiting`): 100 pedidos por minuto em geral; entrar 5 em 10 minutos; registo 10 por hora; recuperação e reenvio 10 em 10 minutos; nova palavra-passe 3 em 10 minutos; confirmar email 5 em 30 minutos.
- **Endereço do cliente:** nunca vem de um cabeçalho do cliente. Localmente e no DeviceTests usa-se o endereço da ligação. Atrás do App Service (`ReverseProxy:TrustForwardedHeaders = true`) usa-se só o último valor de `X-Forwarded-For`, acrescentado pelo proxy; valores injetados à esquerda são ignorados. `X-Forwarded-Proto` dá o esquema `https` das ligações geradas pela API.
- Os registos de falhas de entrada não incluem o email.

## 2. Amizades, pesquisa e privacidade

- Pedido, aceitação, recusa e remoção de amizade. Ao bloquear, a amizade e os pedidos pendentes entre os dois são apagados.
- A amizade é necessária para: convidar para sessões e campanhas, registar partidas fora de sessões, comparar estatísticas (Companhia), ver uma coleção «Só amigos» e entrar nos rankings Amigos.
- **Privacidade da coleção:** `Public`, `FriendsOnly` ou `Private`. O preço pago nunca é devolvido a terceiros.
- **Presença online** (`IsOnline`, atividade nos últimos minutos): só entre amigos aceites, na lista de amigos, na pesquisa e no perfil. Para desconhecidos e pedidos pendentes é sempre `false`; com bloqueio, a pessoa nem aparece.
- Contas eliminadas e pessoas com bloqueio não aparecem na pesquisa.

## 3. Comunidade: bloqueio, denúncias, suspensão e filtro

**Bloqueio** (`UserBlocks`):

- Cada pessoa cria e remove apenas o seu bloqueio. Desbloquear não restaura a amizade; o bloqueio da outra pessoa, se existir, mantém-se. A outra pessoa nunca é avisada.
- Com bloqueio: a pessoa não aparece na pesquisa; o perfil, a coleção e os jogos jogados respondem 404; as vistas em conjunto respondem como para quem não é amigo; os pedidos de amizade são recusados; as publicações de um deixam de aparecer ao outro, na lista e na contagem.
- Fica aberto o que já existia: partidas, diários e sessões partilhadas continuam acessíveis, com nomes e resultados.
- **Convites:** um convite pendente que um bloqueio tornou impossível de aceitar sai de `GET /session/mine`; o detalhe traz `inviteAvailable: false`; aceitar responde 409; recusar continua possível. Ninguém aceite é retirado e nenhuma sessão é cancelada.
- **Novos convites** são recusados com bloqueio entre a pessoa convidada e quem organiza ou qualquer participante aceite ou pendente. Mensagem neutra: «Não é possível convidar esta pessoa.»
- **Partidas novas** são recusadas se dois jogadores tiverem bloqueio entre si, seja quem for que regista, também com IDs enviados diretamente.

**Denúncias:**

- **Pessoa:** motivos `Abuse`, `Harassment`, `OffensiveName`, `Spam`, `Other`; uma denúncia aberta por par.
- **Fotografia do diário:** só quem jogou a partida, nunca sobre uma fotografia sua.
- **Publicação:** ver secção 7.
- Nada é automático para pessoas e fotografias: nenhuma denúncia suspende nem apaga.
- **Moderação** (`/admin/moderation/...`): pessoas «Arquivar», «Suspender», «Levantar suspensão»; fotografias «Manter» ou «Remover fotografia». O administrador só abre uma fotografia enquanto há uma denúncia aberta.

**Suspensão:** 7 dias, 30 dias ou até revisão, sempre com motivo. Ao suspender, `TokensRevokedAt` passa à data da suspensão e os refresh tokens são apagados. O login responde 403 com `code: account_suspended` e `suspendedUntil`, nunca com o motivo. No fim, os tokens anteriores não voltam a funcionar. É diferente do bloqueio do Identity por tentativas falhadas.

**Filtro de termos (PT/EN):** `ContentFilter` compara palavras e expressões inteiras, sem acentos nem maiúsculas, e nunca dentro de outras palavras. Aplica-se a: nome de utilizador, local e resumo da partida, nome e local da sessão, nome, notas e títulos de encontro da campanha, etiquetas do diário, comentário publicado, título e autor de recurso sugerido. Não se aplica a notas privadas, rascunhos por publicar nem URLs. Foram retiradas expressões com falsos positivos em contexto de jogo («cabra», «fag», «rape», «go die», «vou-te matar», «I will kill you»). A lista é uma proteção inicial e incompleta; ameaças reais continuam proibidas e são tratadas por denúncia.

## 4. Catálogo, jogos e BoardGameGeek

- Leituras do catálogo são públicas (`GET /game`, rankings, sugestões, ficha). Criar um jogo é só para administradores (fica aprovado). Pesquisa que importa do BGG, `POST /game/import/{bggId}` e o `BGGController` exigem conta.
- Listas públicas do catálogo (`GET /game` e `GET /game/rankings`): páginas de 1 a 50 jogos (por omissão 10; a app usa 20 nos rankings) e índice limitado; o total é contado em SQL, sem carregar o catálogo.
- **Ficha BGG** (`Game.SetBggSheet`): `MinPlayTime`, `MaxPlayTime`, `MinAge` e `AverageWeight` (1–5, duas casas). Zero ou fora do intervalo é «sem dado»; sem mínimo nem máximo usa `playingtime`; mínimo e máximo trocados são corrigidos. Atualizada na importação e pelo `BGGSyncJob`.
- **Comunidade BGG** (`Game.SetBggCommunity`, fases 3–4, migração `GameBggCommunity`): lida no mesmo pedido `/thing` da importação e do `BGGSyncJob`, sem pedidos nem sincronizações novas. Guarda os votos em bruto de `suggested_numplayers` (uma linha por número, incluindo «N+», que quer dizer mais de N), as votações de idade e de dependência da língua, e as categorias, mecânicas, autores e editoras com o ID e o nome original em inglês (tradução suspensa). As conclusões ficam em colunas à parte (`BggBestPlayers`, `BggRecommendedPlayers`) com as regras de outubro: «Melhor com N» quando «Best» tem mais votos do que cada uma das outras respostas; «Recomendado com N» quando «Best» + «Recommended» > «Not Recommended»; empate = sem conclusão; um número só conta com pelo menos 10 votos (critério MeepleBoard). Confirmadas contra o resumo do próprio BGG na amostra de 29/12/2026 (Wingspan, Codenames, Ticket to Ride, Gloomhaven, Catan). `BggPlayerPollVotes` nulo = jogo ainda não lido desde que estes dados existem; nada é inventado. Um DTO que não veio do XML do BGG nunca apaga estes dados. Vão no detalhe do jogo, nas entradas da biblioteca e nos jogos jogados (estes dois também com `AverageWeight`).
- **Pesquisa combinada:** primeiro o catálogo, depois os jogos do MeepleBoard que o catálogo não encontrou e, com conta e com 3 ou mais letras, os jogos que o BGG lista e que o catálogo não encontrou. Cada jogo aparece uma vez (junção pelo ID BGG; o jogo do MeepleBoard ganha). Haver resultados locais nunca impede a consulta ao BGG. A App mostra 10 de cada vez com «Carregar mais jogos», sem limite artificial (5000 é só uma proteção de memória, e a App diz quando a lista foi cortada). Um filtro que precisa de dados que a listagem do BGG não tem (jogadores, nota mínima) deixa esses jogos de fora e a App diz quantos ficaram de fora. Uma ordenação sem esses dados (mais conhecidos, nota BGG) põe-nos no fim e a App avisa. Se o BGG falhar ou o limite de pedidos for atingido, a App diz que o BGG não foi consultado: nunca apresenta a lista como completa. Nenhum jogo é importado até ser escolhido. Pormenores em [arquitetura.md](arquitetura.md#catálogo-bgg-e-pesquisa).
- **Total da pesquisa** (`GET /game/suggestions/count`, FILT-TOTAL01): conta em SQL os mesmos candidatos (nome e início de palavra, sem duplicados) com os mesmos filtros que as páginas de `/game/suggestions` (tipo, jogadores, rating BGG mínimo); a ordenação e a página não mudam o total. Pesquisa vazia = 0. Com um carácter, conta os jogos locais que essa pesquisa lista. O total inclui as três fontes, sem duplicados, e vem com o estado do BGG (`external`) e com o número de jogos excluídos por filtro, sem dados de ordenação ou cortados.
- **Expansões:** ligadas por `BaseGameId`; o detalhe do jogo base devolve-as.
- **Atribuição BGG:** logótipo «Powered by BGG» legível e ligado ao BoardGameGeek junto dos dados (ficha do jogo, «Sobre», resultados da pesquisa e seletor de jogos da partida, com «Dados dos jogos do BoardGameGeek»); avaliação BGG sempre separada da MeepleBoard; descrições mostradas sem alteração nem tradução («Texto original do BoardGameGeek, sem tradução»), com a tradução suspensa até o BGG esclarecer as condições; proibido usar os dados para treinar IA. Uso da XML API aprovado pelo BGG por email de 11/02/2026; dúvidas sobre monetização e importação do catálogo estão nas pendências.
- **Recursos** (links externos, nunca ficheiros alojados): tipos `Rules`, `HowToPlay`, `Playthrough`, `PrintModel` (com categoria obrigatória), `Unboxing`, `Material`; idioma ISO 639-1 ou nulo; URL https até 500 caracteres; estados `Pending`, `Approved`, `Rejected`. Qualquer conta sugere (fica `Pending`) e reporta (`BrokenLink`, `WrongGame`, `WrongLanguage`, `Incompatible`, `Other` com descrição); um relato aberto por pessoa e recurso. Só administradores criam, aprovam e gerem. URL repetido no mesmo jogo é recusado (409), exceto se o anterior foi rejeitado. Um idioma pedido inclui os recursos sem idioma.
- **Amigos que têm o jogo** (`GET /game/{id}/friend-owners`): só amigos, só o estado «Tenho», só bibliotecas `Public` ou `FriendsOnly`. Não devolve preço, estado nem privacidade.

## 5. Biblioteca

- Estados: `Owned` (Tenho), `Wishlist` (Quero) e `Played`. `Played` é guardado e devolvido, mas o seu significado não está decidido (L-PLAYED01); o filtro «Já joguei» da app deriva das partidas.
- **Preço:** vazio é desconhecido (`null`), zero é gratuito, até duas casas (`decimal(18,2)`). Não há moeda nem data de compra.
- Remover apaga só a entrada da coleção, nunca o jogo nem as partidas.
- O total da app soma o estado «Tenho»; o método de total da API soma todos os estados com preço (BL01, por decidir).
- **Etiquetas pessoais** (7.4, `/users/me/tags` e `PUT /users/me/games/{gameId}/tags`): rótulos privados dos jogos da própria coleção (Tenho e Quero). Não são as etiquetas do diário das partidas. Só a própria pessoa as lê e altera; nenhuma outra rota as devolve (coleção pública ou de amigos, «quem tem», perfil, estatísticas, rankings). Até 30 por pessoa e 10 por jogo; nome de 1 a 30 caracteres, espaços aparados; não há duas com o mesmo nome sem contar maiúsculas nem acentos (409). Só etiquetas próprias e só jogos da própria coleção. Mudar o nome mantém os jogos; apagar uma etiqueta tira-a dos jogos, que ficam na coleção; remover um jogo da coleção tira-lhe as etiquetas. O filtro da app combina várias com «qualquer uma» (por omissão) ou «todas».

## 6. Partidas

**Autoria e edição:**

- `CreatorId` é quem registou. Partidas antigas sem autor ficam sem edição.
- Só o criador atualiza, elimina, fecha o diário à mão, corrige a duração, corrige as expansões, corrige o resultado e acrescenta ou remove jogadores.

**Participantes:**

- Quem regista é sempre participante e não pode ser removido. Um ID repetido conta uma vez.
- **Corrigir jogadores e resultado** (`PUT /matches/{id}/players`): só o criador. O pedido traz a lista final de jogadores e o resultado completo (modo, resultado, vencedores, vitória partilhada, pontuações), validados como ao registar, e tudo é gravado numa só operação. Quem entra segue as regras acima (sessão, campanha ou amizade, sem bloqueios) e é notificado como numa partida nova. Quem sai perde o resultado e a pontuação dessa partida; o seu diário fica guardado mas deixa de contar e de lhe estar acessível, a avaliação MeepleBoard do jogo é recalculada e as declarações de rankings da partida são invalidadas. As estatísticas leem sempre os jogadores atuais.
- **Rotas antigas por jogador** (`POST`/`DELETE /matches/{id}/players/...`): nunca retiram o criador; com resultado explícito, só aceitam se o resultado continuar válido; sem ele, retirar o vencedor ou ficar abaixo de dois jogadores pede que se corrija também o resultado. Estas recusas respondem 409 com o motivo.
- Competitivo e cooperativo exigem pelo menos dois participantes distintos; solo exige exatamente um e nunca existe dentro de sessões.
- Fora de sessões, cada outro jogador tem de ser amigo de quem regista. Numa sessão, só participantes aceites. Num encontro de campanha (pedido com `campaignId`), só membros aceites dessa campanha, mesmo sem amizade.
- Uma sessão terminada recusa partidas novas (409).

**Modos e resultados:**

| Modo | Participantes | Resultado |
| --- | --- | --- |
| Competitivo | 2 ou mais | Vitória (um ou vários vencedores; vários exigem `sharedVictoryAllowed`), empate no 1.º lugar (2 ou mais empatados; os restantes perdem) ou não definido |
| Solo | exatamente 1 | Vitória, derrota, empate ou não definido |
| Cooperativo | 2 ou mais | Vitória, derrota, empate ou não definido da equipa, igual para todos |

- O modo nunca muda pelo número de jogadores. A pontuação nunca decide o resultado. Equipas adversárias e semicooperativo não existem no contrato.
- Contrato: `gameMode`, `result` (`Win`, `Loss`, `Draw`, `Undefined`), `resultPlayerIds`, `sharedVictoryAllowed`; cada participante tem `outcome`; a leitura devolve `winnerIds` e `resultSource` (`Explicit` ou `Legacy`).
- **Registos antigos:** `Result = null` é um registo antigo; nada é reclassificado nem preenchido. `WinnerId`, `IsWinner` e `IsSoloGame` antigos mantêm-se e `winnerId` só é devolvido quando há exatamente um vencedor individual. «Não definido» (`Undefined`) é uma escolha definitiva e é diferente de um registo antigo.
- **Modo não oficial** (fora dos modos do catálogo, com justificação): conta na média pessoal, nunca na média MeepleBoard nem nos rankings.

**Pontuações:** inteiros com sinal (`int`, de −2 147 483 648 a 2 147 483 647); zero é um valor. Com `scoresEnabled = true`, todos os participantes têm de ter pontuação; com `false`, nenhum. Pedidos antigos que omitem a opção continuam válidos. Pontuações antigas incompletas são lidas como estão; `null` nunca passa a zero.

**Data:** guardada em UTC, com tolerância de um minuto para o futuro.

**Duração:** `DurationInMinutes` e `DurationMethod` (`Measured`, `Estimated`, `Unknown` = «Não sei», `Pending` = «por indicar»). Medida ou estimativa exige pelo menos 1 minuto; «Não sei» e «por indicar» não têm minutos. «Por indicar» é a duração deixada para depois no registo rápido: preenche-se no detalhe (`PATCH /matches/{id}/duration`, só o criador) e até lá não conta. Sem método: registo anterior à pergunta («método não indicado»); com 0 minutos fica guardado mas nunca conta.

**Avaliação no registo:** obrigatória, de 0 a 10 em meios pontos, zero válido. Cria apenas a entrada de diário de quem regista, nunca a dos outros.

**Expansões:** ver EXP01 abaixo.

**Leitura e privacidade:**

- Só participantes leem partidas: listagem, detalhe, histórico, última partida e pendências.
- Resumo, avaliações, etiquetas e fotografias são partilhados entre participantes. As notas do diário só são devolvidas ao autor.
- `Matches.Notes` é legado: continua guardado e nunca é devolvido; partidas novas não o criam.
- O histórico pessoal (`/statistics/me/matches`) aceita no máximo 3660 dias, por isso «Todas as datas» cobre 10 anos (H-LIST01).

**Expansões (EXP01):** cada partida guarda as expansões usadas (`ExpansionIds` e `ExpansionBggIds` ao criar; `MatchDto.Expansions` ao ler, por nome). Podem escolher-se várias. São oferecidas as que já estão no MeepleBoard e as que o BGG lista para o jogo base; estas últimas vão pelo ID BGG e são importadas antes de a partida ser gravada (nenhum pedido ao BGG dentro da transação). Se o BGG não responder, a App diz que não foi possível consultar as expansões (não é o mesmo que «sem expansões») e deixa tentar de novo. Só expansões do jogo da partida (ligadas pelo ID ou pelo ID BGG do jogo base, ou listadas pelo BGG para esse jogo), cada uma uma vez, até 30. Corrigem-se depois só pelo criador: `PATCH /matches/{id}/expansions` (lista vazia remove todas) ou `PUT /matches/{id}` com `expansionIds` e `expansionBggIds` (sem o campo ficam como estão; mudar de jogo com expansões do anterior é recusado). Partidas antigas não têm expansões: nada é presumido. A ligação desaparece com a partida; um jogo usado não pode ser apagado.

**Gravação atómica:** a partida, os jogadores, a entrada do diário de quem regista e as expansões gravam-se num só `SaveChanges`; um pedido recusado não deixa nada.

**Cartão de partilha:** `GET /matches/{id}/share-card` exige participação e devolve apenas nome do jogo, data, modo, resultado próprio, pontuação própria, duração com método e, opcionalmente, o número cronológico da partida para essa pessoa (ordem por data UTC, criação UTC e ID).

## 7. Diário, avaliações e experiências

- **Uma avaliação por participante e partida,** de 0 a 10 em meios pontos; zero é avaliação. Depois de guardada fica fechada: outro valor é recusado (409). Notas e etiquetas continuam editáveis. As avaliações antigas ficaram fechadas com o valor que tinham.
- **«Avaliar depois» (C5):** ao registar, `RatingDeferred: true` sem avaliação cria a entrada do diário à espera («por avaliar»); a partida fica nas avaliações pendentes de quem adiou, mesmo depois de o diário fechar, até avaliar (uma vez, como qualquer avaliação). Avaliar e adiar ao mesmo tempo é recusado; sem `RatingDeferred` a avaliação continua obrigatória (clientes atuais).
- **Fecho do diário:** o criador pode fechar à mão; o `MatchCleanupJob` fecha os diários expirados (`AutoCloseAt`) de hora a hora. Quem não avaliou fica com a entrada pendente e pode avaliar depois.
- **Fotografias:** novas fotografias vão para o Cloudinary como recurso `authenticated`; resultados públicos são recusados. A API serve-as em `GET /campaigns/matches/{m}/journal/photos/{entry}/{key}`, com participação verificada e `Cache-Control: no-store`; o cliente nunca recebe o URL assinado. Antes de guardar, o servidor retira os metadados identificativos (EXIF, GPS, XMP, IPTC, comentários, blocos de texto PNG), mantendo os píxeis, a orientação e os dados de cor. Formatos aceites: JPEG, PNG e WebP. Fotografias antigas do tipo `upload` podem continuar públicas no Cloudinary (PR02); a app mostra-as como indisponíveis e continuam a contar para o limite.
- **Média pessoal:** todas as avaliações próprias do jogo, incluindo partidas não oficiais.
- **Média MeepleBoard:** avaliações de partidas oficiais, uma por experiência, de quem continua na partida, mais as avaliações antigas guardadas na própria partida. Guarda `MeepleBoardRatingsCount` e `MeepleBoardRaters` (autores desconhecidos contam como um). Abaixo de 5 avaliações a app mostra «Poucas avaliações».
- **Recálculo** (`GameRepository.RecomputeMeepleBoardRatingAsync`): ao registar, avaliar, apagar uma partida, mudar o jogo, acrescentar ou retirar jogadores, eliminar uma conta e em `POST /game/rankings/recompute` (administradores).
- **Ranking de jogos:** só jogos com pelo menos 5 avaliações de 3 pessoas distintas, em partidas oficiais. A mesma média dá a mesma posição; o número de avaliações e o nome só ordenam a apresentação.
- **Publicação** (opcional, exige a avaliação dada): mostrar a avaliação com o nome e/ou um comentário até 500 caracteres, escolhas independentes e retiráveis em separado. Publicar ou retirar nunca altera a avaliação nem as médias. Limite de 20 publicações novas em 24 horas. Fotografias publicadas são apagadas com a publicação.
- **O que é público** (`GET /game/{id}/experiences`): nome, avaliação e comentário publicados, modo, número de jogadores e mês. Nunca a partida, os outros participantes, o local, as notas nem o ID do autor.
- **Denúncias de publicações:** motivos `Abusive`, `Spam`, `PersonalData`, `OffTopic`, `Other` (detalhe até 300); não sobre a própria; uma aberta por pessoa. Três pessoas diferentes ocultam o comentário até revisão. Moderação: manter, ocultar ou repor. O autor vê que está oculto e porquê.

## 8. Sessões

- **Criação:** pelo menos um amigo convidado além do organizador; os convites começam pendentes. Toda a lista é validada antes de gravar; uma lista com não amigos é recusada por inteiro.
- **Convites posteriores:** só o organizador, só em sessões agendadas, só amigos e sem bloqueios. Ninguém recebe dois convites, nem quem recusou; quem saiu ou foi retirado pode voltar a ser convidado (o convite recomeça pendente). Envio pessoa a pessoa, sem transação de lote.
- **Prazo de resposta:** `ResponseDeadline` é opcional; o prazo efetivo é `ResponseDeadline ?? ScheduledStartDate`.
- **Retirar** (`DELETE /session/{id}/players/{userId}`): só o organizador, com a sessão agendada ou a decorrer, e nunca a si próprio; serve para convites pendentes e para quem aceitou (estado `Removed` = 4, com `LeftAt`). Numa sessão a decorrer, o último convidado aceite não é retirado (409): para acabar, termina-se a sessão. A pessoa retirada recebe uma notificação (`session_update`).
- **Sair** (`POST /session/{id}/leave`): só quem aceitou, com a sessão agendada ou a decorrer (estado `Left` = 3, com `LeftAt`). O organizador nunca sai (409): termina ou cancela a sessão. Se sair o último convidado aceite de uma sessão a decorrer, a sessão termina nesse momento. O organizador é notificado.
- **Depois de sair ou ser retirado:** a pessoa deixa de contar como participante (não regista partidas na sessão nem responde ao convite), mas continua a ver a sessão como histórico. As partidas já registadas não mudam: quem nelas jogou continua lá, com resultado, pontuações, estatísticas e diário.
- **Compatibilidade (SESS-COMPAT01):** o detalhe e as listas de sessões enviam em `players` só quem está convidado, aceitou ou recusou (estados 0–2) e, em `formerPlayers`, quem saiu (3) ou foi retirado (4). Uma app anterior a estes estados nunca os recebe; a app atual junta as duas listas.
- **Estados:** Agendada (`Upcoming`), A decorrer (`Active`), Terminada (`Closed`), Cancelada.
- **Início:** sempre a hora marcada. Aceitar um convite não muda o início. A sessão só decorre com pelo menos um convidado aceite; uma aceitação tardia ativa-a até ao mesmo fim.
- **Fim automático:** hora marcada + 24 horas, ou a hora escolhida pelo organizador com a sessão a decorrer (até hora marcada + 48 horas). O `SessionAutoCloseJob` corre a cada 5 minutos e grava o fim previsto, não a hora em que correu.
- **Terminar** (`POST /session/{id}/close`): só o organizador e só a decorrer; repetir não muda nada; uma sessão agendada responde 409 («usa Cancelar sessão»). Fecho manual e automático gravam por um único `UPDATE … WHERE EndDate IS NULL`: o primeiro fica.
- **Cancelar** (`POST /session/{id}/cancel`): só o organizador e só agendadas (204). A sessão fica no histórico como «Cancelada», com os convites (SESS-CANCEL, 6.4); a sessão terminada ou a decorrer responde 409.
- **Partida esquecida** (SESS-ESQ01, 6.4): numa sessão terminada, quem aceitou ainda regista partidas até 48 horas depois do fim (`LateRegistrationUntil`), com data entre uma hora antes do início e o fim; fora dessas datas, 400; depois das 48 horas, 409.
- **Sem confirmações:** chegado o prazo efetivo sem nenhum convidado aceite, o `SessionCleanupJob` (de hora a hora) apaga a sessão. O DeviceTests não corre este job.
- **Jogo previsto** (opcional, `PlannedGameId`): só o organizador o muda, com a sessão agendada ou a decorrer. Não limita os jogos registados e não altera partidas, prazo nem horas.
- **Leitura:** a lista devolve só as sessões do leitor; o detalhe exige pertença (convidados incluídos); as partidas da sessão só aparecem a quem nelas participou.
- **Lista** (`GET /session/mine`): filtrada em SQL pelas sessões do leitor, com o nome real de cada participante (uma conta eliminada mantém o marcador `deleted:`, que a app mostra como «Conta eliminada»). `MatchCount` é o número real, zero incluído, das partidas da sessão em que o leitor participou (as mesmas que o detalhe mostra), contado em SQL sem enviar as partidas.

## 9. Campanhas

- `Campaign.CreatorId` é **quem gere agora**; `CampaignMember.IsCreator` é **quem escreveu a campanha**, para sempre (aparece como «Criador»; quem gere sem ser autor aparece como «Gestor»).

| Operação | Quem |
| --- | --- |
| Remover membros, concluir, abandonar, apagar | Só quem gere. Concluir e abandonar só a partir de «Ativa». |
| Convidar, editar nome e notas | Membros aceites (convidados têm de ser amigos de quem convida, sem bloqueios) |
| Retirar uma partida da campanha | Quem a jogou ou quem gere |
| Sair | Membros, exceto quem gere |
| Remover quem gere ou o autor | Ninguém |

- **Diário nos encontros:** pertencer à campanha não dá acesso ao diário de uma partida em que não se jogou (`canReadJournal`). Associar uma partida exige ter jogado.
- **Encontros:** hoje são dois pedidos (criar a partida e depois ligá-la à campanha); se o segundo falhar, a partida fica sem campanha (C05). A unificação com o registo (P2) resolve isto.
- A lista de campanhas não carrega as partidas: `MatchCount` vem a zero (C-LIST01).

## 10. Estatísticas

- Todas as rotas usam o utilizador do token, nunca um ID arbitrário. As respostas nunca incluem nomes ou IDs de amigos (exceto a lista de Companhia), emails, preços, notas, etiquetas, locais ou fotografias.
- **Origem** (`origin`, FILT-MATCH01): `session` (partida numa sessão), `campaign` (partida numa campanha), `free` (fora de sessões e campanhas); sem valor = todas. Aplica-se em SQL a todas as rotas (Resumo, Partidas, Companhia, Explorar, Ano). Uma partida de campanha jogada numa sessão conta nas duas. Outro valor responde 400.
- **Período:** datas locais `start` e `endExclusive` com `timeZone` (IANA); a data final escolhida na app está incluída. Semana de segunda a domingo. Máximo 3660 dias. Limites locais ambíguos ou inexistentes respondem 400.
- **Resultados:** contam o `outcome` guardado quando o resultado é explícito. Taxa de vitória = vitórias ÷ (vitórias + derrotas + empates); sem resultados conhecidos, a taxa não existe (nunca 0 %). «Não definido» e registos antigos ficam fora da taxa, contados à parte. Vitória partilhada vale uma vitória a cada vencedor; vitória da equipa conta uma vez por pessoa.
- **Duração:** soma só as conhecidas e devolve a cobertura (com e sem duração); nenhuma conhecida = indisponível; zero explícito é zero.
- **Avaliação:** só as entradas de diário da própria pessoa; zero e meios pontos contam; ausência não conta.
- **Jogos:** agrupados por ID, nunca por nome. Mínimo e máximo pessoais são valores registados, não «melhor pontuação» (falta o sentido da pontuação por jogo).
- **Companhia:** uma partida por par. As vitórias de cada um incluem as partilhadas. Contextos: «Só vocês» = exatamente dois participantes registados; «Em grupo» = três ou mais; «Todas» = ambos. Cooperativo exige resultado explícito coerente e aparece separado. A lista inclui apenas amigos com pelo menos uma partida em conjunto nos filtros. Remover a amizade revoga a comparação sem apagar partidas.
- **Coleção:** entradas atuais adicionadas no período (`AddedAt` não é data de compra), preços individuais conhecidos (zero incluído), sem somar despesas nem inventar moeda. «Sem partidas no teu histórico» não significa nunca jogado.
- **O teu ano:** mais jogados, mais vitórias e maior taxa são destaques distintos; a maior taxa exige pelo menos 5 resultados conhecidos. Empates na liderança aparecem juntos. Primeiros jogos consideram todo o histórico anterior («segundo o histórico registado»). A companhia aparece só como contagem; a imagem partilhada nunca tem nomes, avatares nem IDs de amigos, e não há opção para os revelar.

## 11. Duração da comunidade

- Cada pessoa decide se contribui (`ContributesDurationStats`, desligado por omissão), só pela própria conta.
- Uma partida conta para a comunidade apenas se **todos** os participantes contribuem. Válidas: minutos > 0 e método diferente de «Não sei».
- Cada grupo apresentado (solo, multijogador, 2, 3, 4, 5+ jogadores) exige pelo menos 5 partidas, de pelo menos 3 pessoas que as registaram, nenhuma com mais de metade. Abaixo disso não há números. Se só um grupo ficasse escondido com o total visível, esconde-se também o mais pequeno dos visíveis.
- Indicadores: média, contagens por método, mediana, Q1–Q3 e partidas muito afastadas (só com 5 ou mais valores). Na comunidade, tudo arredondado a 5 minutos e nunca valores individuais; na média pessoal, valores exatos.
- Sem cache: correções, eliminações e preferências contam na leitura seguinte.

## 12. Rankings de jogadores

As rotas `/friend-rankings` (`MeepleBoardApi/Rankings`) servem a API normal e o DeviceTests com o mesmo código, registado por `AddFriendRankings` e `FriendRankingEndpoints.Map`: invalidação das declarações em cada escrita de partida, 409 nos conflitos de revisão e limite das leituras do Mundial.

- **Visibilidade** (global, para todos os jogos): Desligado (por omissão), Só eu, Amigos, Público. Público só é aceite com `consentVersion: "public-v1"` e regista a data e a versão do consentimento. Nenhuma preferência existente muda sozinha.
- **Medidas:** «Mais partidas» (todos os modos, participação declarada) e «Mais vitórias» (só competitivo, vitória explícita, declaração atual e sem contestação aberta). Mostram partidas competitivas e resultados elegíveis em separado. Não medem habilidade.
- **Períodos:** 30 dias, este ano, sempre; pela data da partida. Amigos usa o fuso da pessoa; Mundial usa UTC para todos.
- **Comparação:** Amigos = a própria pessoa e amigos com visibilidade Amigos ou Público, posição pessoal. Mundial = pessoas com Público; a posição (`RANK`, empates 1, 2, 2, 4) é calculada antes de esconder bloqueios, por isso podem aparecer saltos. Quem não é Público consulta o Mundial sem posição.
- **Declarações:** «Confirmar que joguei» e «Confirmar o meu resultado» são escolhas separadas, feitas por cada pessoa para si, nunca inferidas. Lotes até 50 partidas, atómicos (409 sem gravação parcial).
- **Alterações:** mudar resultado, modo ou jogadores invalida as declarações de resultado; mudar jogo ou data invalida também a participação. Pontos, notas, fotografias, avaliações e duração não invalidam.
- **Contestação:** só participantes da mesma partida. Retira os resultados dessa partida das vitórias até correção e resolução (ou retirada) explícita de cada contestante. Sem prazos, reafirmação nem arbitragem.
- **Mundial:** continuação por cursor cifrado (10 minutos, invalidado ao reiniciar ou se os dados mudarem, com 409); 120 leituras por minuto por pessoa. Com várias instâncias da API, a chave do cursor e o limite são por instância.

## 13. Eliminação de conta

A conta é **anonimizada** numa única transação (`UserRepository.AnonymizeAsync`).

- **Apagado:** nome, email, telefone, palavra-passe, 2FA, tokens, acessos externos, token de push, fotografia de perfil, `LastActiveAt`; coleção e etiquetas pessoais, amizades e pedidos; convites não aceites; diário (avaliações, notas, etiquetas, fotografias, publicações); bloqueios feitos e recebidos.
- **Fica:** uma linha técnica com o marcador `deleted:xxxxxxxx` (a app mostra «Conta eliminada»); o lugar e os resultados nas partidas, sessões aceites e campanhas; os dados estruturados das partidas partilhadas.
- **Partidas partilhadas criadas pela pessoa:** perdem local, resumo, etiquetas e título de encontro; os outros continuam a gerir os seus dados; os dados comuns ficam só de leitura. Partidas sem outro participante ativo são apagadas.
- **Sessões que organiza:** as agendadas ficam canceladas (push aos convidados, sem bloquear em caso de falha); a que decorre termina; todas ficam com nome neutro e sem local.
- **Campanhas que criou:** sem outros membros, são apagadas. Com outros membros, passam ao sucessor escolhido ou, sem escolha, ao membro aceite há mais tempo; o nome fica neutro e as notas ficam.
- **Denúncias feitas pela pessoa:** o texto das resolvidas é apagado logo; o das abertas, quando forem resolvidas ou no máximo 90 dias depois (`UserCleanupJob`).
- **Médias** recalculadas na mesma transação. Fotografias apagadas no Cloudinary depois da transação (três tentativas e depois `PhotoDeletionJob`).
- **Vias:** na app (`DELETE /users/me`, com palavra-passe e sucessores das campanhas) e pelo apoio (`POST /admin/account-deletion/requests` → ligação de uso único de 24 horas para o email da conta → confirmação por POST → email de conclusão). Abrir a ligação nunca elimina sozinho.
- Pedidos simultâneos resultam numa única eliminação. Tokens anteriores deixam de funcionar.
- O início de sessão e o `UserCleanupJob` não registam emails.
