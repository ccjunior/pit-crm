# Dependências e sequência das PRs AC-T03/AC-T05

**Atualizado em:** 2026-12-07  
**Escopo:** PRs #5–#9 do PIT Obras. Todas foram marcadas como prontas para revisão. “Pronta para revisão” apenas remove o estado draft; não significa aprovação de merge nem validação integrada.

## Estado das PRs

| PR | Escopo | Head / base atuais | Dependência principal |
| --- | --- | --- | --- |
| [#5](https://github.com/ccjunior/pit-crm/pull/5) | Backend AC-T03: prazos, próxima ação e filtros | `5e269412` / `main` | Base de contrato e backend para #6 e #7. |
| [#6](https://github.com/ccjunior/pit-crm/pull/6) | Frontend AC-T03 | `87e145c8` / `main` | Validar junto ao backend da #5; inspeção visual mobile ainda pendente. |
| [#7](https://github.com/ccjunior/pit-crm/pull/7) | Backend AC-T05: histórico, auditoria e retenção | `4f77d306` / `feat/ac-t03-backend` (#5) | Depende da base e dos arquivos compartilhados da #5. A reconciliação por organização/solicitação foi ajustada neste head; o PASS do Tech Lead é focal e estático. |
| [#8](https://github.com/ccjunior/pit-crm/pull/8) | Frontend AC-T05: histórico comercial | `88b48ab` / `main` | Consome o contrato de histórico da #7. A combinação final com #6 deve resolver sobreposições em arquivos de UI e receber nova revisão/testes. |
| [#9](https://github.com/ccjunior/pit-crm/pull/9) | Backend AC-T05: agregados privados de auditoria | `2360b957` / `feat/ac-t05-history-events` (#7) | Depende da #7 e da mesma sequência cumulativa de banco. |

Os heads acima foram lidos no GitHub em 2026-12-07. Pareceres focais estão registrados nas PRs; eles cobrem deltas específicos e não equivalem a uma aprovação geral nem aos testes de integração.

## Grafo de dependências

```text
#5 (backend AC-T03)
├── #6 (frontend AC-T03) — validar o contrato integrado e mobile
└── #7 (backend histórico AC-T05)
    ├── #8 (frontend histórico AC-T05) — resolver sobreposição com #6
    └── #9 (agregados AC-T05)
```

A ordem segura de integração, após cumprir os gates abaixo, é: estabilizar e validar #5; validar a UI #6 com esse contrato; integrar #7 sobre #5; então reconciliar/validar #8 e #9 sobre a base que contém #7. A #6 e a #8 alteram arquivos de UI coincidentes; não as combinar por merge automático sem revisar os conflitos e executar os testes da composição resultante.

## Gates ainda pendentes

1. **Banco e migrations:** selecionar e validar um PostgreSQL realmente descartável, separado de bancos de desenvolvimento/produção. Executar a cadeia cumulativa de migrations e testes integrados somente nesse alvo, depois de revisão da configuração e autorização explícita de Carlos.
2. **AC-T03 (#5/#6):** validar endpoints, filtros, paginação, concorrência e migration em conjunto; inspecionar Lista/Kanban e detalhe em viewport mobile. A entrega de lembretes e a expiração automática seguem as dependências de AC-T07/08 e AC-14 registradas no card.
3. **AC-T05 (#7):** o teste focal local reportado para a reconciliação passou 1/1 e verifica trechos do SQL gerado. Não executa nem faz parse do SQL no PostgreSQL; sintaxe, comportamento transacional e reconciliação real permanecem sem validação integrada.
4. **AC-T05 (#9):** comprovar em PostgreSQL o mínimo de 10 solicitações distintas por organização/mês/categoria e a supressão complementar. Validar também selagem, chegada tardia, deduplicação, locks e isolamento. O worker depende de chave HMAC em Base64 com pelo menos 32 bytes, fornecida por secret store/mecanismo seguro; nunca registrar o valor no Git ou em comentários.
5. **AC-T05 (#8):** validar a timeline com o contrato da #7, incluindo paginação/retry e estados 403/404, e resolver os conflitos com #6 antes dos testes combinados.

## Limites de status

- As PRs estão abertas e prontas para revisão; nenhuma foi mesclada.
- PASS focal significa somente que o delta especificado passou na revisão estática.
- Testes locais reportados não substituem o teste integrado. Nenhuma migration foi aplicada nesta atualização.
- Merge depende de decisão explícita de Carlos. Deploy e infraestrutura permanecem fora do escopo.
