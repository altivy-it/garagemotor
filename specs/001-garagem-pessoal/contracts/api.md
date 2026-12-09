# Regras do Contrato HTTP e Mobile

**Origem**: IA assistida. **Revisor humano**: CEO da Altivy e owner do GarageMotor.
**Estado**: contrato proposto da Fase 1, sem endpoints implementados.
**Contrato de máquina**: [openapi.json](openapi.json). **Tipos e limites**: [modelo de dados](../data-model.md).

**Revisão**: 2026-11-09, alinhada à sessão de esclarecimento; sem endpoints implementados. 2026-12-08: entrega de convite por `issueInviteCode` e SMTP opcional e listagem `listInvites`, por decisão do owner. 2026-12-09: `getFuelRecord`, paginação de `listFuelRecords` e regras de consumo e sequência de odômetro (T037). 2026-12-09: regras de tarifa e recarga elétrica, `efficiencyKmPerKwh` no `Summary` e limite de energia (T043), pendentes de revisão do owner. 2026-12-09: regras de manutenção, planos, compromissos e lembretes (T049), pendentes de revisão do owner.

## Protocolo e respostas

Base `/api/v1`; JSON camelCase, UUID, datas ISO, instantes UTC, dinheiro em centavos BRL e volume em mililitros. Indicadores decimais são strings com ponto, apresentados em pt-BR pelo cliente. API não aceita formato de moeda localizado como número.

`Resource` tem id, version, kind e attributes fechados pelos [schemas públicos](resources.schema.json), com `oneOf` por kind e `additionalProperties: false` nos envelopes e atributos. Nenhum recurso de domínio contém hashes de senha/token/código, códigos de recuperação, storageKey ou credenciais. Campos opcionais de saída definidos como nullable são presentes com null, não objetos arbitrários. Session, OfflineRecoveryBatch e InviteCode são respostas excepcionais, não Resource ou dados exportáveis; seus valores secretos não são logados/cacheados.

Mapeamento obrigatório por operação: garagens/ownership -> GarageResource; members -> MemberResource; invites/acceptInvite -> InviteResource; vehicles -> VehicleResource; expenses -> ExpenseResource; fuel-records -> FuelResource; `charging-sessions` -> ElectricChargeResource; `electricity-tariffs` -> ElectricityTariffResource; maintenance -> MaintenanceResource; plans -> PlanResource; commitments/completion -> CommitmentResource; reminders -> ReminderResource; uploads -> AttachmentResource; exports/status -> ExportResource; `searchGarageRecords` -> Resource tipado por kind; `searchGarageAudit` -> AuditSearchItem fechado e owner-only. Coleções usam o mesmo tipo nos items; download retorna binário. Testes de contrato devem rejeitar kind trocado, campo extra/privado ou tipo incorreto, mesmo que o union aceite outro tipo em operação diferente. A API deve declarar o tipo específico ao publicar sua descrição, sem relaxar os schemas do desenho.

Para membership, `MemberResource.id`, `MemberResource.attributes.userId`, a chave `Member.user_id` e o parâmetro `{id}` em `/garages/{garageId}/members/{id}` representam o mesmo UUID do usuário. Alteração de papel e revogação devem resolver `{id}` para esse `user_id` dentro da garagem autorizada; igualdade de UUIDs isoladamente no schema não comprova esse vínculo funcional.

Coleções usam items/nextCursor e limite padrão 50, máximo 100. Ordenação é determinística por data/id; cursor opaco é validado e não permite navegar para outra garagem. Filtros temporais incluem as duas datas; `from > to` é erro de entrada. GET nunca exige If-Match; PUT substitui o conjunto de campos editáveis da entidade e exige versão.

## Pesquisa textual

`GET /garages/{garageId}/search` (`searchGarageRecords`) pesquisa somente nome da garagem; label/marca/modelo de veículo; descrição de despesa/manutenção; posto de abastecimento; e título de plano/compromisso. Qualquer membro ativo pode consultar, mas resultados e cursor ficam limitados ao `garageId` e à membership revalidada. Retorna coleção paginada de `Resource`, em ordem de relevância e desempate determinístico por tipo/id.

`GET /garages/{garageId}/audit/search` (`searchGarageAudit`) exige owner ativo e consulta somente os 90 dias retidos da própria garagem. Retorna `AuditSearchItem` fechado: id, instante UTC, ação, ator pseudonimizado, alvo e nomes dos campos alterados, sem valores. A resposta não inclui payload, detalhes livres, e-mail, IP, credenciais, tokens ou conteúdo de comprovantes.

Ambas as operações exigem `q` com 1–200 caracteres, aceitam limite padrão 50/máximo 100 e cursor opaco vinculado à consulta/garagem. Busca usa full-text nativo PostgreSQL em português, sem extensão; normaliza caixa/acentos e aceita sintaxe web: termos, frases entre aspas, `OR` e exclusão por `-`. Placa, Renavam, chassi, valores, nomes/bytes de arquivos, secrets e credenciais não são indexados nem pesquisáveis. Uma consulta vazia após normalização retorna erro de entrada.

## Abastecimentos e consumo

`GET/POST /garages/{garageId}/fuel-records` lista (mais recente primeiro, limit/cursor) e cria; `GET/PUT/DELETE /garages/{garageId}/fuel-records/{id}` consulta (`getFuelRecord`), corrige com `If-Match` e anula. O veículo deve estar ativo, na garagem e não ser elétrico (senão 422). Cada abastecimento cria uma única despesa `category=fuel`, `origin=fuel`, `originId` do abastecimento, com o mesmo valor, veículo e data e descrição "Abastecimento" ou "Abastecimento em {posto}"; correção e anulação a acompanham na mesma transação, e ela não é editável pelas rotas de despesas (422).

A sequência por veículo é (data, odômetro) entre registros ativos. Leitura com odômetro maior que o de uma data posterior ou menor que o de uma data anterior exige `historicalReason`; sem ela a resposta é 422 com `type` `urn:garagemotor:problem:odometer-out-of-sequence`, para o cliente pedir a justificativa. Inclusão retroativa coerente não exige justificativa.

Em `getSummary`, intervalo é de um tanque cheio ao seguinte, com volume e custo dos registros depois do primeiro até o último; vale somente com distância positiva, odômetro não decrescente e o mesmo combustível em todos os registros. No período, conta quando as duas pontas estão em [from, to]. `coverage` é `unavailable` sem intervalo válido, `complete` quando todo abastecimento do escopo pertence a um intervalo válido, nenhum é inválido e há um só combustível, e `partial` nos demais casos. `consumptionKmPerLiter` tem duas casas, `costPerKm` são reais por km com quatro, ambos arredondados para longe do zero; com combustíveis distintos entre intervalos válidos, km/l é null. Despesa manual de combustível não gera consumo.

## Manutenção, planos, compromissos e lembretes

`maintenance`, `plans` e `commitments` listam (limit/cursor), criam com `Idempotency-Key` e corrigem com `If-Match`; não há exclusão física: plano pausa ou conclui e compromisso é cancelado. Manutenção com `amountMinor` cria uma única despesa `category=maintenance`, `origin=maintenance`, com a descrição, o veículo e a data da manutenção; na correção, valor novo cria a despesa, valor retirado a anula e valor alterado a corrige; a despesa não é editável pelas rotas de despesas (422). Veículo ativo da garagem, senão 422.

Plano e compromisso exigem `dueOn` ou `dueKm`; `intervalMonths` exige `dueOn` e `intervalKm` exige `dueKm`. Manutenção com `planId` (plano ativo do mesmo veículo, senão 422) conclui o ciclo: cada limite com recorrência avança a partir da conclusão (data + meses, com o fim de mês ajustado; odômetro + km) e os sem recorrência deixam de valer; sem recorrência alguma, o plano fica `completed`. Corrigir a conclusão mais recente recalcula; `planId` não muda na correção.

`POST /garages/{garageId}/commitments/{id}/completion` (`completeCommitment`) exige `Idempotency-Key` e `If-Match`: grava data e odômetro, marca `completed` e, com recorrência, cria um único próximo ciclo a partir da conclusão; repetir a mesma chave devolve o resultado original. Concluir compromisso já concluído ou cancelado dá 409; `state=completed` não é aceito por PUT/POST.

`GET /garages/{garageId}/reminders` (`listReminders`) projeta planos ativos e compromissos ativos ou concluídos, sem push. "Hoje" é a data no fuso da garagem. A última leitura do veículo é o registro ativo mais recente por data (e odômetro) entre abastecimentos, recargas e manutenções, devolvida em `lastReadingOn`/`lastReadingKm`, sem estimativa. `state`: `due` quando `dueOn` ≤ hoje ou a leitura ≥ `dueKm`; `upcoming` dentro de 30 dias ou 500 km; `unknown` para limite só por km sem leitura; `completed` para concluídos; fora da janela o item não aparece. Ordem: vencidos, próximos, desconhecidos e concluídos.

## Recargas elétricas

`GET/POST /garages/{garageId}/charging-sessions` lista e cria sessões; `GET/PUT/DELETE /garages/{garageId}/charging-sessions/{id}` consulta, corrige com `If-Match` e anula a sessão. O veículo deve estar ativo e ter combustível `electric`. Cada criação exige `Idempotency-Key`; gravação/correção/anulação da sessão e despesa vinculada é transacional. Owner/editor escrevem; reader consulta.

Entrada doméstica declara `source=home` e não envia custo: a API usa a tarifa BRL/kWh vigente na data da sessão e salva o snapshot usado. Entrada pública declara `source=public` e exige `amountMinor` positivo informado pelo usuário; quando não houve cobrança, o usuário pode informar o mínimo de 1 centavo (R$ 0,01), nunca zero. `GET/POST /garages/{garageId}/electricity-tariffs` consulta histórico e cria nova vigência com `Idempotency-Key`; apenas owner/editor podem criá-la. Uma tarifa nova nunca altera o custo de sessões anteriores.

Regras fixadas na T040/T043: a tarifa é histórico imutável, uma por `effectiveFrom` (outra chave na mesma data dá 409), listada da vigência mais recente para a mais antiga. Recarga em casa não envia `amountMinor` (400 se enviar): custa Wh × centavos/kWh ÷ 1000, arredondado uma vez para longe do zero, com a tarifa de maior `effectiveFrom` ≤ data, e guarda o snapshot em `tariffRateMinorPerKwh`; sem tarifa vigente responde 422 com `type` `urn:garagemotor:problem:home-tariff-missing`, e custo abaixo de 1 centavo é 422. Corrigir mantendo data e tipo doméstico reaproveita o snapshot; mudar a data resolve a tarifa da nova data. Recarga pública tem snapshot null. Energia de 1 a 1.000.000 Wh; veículo ativo, da garagem e elétrico. A despesa única tem descrição "Recarga em casa", "Recarga pública" ou "Recarga pública em {ponto}" e não é editável pelas rotas de despesas.

`getSummary` ganha `efficiencyKmPerKwh` (string decimal com duas casas ou null, expansão do contrato): km/kWh dos intervalos válidos de recarga. `consumptionKmPerLiter` continua só de combustível líquido; `costPerKm`, `distanceKm`, `coveredExpenseMinor`, `coveredFrom`/`coveredTo` e `coverage` somam os intervalos válidos de abastecimento e de recarga.

Energia é enviada em Wh inteiro e apresentada em kWh. `fullAtEnd` marca bateria cheia no fim da sessão. km/kWh e custo/km só são completos entre dois marcos cheios consecutivos; somar as sessões posteriores ao marco anterior, incluindo as parciais até o marco final. Sem intervalo válido, retornar cobertura parcial/indisponível e não número completo.

Falhas usam application/problem+json: 400 entrada, 401 sessão, 403 papel insuficiente dentro da própria garagem, 404 recurso inexistente ou de outra garagem, 409 versão/idempotência/conflito, 413 limite, 415 tipo, 422 regra de domínio, 429 rate limit e 503 manutenção. Resposta nunca expõe SQL, filesystem, stacktrace ou existência de contas em recuperação. TraceId é correlacionável sem conteúdo sensível.

## Identidade, web e Android

Contas locais, PasswordHasher/Identity e primitivas criptográficas/rate limiting do framework; sem algoritmo próprio. Cadastro/solicitação de recuperação devolvem resposta genérica. Códigos têm pelo menos 128 bits (16 bytes aleatórios codificados em base64url, 22 caracteres), somente hash persistido e comparação de tempo constante. SMTP expira em 15 minutos; lote offline tem dez códigos únicos e expira em 12 meses. Entregar OfflineRecoveryBatch uma única vez após reautenticação, com expiresUtc explícito, Cache-Control: no-store e sem logs de conteúdo.

Renovar invalida o lote anterior; código SMTP novo invalida o SMTP anterior sem destruir códigos offline válidos. Sucesso de recuperação troca senha, consome o código e revoga todas as sessões e demais códigos na mesma transação. Expirado, consumido, revogado ou conta inexistente são recusados genericamente; senha não muda em falha. A resposta 204 confirma alteração válida; 422 recusa genericamente e 429 limita taxa, sem detalhar se a conta existe.

Contar atomicamente até cinco falhas por identidade em janela móvel de 15 minutos, inclusive sob concorrência; não criar bloqueio permanente. Teto operacional por origem: 100 falhas em 15 minutos, conforme decisão técnica documentada no modelo, com identidade/origem protegidas e sem IP/email plaintext nos logs. Não resetar falhas por uma nova solicitação de recuperação. Limites aplicam-se a conta inexistente e códigos SMTP/offline, sem bypass público ou dependência de SaaS.

Web usa cookie `__Host-gm-session`, Secure, HttpOnly, Path=/ e SameSite restritivo; token de sessão não é devolvido ao JavaScript web. `GET /sessions/current` (`getCurrentSession`, 2026-12-08, necessário para restaurar a sessão web após recarregar a página) devolve somente userId e expiresUtc da sessão vigente, com no-store e 401 sem sessão; o cliente não grava sessão em armazenamento do navegador. Antiforgery do framework em mutações por cookie com X-CSRF-Token, origem validada e CORS restrito; endpoint csrf fornece o requestToken correspondente. Persistência de chaves do framework usa provider padrão com proteção por credencial externa e material protegido em volume privado, nunca segredo plaintext no repositório.

Android usa sessão opaca bearer, sem token em URL, logs ou localStorage. Persistência, se necessária, usa Android Keystore/APIs da plataforma, sem novo plugin não auditado; JS mantém somente estado necessário em memória. Expiração de sessão em 12 horas e revogação imediata. A API verifica membership a cada operação e reautoriza replay idempotente.

Escolher instância própria altera somente destino do cliente, não faz o servidor buscar URL arbitrária. Exigir HTTPS, identidade e major compatível em `/instance`; certificados inválidos/incompatibilidade são erro sem bypass. LAN exige TLS confiável e eventual VPN. Trocar instância encerra sessão anterior, limpa estado de dados e solicita autenticação nova. Conexão perdida não gera sucesso falso; repetir a mesma chave/payload após reconectar.

## Autorização e mutações

Owner gerencia membros, propriedade, exclusão e exportações; editor cria/corrige dados financeiros, planos e comprovantes; reader apenas consulta. Nenhuma garagem atravessa essas fronteiras. Estados active/archived/deleting são verificados antes de escrita.

Criações de garagem, veículo, convite, despesa, abastecimento, recarga elétrica, versão de tarifa elétrica, manutenção, plano, compromisso, comprovante e exportação exigem Idempotency-Key UUID; conclusão de compromisso também mantém a chave. Cadastro, sessão e lote de recuperação têm regras próprias, não esse mecanismo de domínio. Chave, ator e contexto identificam a operação; operationId e conteúdo normalizado entram no hash. Chave reutilizada com conteúdo ou operação diferente retorna 409 antes de mutar. Recibo e recurso são commitados atomicamente, e replay preserva status/id/version originais após reautorizar acesso.

Criar garagem usa contexto actor/actorId antes de existir garageId; o recibo passa a apontar para a garagem criada e membership é revalidada em todo replay. Outras criações usam contexto garage/garageId. Não recuperar resposta pelo hash sem contexto/ator. Recibos duram enquanto existir a garagem; partições não justificam perder idempotência após rollover. Recibo não armazena tokens de convite ou autenticação; entrega de convite não se duplica com repetição da criação.

**Entrega de convite** (decisão do owner em 2026-12-08): o owner ativo obtém o código com `POST /garages/{garageId}/invites/{id}/code` (`issueInviteCode`), que gera 16 bytes aleatórios do framework em base64url (22 caracteres), persiste apenas o hash SHA-256, invalida o código anterior e devolve `InviteCode` uma única vez com Cache-Control no-store. A operação vale somente para convite pendente e não expirado, não prorroga as 72 horas e não usa Idempotency-Key: repetir gera novo código. Quando SMTP está configurado, a criação também envia um código ao e-mail convidado pelo mesmo mecanismo; sem SMTP o owner repassa o código por canal próprio. O aceite (`acceptInvite`) exige sessão da conta cujo e-mail normalizado corresponde ao convite e o código vigente; código anterior, expirado, revogado, aceito ou de outra conta é recusado genericamente com 422. Editor/reader recebem 403 e outra garagem 404. O owner consulta os convites da garagem com `GET /garages/{garageId}/invites` (`listInvites`, decisão do owner em 2026-12-08): coleção paginada de InviteResource com estado efetivo (`expired` derivado do prazo), mais recentes primeiro, sem código ou hash; editor/reader recebem 403.

ETag é versão inteira entre aspas; If-Match ausente na mutação exigida é 400, divergente é 409. Anular despesa/abastecimento/recarga é tombstone financeiro, não remoção física. Registro, vínculo de despesa e auditoria alteram juntos. Custo de manutenção/abastecimento/recarga não entra duas vezes nos totais.

## Comprovantes e exportação

Multipart: arquivo PDF/JPEG/PNG de até 10 MiB, até cinco por despesa/manutenção. Validar tipo/conteúdo/tamanho e pai da garagem antes de confirmar; staging não é público. Em arquivos ligados a despesas particionadas, resolver id e data no contexto da garagem; nunca confiar em path enviado pelo cliente.

Download exige sessão e vínculo autorizado em cada acesso, attachment, nosniff e nome codificado pelo framework. Verificação de tipo não é promessa de antivírus ou segurança ao abrir arquivo no dispositivo. Auditoria/logs não registram conteúdo. Remoção marca deleting e coleta após checar referências.

Exportação familiar é job interno e inclui dados e arquivos autorizados da garagem com manifesto/checksums; não inclui identidade secreta, credenciais, chaves, códigos, tokens ou catálogo operacional. Expira em 24 horas; download exige owner ainda ativo. Backup operacional não é endpoint que executa shell: ocorre por ferramenta de administração em containers, conforme quickstart.

Pedido de exclusão define deadline=requestedUtc+30 dias para dados ativos, comprovantes e cada backup gerenciado contendo a garagem, inclusive cópias anteriores ao pedido ou criadas durante processamento. Catálogo aplica a data-limite mais restritiva e registra remoção real; nova cópia não reinicia prazo. Operador é responsável por suas cópias; não prometer eliminação de cópias particulares externas à gestão.

## Disponibilidade e compatibilidade

Durante backup/restore/manutenção, bloquear novas escritas com 503 e Retry-After, drenar gravações em curso e não confirmar operação incompleta. Restauração exige destino vazio. Dados e direitos do código não são bloqueados por término de serviço de suporte.

Restauração exige estado atual e verificável de exclusões independente do snapshot. Consultar autoridade atual autenticada ou artefato operacional separado cuja atualidade/procedência seja verificável pelo operador; checksum de arquivo antigo não é essa evidência. Reaplicar todos os pedidos pertinentes, inclusive posteriores ao backup, remover dados/arquivos/recibos antes da promoção e impedir reativação de sessões/códigos antigos. Autoridade ausente, perdida, corrompida ou não atual bloqueia a promoção; sem serviço SaaS obrigatório. Não sobrescrever catálogo/autoridade de controle com tabelas antigas do dump.

Mudanças de API/schema seguem expand-contract; cliente incompatível não escreve. Android API 35/36 e navegadores Chromium/Firefox/WebKit serão a matriz inicial testada, sem promessa de toda versão antiga. Sem escrita offline, push, IA ou iOS nesta feature.

## Verificação do contrato

Testar isolamento e papéis, origem/CSRF, enumeração, sessão/códigos, idempotência no rollover, conflitos, precisão, arquivo malicioso, download após revogação e restauração. Validar schemas/DTOs por operationId e integração real. Validação de sintaxe e referências OpenAPI nesta fase não substitui teste de implementação.
