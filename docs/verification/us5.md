# Verificação da US5 — Comprovantes

**Tarefa**: T058 ([tasks](../../specs/001-garagem-pessoal/tasks.md))
**Data**: 2026-12-09
**Origem**: IA assistida; revisão humana pendente.
**Base**: T052–T057 (commits `bdd9f4b`, `759158d`, `4bce72c`, `cb5846a`, `a3be647` e `ed909f3`) mais esta verificação.

Este registro está sanitizado. Ele não contém e-mails, nomes de contas reais, senhas, tokens de sessão, endereços de rede, caminhos de armazenamento reais nem o conteúdo do arquivo de ambiente. As contas foram criadas pelos próprios testes com domínios `example.test` e `example.invalid`. Os arquivos enviados são fictícios e gerados (ver `frontend/tests/fixtures/attachments/README.md`); nenhum documento pessoal foi usado. Os screenshots não foram versionados.

## Ambiente

- Podman rootless, imagens fixadas por digest em `deploy/images.lock.json`.
- PostgreSQL 18 e gateway nginx HTTPS da plataforma compartilhada, localizados por labels; nenhuma outra aplicação foi alterada. A única mudança no gateway foi `client_max_body_size 11m` dentro da rota `/garagemotor/api/v1/` do próprio GarageMotor, aplicada à cópia em `conf.d` da plataforma após `nginx -t` e `nginx -s reload`.
- Migrations aplicadas com `tools/scripts/initialize-local-garagemotor.ps1 -ApplyMigrations` (7 migrations, incluindo `006_documents.sql`).
- Volume real `garagemotor-api-files` montado em `/var/lib/garagemotor/files` no container da API (UID 1654): diretórios 0700, arquivos 0600, staging vazio ao fim das suítes.
- API e web pelo gateway em `https://localhost:7443/garagemotor/`, com TLS validado contra a CA local, sem bypass; a API usa a role runtime.

## Perfis de `tools/scripts/validate-feature.ps1`

| Perfil | Resultado |
|---|---|
| `quality` | passed |
| `unit` | passed |
| `integration` | passed (stack iniciada e parada pelo próprio perfil) |
| `web-e2e` | passed na segunda execução (stack iniciada e parada pelo próprio perfil) |

A primeira execução de `web-e2e` falhou em 10 testes de US2, US3, US8 e US4 que verificavam "nenhum botão" nas linhas de despesas derivadas, de leitor e de manutenção: agora toda linha tem "Comprovantes", também para leitor. A intenção desses testes era "sem ações de edição"; as seis asserções passaram a desconsiderar só o botão "Comprovantes" e o perfil passou em seguida.

Com saída detalhada, contra o código final:

| Suíte | Resultado |
|---|---|
| Unitários .NET | 142/142 (21 novos: nome original, tipo declarado e extensão, assinatura e marcador final, chave de armazenamento sob a raiz) |
| Integração .NET (PostgreSQL real, HTTP pelo gateway e volume real) | 110/110 (6 HTTP e 8 de falha, concorrência, reconciliação, integridade, banco e migration) |
| E2E web compartilhado (Playwright/Firefox pelo gateway, contas reais) | 59/59 (4 de comprovantes, desktop e mobile) |
| Suíte isolada (design system e contrato) | 60 passaram e 29 foram pulados (exigem a stack compartilhada) |

## Critérios

| Critério | Evidência executada |
|---|---|
| Três tipos, até 10 MiB, nome e integridade preservados (FR-018, cenário 1) | PDF, JPEG e PNG enviados pela API e pela web e baixados byte a byte; `sha256` e `sizeBytes` conferem; arquivo de exatamente 10 MiB passa pelo gateway e pela API e volta idêntico; 10 MiB + 1 byte é 413 (API) e recusado antes do envio na web. |
| Cinco por pai sob concorrência | 8 envios HTTP concorrentes para a mesma manutenção: 5 × 201 e 3 × 422 `attachment-limit`; 9 envios concorrentes pela store: 5 aceitos, 5 arquivos no disco e staging vazio. Na web, o campo some no quinto e volta após remover um. |
| Tipo, conteúdo e caminho (FR-019) | Tipo/extensão fora da lista (`.exe`, `.html`, extensão divergente) é 415; PNG disfarçado de PDF, HTML, PDF sem `%%EOF`, JPEG sem EOI e arquivo vazio são 422 `attachment-content`; multipart sem parte, com parte repetida, segundo arquivo ou campo `storageKey` é 400. Nomes `../../../etc/passwd.pdf`, `..\\..\\Windows\\win.pdf` e caminho absoluto viram só o último segmento e o arquivo continua recuperável pelo id; o caminho físico deriva só de UUID e chave aleatória e é conferido sob a raiz. `storageKey` não aparece em resposta. |
| Download protegido (FR-019, FR-020) | `application/octet-stream`, `Content-Disposition: attachment` com o nome original, `nosniff`, `no-store` e CSP `sandbox`; a web baixa como Blob local, sem URL pública. Membership conferida a cada download: leitor revogado deixa de baixar o mesmo id (404). Arquivo corrompido no disco (1 byte alterado) ou ausente não é servido (409). |
| Isolamento entre garagens (FR-004, SC-003) | Pai de outra garagem é 422 sem recibo; download, listagem e remoção cruzadas são 404, pelo caminho de qualquer das garagens; outra conta recebe 404 mesmo com o id. |
| Papéis | Reader lista e baixa e recebe 403 no envio e na remoção; na web não vê "Adicionar comprovante" nem "Remover". Despesa anulada aceita consulta, não envio. |
| Repetição e falha parcial (FR-013, SC-004, cenário 3) | Mesma chave e mesmo arquivo devolvem o mesmo recurso (3 replays concorrentes); outro arquivo ou outro nome na mesma chave é 409; após revogação, 404 sem nada criado. Na web, resposta perdida depois de o servidor gravar mostra "Envio não concluído"; "Tentar novamente" reenviou com a mesma chave e resultou em um único comprovante. Envio retido mostra "Enviando…" sem "Baixar" nem aviso de sucesso. |
| Falha entre disco e banco | Falha antes de mover o arquivo e falha depois dele no lugar final, antes do commit: nenhuma linha, nenhum recibo, staging vazio e o arquivo movido removido após confirmar no banco que não é referenciado. Com a limpeza também falhando (equivalente a queda do processo), o órfão fica e a reconciliação o remove depois de 24 horas, mantendo o arquivo do novo envio. A mesma chave pode ser repetida depois da falha. |
| Remoção | Sem If-Match 400, versão divergente 409, depois 202: some da lista, download 404, vaga liberada e linha `deleting` mantida (runtime sem DELETE). |
| Reconciliação sem perda (T056) | Uma passada: staging antigo removido e recente mantido; órfão antigo removido e recente mantido; `deleting` coletado; `pending` antigo íntegro vira `ready` e baixa igual; `pending` sem arquivo vira `deleting`; `pending` recente intocado; arquivo `ready` antigo nunca removido. Segunda passada sem mudanças (idempotente). `ready` sem arquivo é só contado. O log registra apenas contagens. |
| Vínculo financeiro particionado | Corrigir a data da despesa para outro mês leva `parentDate` junto (ON UPDATE CASCADE) e o arquivo continua íntegro; a virada de partição continua verde com a FK nova. |
| Banco | CHECKs de forma do pai, tipo, tamanho, hash e chave; FK pendente rejeitada; RLS FORCE; runtime sem DELETE; migration idempotente. |

## Verificação por mutação

Detectadas e revertidas: limite com `>` em vez de `>=` (teste de concorrência da store), download sem conferir SHA-256 (conteúdo corrompido servido), órfão removido sem respeitar 24 horas (reconciliação), PDF aceito sem `%%EOF` (validação unitária) e, na web, falha recuperável descartada em vez de oferecer repetição (E2E de repetição).

## Limites

- As regras de envio, download, remoção e reconciliação registradas em `api.md` (incluindo `listAttachments`, 415/422/413 e a ausência de `pending` na criação) são propostas desta história e dependem de revisão do owner.
- A conferência de tipo e conteúdo é estrutural (assinatura e marcador final); não é antivírus nem garante que o arquivo seja seguro para abrir no dispositivo.
- O `fsync` cobre o arquivo do staging; o rename para o lugar final não sincroniza o diretório. Uma queda de energia nesse intervalo pode deixar linha `ready` sem arquivo, que é servida como 409 e contada pela reconciliação.
- Backup/restauração com comprovantes e o recorte Android são qualificados na US6. As fixtures fictícias para isso estão em `frontend/tests/fixtures/attachments/`.
- Esta verificação não constitui revisão humana de segurança nem aprovação para produção.
