# Operação do GarageMotor

**Data**: 2026-12-09. **Origem**: IA assistida. **Revisor humano**: CEO da Altivy e owner do GarageMotor (pendente).

Este guia descreve somente o que foi implementado e executado no recorte web/self-hosted. A instalação passo a passo e o ambiente compartilhado estão em [install.md](install.md); as evidências estão em [verification/final.md](verification/final.md). O que não foi exercitado está marcado como tal.

## Comandos implementados

| Comando | Pré-requisitos | Impacto | Estado |
|---|---|---|---|
| `tools/scripts/start-local.ps1` / `stop-local.ps1` | Linux, Podman rootless, arquivo externo de ambiente e plataforma compartilhada (`identity-global`/`identity-client`) | Sobe ou para só a API e a web do GarageMotor; o stop não remove volumes | executado |
| `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` | Plataforma compartilhada ativa | Aplica as migrations expand-only (001–010) só no banco do GarageMotor | executado |
| `tools/scripts/validate-feature.ps1 -Profile <perfil>` | Igual ao start; `restore` e `smoke` não usam a plataforma | Perfis `quality`, `unit`, `integration`, `web-e2e`, `restore`, `smoke` e `load`; `android` bloqueado | executado |
| `tools/scripts/backup.ps1 [-PruneOnly]` | Stack ativa e destino fora do repositório | Pausa as escritas (503 com Retry-After), gera o snapshot e o registra no catálogo; o prune remove vencidas e reprocessa cópias com garagem excluída | ensaio recusado no banco compartilhado (`attachment-integrity`); ciclo completo no perfil `restore` |
| `tools/scripts/restore.ps1 -BackupPath ... [-DeletionStatePath ...] [-DiscardAfterValidation \| -Promote]` | Cópia verificada e estado de exclusões atual | Restaura num banco `garagemotor_restore_*` e num volume novos; a origem fica intacta | validação executada; **`-Promote` não exercitado** |
| `tools/scripts/package-local.ps1` | Podman rootless | Gera imagens OCI, fonte, avisos, contrato e `SHA256SUMS` em `dist/package`, sem publicar | executado |
| `tools/scripts/test-images.ps1` | Podman rootless e o commit anterior disponível localmente | Instalação própria descartável com upgrade e rollback | executado |

## Papéis e campos

- **owner**: tudo; único papel com exportação, exclusão da garagem, transferência e busca na auditoria.
- **editor**: cria e corrige registros; não gerencia membros nem dados da garagem.
- **reader**: só consulta e baixa comprovantes.
- Quem está fora da garagem recebe 404 em qualquer recurso dela.
- Sessão web de 12 horas. Convite válido por 72 horas. Lote de dez códigos offline válido por 12 meses. Bloqueio após 5 falhas numa janela de 15 minutos.
- Comprovantes: até 5 por registro e 10 MiB cada (PDF, JPG ou PNG verificados).

## Busca

- **Campos pesquisados**: nome da garagem; apelido, marca e modelo do veículo; descrições de despesas e de manutenção; posto do abastecimento; títulos de plano e de compromisso.
- **Nunca pesquisados**: placa, Renavam, chassi, valores e comprovantes.
- **Sintaxe**: termos em português, sem diferenciar acento nem maiúsculas. Aspas para frases, `OR` para alternativas e `-` para excluir. Até 200 caracteres, com paginação por cursor.
- **Auditoria** (só para owner): ação, ator pseudonimizado, alvo e nomes dos campos alterados, dos últimos 90 dias.

## Capacidade, versões e retenção

- **Medido (SC-005)**: 10 usuários e 10.000 despesas, com P95 abaixo de 25 ms por operação, num host de 8 vCPU, 15 GiB e disco virtual. Não é a matriz 4 vCPU/8 GiB/SSD nem vale para outras instalações.
- **Versões**: .NET 10.0.14, PostgreSQL 18, nginx 1.30.6, Angular 22 e Playwright 1.65, com imagens fixadas por digest em `deploy/images.lock.json`. API major 1; o cliente confere `/api/v1/instance`.
- **Partições mensais**: 12 meses anteriores, 3 futuros e default, mantidas diariamente.
- **Retenção**:
  - auditoria: 90 dias;
  - exportações: 24 horas;
  - cópias de backup: 30 dias por padrão (`-RetentionDays`), antecipados pelo prazo de exclusão;
  - exclusão de garagem: até 30 dias após o pedido, inclusive nas cópias gerenciadas;
  - finanças: nunca apagadas por idade.
- **Upgrade**: aplicar as migrations novas com a versão anterior no ar e depois trocar a imagem. Rollback: voltar a imagem anterior sem desfazer migrations. Na instalação própria, recarregar a borda TLS após trocar a API.

## Sinais, mitigação, recuperação e escalonamento

| Sinal | Mitigação | Recuperação |
|---|---|---|
| 5xx ou `traceId` em problem+json | Correlacionar pelo `traceId` nos logs da API, sem copiar logs integrais | Corrigir a causa; o replay idempotente pela mesma chave é seguro |
| 503 `maintenance` persistente | Conferir se um backup terminou; a ferramenta sempre libera a pausa | Rodar `backup.ps1` de novo ou liberar a pausa pela ferramenta; nunca editar tabelas operacionais à mão |
| Falha da manutenção de partições (eventos 1301/1302 e SQLSTATE) | A linha cai na default sem perda; a próxima execução diária repete | Investigar o SQLSTATE e reexecutar; a operação é idempotente |
| 409 de integridade em comprovante ou exportação | O arquivo não é servido | Restaurar o volume a partir de uma cópia verificada; arquivo órfão é coletado após 24 h |
| Backup recusado (`attachment-integrity`, `snapshot-*`) | Nada é registrado e a pausa é liberada | Corrigir o volume ou o banco e repetir |
| Restauração recusada (`authority-*`, `catalog-overdue`, `snapshot-*`, `target-not-empty`) | O destino isolado é removido e a origem fica intacta | Capturar o estado de novo, rodar `backup.ps1 -PruneOnly` e usar outro destino vazio |
| P95 alto ou erro em carga | Repetir o perfil `load` e comparar com `load-results/` | Revisar índices e partições antes de escalar recursos |

Escalonamento: administrador self-hosted ou suporte contratado, com dados mínimos (`traceId`, código do problema, horário e versão), sem credenciais, sem o arquivo de ambiente e sem logs integrais.

## Infraestrutura Azure

Regra do owner (2026-12-11):

- recurso exclusivo do GarageMotor é criado por Terraform em `deploy/azure/` deste repositório;
- recurso compartilhado entre produtos da Altivy é criado no repositório `architecture-knowledge-base`.

O Terraform roda só em container fixado, conforme a [ADR 2026-0002](adr/2026-0002-terraform-infra-azure.md), aceita pelo owner em 2026-12-11. Ainda não há recurso Azure criado. O primeiro será o cofre de assinatura Android da T067 ([toolchain Android](android-toolchain.md)).

### Onde ficam os segredos

Nada desta tabela entra no repositório. Os arquivos ficam na máquina de quem opera, fora do Git, e esta tabela lista só caminho e propósito, nunca valores.

| Pasta e arquivo | Conteúdo | Usado por |
|---|---|---|
| `~/.microsoft/usersecrets/GarageMotor/.env` | segredos de desenvolvimento local (banco, identidade, chaves de teste) | scripts de `tools/scripts/` e Compose local |
| `~/.microsoft/usersecrets/GarageMotor/azure/` (a criar na T067) | `backend.hcl` do estado remoto e `*.tfvars` por ambiente | Terraform de `deploy/azure/` |

Ao criar uma pasta ou arquivo novo de segredo, acrescente uma linha a esta tabela no mesmo PR. A chave de upload do app Android nunca fica em arquivo local: fica só no Azure Key Vault, e uma cópia de segurança fica fora do Azure, com o owner.

## Limites

- Android não implementado (perfil `android` bloqueado).
- SMTP não configurado localmente.
- `restore.ps1 -Promote` e a rotação do certificado do Data Protection não foram ensaiados.
- A pausa de escrita assume uma única instância da API.
- A web de produção é servida na raiz; o prefixo `/garagemotor/` segue no perfil de desenvolvimento.
- O runner da auditoria em Chromium (`playwright-nss-runner`) tem pacote travado para amd64 e arm64, mas só foi construído e executado em amd64.
- Revisões humanas de segurança e WCAG pendentes.
