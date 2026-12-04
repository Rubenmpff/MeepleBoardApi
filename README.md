# MeepleBoard API

API do MeepleBoard, a app para registar partidas de jogos de tabuleiro, gerir a coleção, combinar sessões com amigos e consultar estatísticas. A app está no repositório `MeepleBoardApp`; os dois trabalham em conjunto e devem ficar lado a lado na mesma pasta.

ASP.NET Core 9, EF Core 9 e SQL Server. Identity com JWT, Hangfire, Brevo, Cloudinary e a XML API do BoardGameGeek.

## Começar

Requisitos: .NET SDK 9 (testado com 9.0.318), Node 22.14.0 com npm 10.9.2 (verificadores) e, no Mac, Docker Desktop.

Para desenvolver e testar usa-se o ambiente isolado **DeviceTests**, com dados fictícios:

```sh
dotnet restore tools/DeviceTestApi/DeviceTestApi.csproj
./scripts/start-device-test-sql.sh            # Mac: SQL de testes em Docker
./scripts/start-device-test-api.sh            # API de testes na porta 5099
```

No Windows: `scripts/start-device-test-api.ps1` (LocalDB). A sequência completa, com a app e o iPhone, está em `MeepleBoardApp/docs/ambientes.md`.

## Testes

```sh
dotnet run --project tests/Authorization.Tests --no-launch-profile   # um projeto de testes
./scripts/start-device-test-api.sh --audit-only                      # modelo e migrações, sem SQL
./scripts/verify-device-tests.sh                                     # verificadores com SQL real (API ativa)
```

## Documentação

| Documento | Conteúdo |
| --- | --- |
| [docs/regras-de-negocio.md](docs/regras-de-negocio.md) | Regras aplicadas pelo servidor, por área |
| [docs/arquitetura.md](docs/arquitetura.md) | Projetos, convenções, jobs, integrações, dívida técnica e testes |
| [docs/devicetests.md](docs/devicetests.md) | Ambiente de testes: proteções, contas, verificadores e ferramentas |
| [docs/publicacao.md](docs/publicacao.md) | Migrações, sequência de publicação no QA, produção e cópia da base real |

O plano de trabalho, o inventário de pendências e as decisões estão no repositório da app (`MeepleBoardApp/docs/`).

## Regras do repositório

- Nenhuma credencial ou segredo no Git. As credenciais de teste ficam em `.device-tests/`, que é ignorado.
- Nada de maquetas, capturas ou ficheiros temporários no repositório.
- Commits sem atribuição automática a ferramentas de IA.
- Segurança, funcionalidades, design e atualizações de dependências em ramos e commits separados.
