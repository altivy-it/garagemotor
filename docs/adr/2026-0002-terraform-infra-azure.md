# ADR 2026-0002: Terraform como ferramenta de operação da infraestrutura Azure

**Status:** accepted

**Data:** 2026-12-11
**Responsáveis:** Altivy
**Origem:** IA assistida (Claude Code), a partir da regra do owner de 2026-12-11
**Revisor humano:** CEO da Altivy e owner do GarageMotor
**Relacionado:** [T067](../../specs/001-garagem-pessoal/tasks.md), [toolchain Android](../android-toolchain.md), [operação](../operations.md#infraestrutura-azure) e a ADR 2026-0002 do Não Atenda (`docs/adr/2026-0002-iac-terraform-ansible.md` em `altivy-it/naoatenda`)

**Aceite:** decisão humana do owner em 2026-12-11, nesta conversa: "ADR aceita, Terraform é aceito sem problema". O aceite cobre a decisão de ferramenta; não autoriza `plan` ou `apply` contra recursos reais, que continuam exigindo pedido explícito.

## Contexto

O owner decidiu em 2026-12-11:

- a infraestrutura Azure exclusiva do GarageMotor é criada com Terraform versionado neste repositório;
- a infraestrutura compartilhada entre produtos da Altivy fica no repositório `architecture-knowledge-base`;
- dados confidenciais ficam em `~/.microsoft/usersecrets/<pasta>/`, documentados no projeto sem os valores.

O primeiro uso será a T067: o Azure Key Vault de release Android, a identidade federada do GitHub Actions e o RBAC do job de assinatura (decisão do owner pelo Key Vault, 2026-12-11).

A constituição exige licença permissiva verificada para dependências e ferramentas. O Terraform 1.6 em diante usa a BUSL-1.1, que não é permissiva. Os providers `hashicorp/azurerm` e `hashicorp/azuread` usam a MPL-2.0, um copyleft fraco. A exceção constitucional existente cobre só as ferramentas Android.

## Forças de decisão

- plano revisável, estado e repetição idempotente;
- privilégio mínimo e auditoria dos recursos que guardam a chave de upload;
- coerência com o Não Atenda, que já opera assim, com ADR aceita;
- política de licenças e reversibilidade.

## Opções consideradas

### Terraform (BUSL-1.1) com os providers da HashiCorp (MPL-2.0)

É o mesmo padrão do Não Atenda, com plano revisável, estado e módulos conhecidos. Exige exceção à política de licenças, limitada a ferramenta de operação.

### OpenTofu (MPL-2.0)

É compatível com os mesmos módulos e providers, mas também é copyleft fraco e exigiria a mesma exceção. Fica como saída se a BUSL deixar de servir.

### Scripts `az` ou Bicep (MIT)

Têm licença permissiva. Os scripts não têm estado, plano nem idempotência verificável. O Bicep exige uma extensão à parte para o Entra ID e diverge do padrão já adotado na Altivy.

## Decisão

Aceita pelo owner em 2026-12-11:

1. Terraform, `hashicorp/azurerm` e `hashicorp/azuread` são aceitos **só como ferramentas de operação**:
   - rodam num runner em container Podman rootless;
   - a versão é fixada com SHA-256 conferido, e os providers são travados pelo `.terraform.lock.hcl`;
   - não entram no app, nas imagens de serviço nem no pacote self-hosted;
   - a imagem do runner não é publicada.
2. O uso é interno: provisiona só a infraestrutura da própria Altivy, sem oferecer Terraform como serviço a terceiros, que é o uso restrito pela BUSL.
3. Recursos exclusivos do GarageMotor ficam em `deploy/azure/`. Recursos compartilhados ficam no `architecture-knowledge-base`.
4. Estado remoto, `backend.hcl` e `*.tfvars` ficam fora do repositório, em `~/.microsoft/usersecrets/GarageMotor/azure/`, documentados em `docs/operations.md`.
5. `plan` e `apply` contra recursos reais exigem pedido explícito do owner, e nada roda contra QAS a partir da máquina `tux-lab`.
6. A exceção vale só para essas ferramentas. Outra ferramenta não permissiva exige nova ADR.

## Consequências

### Positivas

- infraestrutura replicável, com plano revisável e mudança rastreável em PR;
- mesmo modelo operacional do Não Atenda.

### Negativas e trade-offs

- exceção explícita à política de licenças, limitada a ferramenta de operação;
- risco de mudança dos termos da BUSL; a saída prevista é o OpenTofu, trocado só no runner e nos lock files;
- o estado remoto e a identidade de quem roda o `apply` precisam de proteção própria.
