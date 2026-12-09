# Verificação da integração AC-T05 sobre a `main`

**Data:** 09/12/2026
**Branch local:** `integration/ac-t05-main`
**Base:** `origin/main` (`cac89e0`) + `origin/feat/ac-t05-history-events` (`ca72e6e`)
**PR:** [#10, draft para revisão técnica](https://github.com/ccjunior/pit-crm/pull/10)

## Composição

- PR #5 (AC-T03 backend) e PR #6 (AC-T03 frontend) estão mescladas na `main`; PR #8 (AC-T05 frontend) também está mesclada na `main`.
- PR #7 foi mesclada em `feat/ac-t03-backend`; PR #9 foi mesclada em `feat/ac-t05-history-events`. O branch acumulado `origin/feat/ac-t05-history-events` inclui os eventos, grants, retenção e agregados necessários à integração AC-T05.
- A árvore de merge local sobre `origin/main` foi limpa, sem conflitos.
- Foi restaurado no `PitCrmDbContext` o índice composto de organização e responsável, já presente na migration e no snapshot. A ausência causava `PendingModelChangesWarning` em inicialização; era uma inconsistência existente em `origin/main`, não introduzida pela AC-T05.
- Os testes existentes de transição de status foram alinhados ao contrato AC-T05, enviando `Idempotency-Key` UUIDv7.

## Verificações executadas

- Nesta retomada, `dotnet test backend/PitCrm.sln --configuration Release --no-restore`: **42/42 aprovados** em PostgreSQL 18.4 descartável. `PITCRM_TEST_CONNECTION` apontou apenas para a porta `127.0.0.1:55435`; o container não tinha mounts e usou tmpfs de 1 GiB em `/var/lib/postgresql`. Os testes criaram e removeram seus próprios schemas isolados. O teste de migration cobriu migração de atividades legadas válidas, quarentena de uma atividade com ator ausente e rollback ao encontrar DDL conflitante.
- A limpeza foi confirmada: container removido, conexão temporária retirada do processo e porta 55435 sem listener. Nenhuma migration foi aplicada ao banco persistente ou schema público.
- `dotnet ef migrations has-pending-model-changes --project backend/src/PitCrm.Infrastructure/PitCrm.Infrastructure.csproj --startup-project backend/src/PitCrm.Api/PitCrm.Api.csproj --configuration Release --no-build`: **nenhuma mudança pendente** no modelo EF.
- `dotnet ef migrations script --idempotent` gerou SQL temporário de **104.882 bytes** e continha `ProposalHistoryMigrationReconciliations`; o arquivo foi removido após a conferência. A ferramenta avisou que o CLI EF 10.0.13 está atrás do runtime 10.0.14.
- Testes Angular: **68/68 aprovados**, e `npm run build` com bundle inicial de **415,51 kB** são resultados anteriores registrados pelo Tech Lead; não foram reexecutados nesta retomada.
- `git diff --cached --check` e `git diff --check`: sem erros de whitespace.
- Após a revisão do Tech Lead, `dotnet build backend/PitCrm.sln --configuration Release --no-restore` passou com **0 avisos e 0 erros**. `dotnet test backend/tests/PitCrm.Api.Tests/PitCrm.Api.Tests.csproj --configuration Release --no-restore --filter 'FullyQualifiedName~ProposalRetentionIntegrationTests|FullyQualifiedName~CommercialTrackingMigrationTests|FullyQualifiedName~ProposalHistoryMigrationReconciliationTests'`: **8/8 aprovados** em PostgreSQL 18.4 descartável. Os novos testes verificam gravação bloqueada para ciclos terminais Archived/Discarded, gravação liberada após reabertura, e timelines antes/no/depois do cutoff usando o relógio do PostgreSQL.
- A instância descartável do Frontend usa o container `pitcrm-pr10-ac-t03-pg`, tmpfs de 1 GiB em `/var/lib/postgresql`, nenhum mount, banco separado `pitcrm_ac03_frontend` e porta `127.0.0.1:55436`. API Development está em `http://127.0.0.1:5006`, com listener confirmado apenas em loopback e `/api/health` retornando `ok`. Login foi validado e há três propostas sintéticas com prazos e próxima ação; `GET /api/proposals` e `/api/proposals/my-actions` retornaram três registros cada. Credenciais ficam somente em arquivo temporário com ACL do usuário local; não registrar seus valores no repositório ou canal. Limpar API, container e diretório temporário após o aceite do Frontend.

## Limites e próximos gates

- A suíte integrada cobre endpoints HTTP de timeline, grants e idempotência, retenção, reconciliação de migration e agora bloqueio de eventos em ciclo terminal/reabertura e cutoff de leitura com relógio do PostgreSQL. A revisão do Tech Lead apontou esses dois itens e ambos foram corrigidos nesta atualização; aceite final ainda depende da validação integrada da interface e da decisão de merge do Carlos.
- A configuração externa `AuditAggregation:HmacKey` continua necessária para exercitar o worker de agregados; nenhum segredo foi lido nem exposto neste trabalho.
- Nenhum merge, deploy ou alteração do Trello foi feito. A inspeção manual autenticada em viewport de 375 px permanece pendente no Frontend; o ambiente isolado local está disponível enquanto essa tarefa estiver em andamento.
