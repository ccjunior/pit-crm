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

## Limites e próximos gates

- A suíte integrada cobre endpoints HTTP de timeline, grants e idempotência, retenção e migration/reconciliação nos casos descritos acima. O aceite AC-T05 ainda depende da revisão técnica do Tech Lead, da integração na `main` autorizada pelo Carlos e da validação conjunta da interface.
- A configuração externa `AuditAggregation:HmacKey` continua necessária para exercitar o worker de agregados; nenhum segredo foi lido nem exposto neste trabalho.
- Nenhum merge, deploy ou alteração do Trello foi feito. A inspeção manual autenticada em viewport de 375 px permanece pendente no Frontend.
