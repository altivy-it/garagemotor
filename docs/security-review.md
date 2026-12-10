# Revisão de Segurança do GarageMotor

**Estado**: revisão inicial dos controles propostos; validação de implementação e aprovação humana pendentes.
**Data**: 2026-11-09
**Origem**: IA assistida.
**Revisor humano**: CEO da Altivy e owner do GarageMotor.
**Escopo**: [spec](../specs/001-garagem-pessoal/spec.md), [plano](../specs/001-garagem-pessoal/plan.md), [modelo de dados](../specs/001-garagem-pessoal/data-model.md), [contrato HTTP](../specs/001-garagem-pessoal/contracts/api.md) e [ADR de persistência](adr/2026-0001-persistencia-garagem.md).

Esta revisão registra ameaças, controles requeridos e evidências a obter durante a implementação. Não declara segurança validada, conformidade jurídica, teste executado ou aceite humano dos controles. Nenhuma credencial, dado pessoal ou segredo foi usado como evidência.

## Superfícies e Controles

| Superfície | Risco | Controle proposto | Evidência necessária |
|---|---|---|---|
| Isolamento entre garagens | Acesso direto ou consulta lateral a dados de outra garagem | Membership em cada operação, contexto transacional, RLS como defesa adicional e role runtime sem BYPASSRLS | Testes de integração PostgreSQL com duas garagens, papéis distintos e conexões reutilizadas |
| Sessão e recuperação | Enumeração, roubo/reuso de token ou abuso de recuperação | Sessão opaca com hash persistido, revogação imediata, respostas genéricas, tokens/códigos de uso único e limites concorrentes | Integração real para origem/CSRF, expiração, revogação, recuperação e concorrência |
| Idempotência e finanças | Repetição de requisição cria despesa/recarga duplicada | Idempotency-Key UUID, OperationReceipt transacional, replay reautorizado e If-Match para mutações | Testes de repetição/conflito em falha de rede, concorrência e rollover de partição |
| Recarga elétrica | Tarifa futura altera custo histórico, origem incorreta da despesa ou eficiência enganosa | Snapshot da tarifa vigente por sessão, uma despesa vinculada, Wh inteiro e cálculo somente cheia-a-cheia | Testes de troca de tarifa, recarga pública/doméstica, custo único, odômetro e sessões parciais |
| Busca | Injeção, fuga de dados ou indexação de identificadores/valores/documentos | SQL parametrizado, escopo de garagem, auditoria owner-only e campos permitidos de FR-031 | Testes de integração e contrato para autorização, campos excluídos, cursor e resposta fechada |
| Arquivos | Travessia de caminho, conteúdo em garagem errada ou download não autorizado | Chave opaca gerada pelo servidor, staging privado, limites, autorização por acesso, attachment/nosniff | Testes com filesystem/volume real, falhas parciais, conteúdo e acesso cruzado |
| Backup, restore e exclusão | Reintroduzir dados excluídos ou afetar outras garagens | Backup consistente, DeletionAuthority independente, revalidação antes de promoção e preservação de deadline | Testes de restore isolado, autoridade ausente/stale, cópias múltiplas e prazo de exclusão |
| Rede/Android | TLS inválido, troca de instância com sessão antiga ou gravação falsa | HTTPS sem bypass, sessão limpa ao trocar destino, token fora de logs/URLs e Keystore da plataforma | Testes na matriz Android API35/36 pela borda nginx |

## Gates

- O ADR de PostgreSQL foi aceito pelo owner em 2026-11-09; isso aprova a escolha de datastore, não os controles de segurança ou o rollout.
- Revisão humana das superfícies privilegiadas permanece necessária antes de promoção.
- Testes de PostgreSQL/filesystem, Playwright, Android e restore ainda não foram executados nesta etapa documental.
- Recarga pública sem cobrança é representada pelo mínimo positivo de R$ 0,01, conforme decisão humana de 2026-11-09; o sistema não admite despesa de valor zero.
- O teto de 100 falhas por origem/15 minutos continua proposta técnica configurável, não valor confirmado pelo owner.

## Resultado

Controles especificados; efetividade não verificada. Registrar evidências e decisões de segurança após implementação autorizada, sem declarar aprovação até revisão humana explícita.

## Evidência Local do Recorte Web

**Atualização**: 2026-11-11, IA assistida; revisor humano indicado acima. A continuidade autorizada da T067 permitiu bootstrap/integrar a stack local, não aprovou os controles de segurança para produção. O resultado inicial acima permanece histórico.

| Superfície local | Ameaça | Controle implementado e evidência | Limite |
|---|---|---|---|
| Proxy e TLS | Headers forjados ou acesso sem validação do certificado | API confia em um único IP de gateway, um salto; apenas nginx publica a borda. Discovery, frontend e API responderam 200 por TLS com cadeia/hostname validados | Confiança/renovação do certificado no host e qualificação de produção pendentes |
| Sessão web | Roubo de bearer, CSRF ou logout sem proteção | Duas jornadas reais verificaram ausência de token no JSON web/localStorage, cookie Secure/HttpOnly/Strict, DELETE sem CSRF recusado e logout com CSRF 204 | Concorrência, recuperação completa e restauração do frontend após reload não revalidadas |
| Provisionamento | Credenciais administrativas expostas ou sobrescrita de estado prévio | Criação exclusiva externa 0600/0700; SQL por stdin em processo protegido; roles próprias sem superuser/BYPASSRLS; recusas para destinos existentes | Operação única privilegiada requer revisão humana; falha parcial exige recuperação manual sem apagar dados |
| Key ring | Chaves em claro ou perdidas na recriação | Volume privado no UID 1654, chaves cifradas por PKCS12 externo; ciclo parar/iniciar preservou o volume | Rotação, backup/restore e validade do certificado local de um ano precisam de procedimento validado |
| Runner | Senhas/códigos vazarem por artefatos | Credenciais fictícias geradas no runner sem arquivo privado montado; trace/vídeo/capturas desativados e página limpa antes de diagnóstico final | Manter essas restrições em novos testes; não habilitar debug/trace em sessão real |

Perfis oficiais `quality` e `web-e2e` passaram; este último inclui quatro contratos estáticos e duas jornadas reais. Isso não substitui threat model/revisão humana para promoção, testes completos de isolamento/restore ou Android. Instruções operacionais e limites em [instalação local](install.md).

## Consolidação da Fase 11 (T079)

**Atualização**: 2026-12-09, IA assistida. **Estado**: evidências automatizadas consolidadas; **revisão humana das superfícies privilegiadas pendente**. Esta seção não declara aprovação, conformidade nem segurança para produção. Os registros de origem estão sanitizados (sem e-mails, tokens, códigos, senhas, endereços nem o arquivo de ambiente) e linkados abaixo.

### Evidências por superfície

| Superfície | Evidência executada (testes reais) | Mutações detectadas | Limite conhecido |
|---|---|---|---|
| IDOR e isolamento entre garagens | Sondagens cruzadas de leitura e escrita devolvem 404 sem vazar nome, valor ou id: garagens, veículos, membros e convites ([US1](verification/us1.md)), despesas e totais ([US2](verification/us2.md)), abastecimentos ([US3](verification/us3.md)), manutenção ([US4](verification/us4.md)), comprovantes ([US5](verification/us5.md)), exportações ([US6](verification/us6.md)), busca ([US7](verification/us7.md)) e recargas ([US8](verification/us8.md)). Membro revogado recebe 404 na chamada seguinte; o reader recebe 403 em toda escrita. | `UPDATE` de membro atingindo outros membros (US1); exportação servida a outro owner e garagem em exclusão acessível (US6); auditoria sem exigir owner e cursor aceito para outra consulta (US7). | A cobertura é por rota testada, não uma prova formal sobre todo endpoint futuro. |
| RLS e privilégios do banco | A API usa a role runtime sem superusuário nem BYPASSRLS, com RLS `FORCE` por garagem. A role runtime não tem DELETE nas tabelas financeiras nem leitura direta de partições. O controle operacional fica em `garagemotor_ops`, com grants por coluna. O pedido de exclusão é imutável até para a role de migrations (migration 010). | Prazo do pedido mutável (T076). | A role de migrations e o superusuário da plataforma continuam privilegiados; o uso deles é operacional e exige revisão humana. |
| Sessão, CSRF e origem | `WebSessionRequiresCsrfAndTrustedOriginAndCanBeRevoked`, `CurrentSessionReturnsOnlyIdentityAndExpiryAndEndsWithLogout`, `AntiforgeryCookieIsAlwaysSecureHostOnlyHttpOnlyAndStrict`. Na web, nenhum token no JSON nem no localStorage, e o cookie é `Secure`/`HttpOnly`/`Strict`. | — | Restauração da sessão após reload e Android ainda não validados. |
| Recuperação de conta | Respostas genéricas (`RecoveryRequestsDoNotRevealWhetherAccountExists`). Dez códigos offline únicos guardados só como hash, uso único, renovação revogando o lote anterior e sessões revogadas no sucesso. Limites por conta e por origem são atômicos sob concorrência, inclusive o bloqueio após 5 falhas. O código SMTP expira em até 15 minutos. | — | O SMTP não está configurado no ambiente local; o teto de 100 falhas por origem em 15 minutos continua sendo proposta técnica pendente do owner. |
| Tokens e segredos | O banco guarda só hashes de senha, sessão, convite e código (`RegistrationStoresPasswordHashAndSessionStoresOnlyTokenHash`). O key ring do Data Protection é cifrado por certificado externo; sem volume privado ou sem certificado, a API falha fechada. Os perfis suprimem a saída e nenhuma credencial é impressa. As cópias de backup e as exportações não contêm credenciais (US6). | — | A rotação do certificado do Data Protection e a cópia independente das chaves ainda não foram ensaiadas. |
| Arquivos (comprovantes e exportações) | Chave opaca gerada pelo servidor, staging privado, limite de 10 MiB, verificação de tipo e conteúdo, SHA-256 conferido antes de servir, e download `attachment` + `nosniff` + `no-store` + CSP `sandbox` ([US5](verification/us5.md)). A exportação é só do owner que a pediu e expira em 24 h ([US6](verification/us6.md)). | Download sem conferir SHA-256, órfão removido antes de 24 h e PDF sem `%%EOF` aceito (US5). | A verificação de tipo não é antivírus. |
| Busca | SQL parametrizado, escopo por garagem e só campos descritivos (sem placa, Renavam, chassi, valores nem comprovantes). A busca de auditoria é só do owner, com ator pseudonimizado e retenção de 90 dias ([US7](verification/us7.md)). A retenção remove apenas auditoria e preserva as finanças (T076). | Placa no documento do veículo e auditoria sem retenção (US7). | A carga da busca é medida em SC-005 (T075). |
| Backup, restauração e exclusão | O snapshot é consistente com pausa de escrita drenada. A autoridade de exclusões fica fora do dump e é autenticada. A restauração exige destino vazio, a própria cópia catalogada e disponível e a remoção confirmada das cópias vencidas, e reaplica as exclusões. O prazo absoluto de 30 dias vale também para as cópias ([US6](verification/us6.md), T076). | Sem reaplicar exclusões, sem conferir a atualidade da autoridade, sem destino vazio, snapshot com garagem em processamento (US6), e sem `catalog-overdue` ou sem `snapshot-withdrawn` (T076). | A promoção (`restore.ps1 -Promote`) não foi exercitada e depende de ensaio supervisionado. A pausa assume uma única instância da API. |
| TLS e borda | Todos os testes HTTP passam pelo nginx com cadeia e hostname validados contra a CA pública montada, sem bypass. A API confia num único IP de proxy, com um salto. A instalação própria tem uma borda TLS única; API, web e PostgreSQL ficam em rede interna, sem porta publicada (T077). | — | A confiança no host e a renovação do certificado local são do operador. A borda compartilhada da plataforma é gerida fora deste repositório. |
| Privacidade | Exportação sem e-mails, senhas, sessões, códigos nem convites. Auditoria só com nomes de campos e ator pseudonimizado. A exclusão remove dados, recibos, auditoria e arquivos só da garagem. A interface avisa que cópias particulares não podem ser apagadas pelo app. | — | Não houve revisão jurídica (LGPD). |

### Gates humanos pendentes

- Revisar as superfícies privilegiadas: roles de migrations e superusuário, `ops` (backup, restore, prune), `restore.ps1 -Promote`, pausa de manutenção, borda TLS, key ring e certificado externo.
- Aprovar ou ajustar as regras da US6 em `api.md` e o teto de tentativas por origem.
- Fazer o ensaio supervisionado da promoção e da rotação do certificado do Data Protection.
- Android, assinatura e vault: nenhuma chave foi gerada ou lida; a decisão entre Azure Key Vault e 1Password continua pendente.

Até essa revisão, o resultado é: **controles implementados e verificados por testes automatizados no recorte web/self-hosted; aprovação humana não obtida**.
