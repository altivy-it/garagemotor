# Revisão de Acessibilidade do GarageMotor

**Tarefa**: T078 ([tasks](../specs/001-garagem-pessoal/tasks.md)), FR-026 e SC-007.
**Data**: 2026-12-09; Chromium em 2026-12-10
**Origem**: IA assistida. **Revisão humana WCAG 2.2 AA**: pendente.

Este registro não declara conformidade WCAG nem certificação. O Playwright verifica só um subconjunto objetivo e automatizável. Pelo [plano](../specs/001-garagem-pessoal/plan.md), axe-core não é usado. As contas e os dados foram criados pelos próprios testes (`example.invalid`), e o registro não contém e-mails, senhas nem tokens.

## Como foi executado

- Spec: [`frontend/tests/accessibility.spec.ts`](../frontend/tests/accessibility.spec.ts), chamado pelo perfil `web-e2e` (`integrated/run-accessibility-tests.cjs`), pelo gateway HTTPS compartilhado com TLS validado.
- A CA é confiada por policy no Firefox, pelo repositório de certificados do container efêmero no WebKit e por um banco NSS novo, criado com `certutil` e confiável só para TLS (`C,,`), no Chromium. Não há bypass.
- O Chromium roda no runner derivado `playwright-nss-runner` (`deploy/Dockerfile.playwright-nss`): a base é o runner Playwright travado por digest, mais `libnss3-tools` 2:3.98-1ubuntu0.3 com SHA-256 travado no lock. A imagem é local e não é redistribuída. Decisão do owner em 2026-12-10.
- Motores: Firefox, WebKit e Chromium. Viewports: 1280x800 e 390x844.
- Telas:
  - entrada (com movimento reduzido) e entrada com erro de login;
  - garagens, garagem, despesas, abastecimentos, recargas, manutenção, membros, dados e conta;
  - busca com resultado e busca sem resultado.
- Há dados reais em cada tela: veículo, despesa e abastecimento criados pela API pública.

## Verificações automatizadas por tela

| Critério (WCAG 2.2) | Regra verificada |
|---|---|
| 3.1.1 Idioma | `html[lang]` presente (`pt-BR`) |
| 1.3.1 / 2.4.6 Estrutura | Exatamente um `h1` visível e níveis de título sem salto |
| 4.1.1/4.1.2 Nome e ids | Ids únicos. Todo controle, botão, link, aba e imagem com nome acessível. Ícones SVG nomeados ou `aria-hidden` |
| 1.4.3 Contraste | Texto com 4.5:1 (3:1 para texto grande) sobre o fundo sólido efetivo, nos tokens do tema claro padrão |
| 2.5.8 Tamanho do alvo | Botões, links fora de texto corrido e controles com pelo menos 24x24 px |
| 1.4.10 Refluxo | Sem rolagem horizontal a 390 px |
| Sobreposição | Nenhum par de controles distintos sobreposto |
| 2.1.1 / 2.4.3 / 2.4.7 Teclado e foco | Toda a ordem de Tab percorrida, com indicador visível (outline, sombra ou sublinhado) em cada foco |
| 2.4.11 Foco não encoberto | O ponto central do elemento focado, depois da rolagem, não está coberto por outro elemento |
| 2.3.3 / FR-026 Movimento reduzido | Com `prefers-reduced-motion: reduce`, nenhuma animação nem transição acima de 10 ms |
| 3.3.1 / FR-026 Estados com texto | O erro de login aparece em `role="alert"` com texto, não só cor ou ícone |

A suíte isolada do design system (`frontend/tests/design-system/accessibility.spec.ts`) continua cobrindo controles nos temas claro e escuro em 1280, 390 e 320 px: 60 testes passaram e 39 foram pulados por exigirem a stack.

## Resultado

| Execução | Resultado |
|---|---|
| Primeira rodada após corrigir os seletores do próprio teste | 4 achados reais em Firefox e WebKit, nos dois viewports |
| Após as correções | 4/4 (Firefox e WebKit, 1280 e 390), nenhum achado |
| Com Chromium (2026-12-10) | 6/6 (Firefox, WebKit e Chromium, 1280 e 390), nenhum achado novo |
| Mutação: CA importada sem confiança (`,,`) no Chromium | 2/2 falharam com `ERR_CERT_AUTHORITY_INVALID`: a confiança vem do NSS, não de bypass |
| Perfil `web-e2e` completo (suíte compartilhada mais auditoria) | passed |

Achados corrigidos:

- **Contraste do botão de texto** (1.4.3): "Limpar filtros" tinha 4,48:1 sobre a superfície atenuada. Os botões `text` passaram a usar `--gm-forest-dark`, que é mais escuro no tema claro e mais claro no escuro (`primitives.css`).
- **Alvo do link de garagem** (2.5.8): o link tinha 23 px de altura. Passou a ter altura mínima de 24 px (`.item-link`, `styles.css`).

Ajuste no próprio teste: um "foco encoberto" no WebKit a 390 px era a medição feita antes de a rolagem até o foco terminar. O teste passou a esperar dois quadros antes de medir. Não é defeito da interface.

## Limites e gates humanos

- **Chromium**: auditado pelo gateway desde 2026-12-10, no runner derivado. Só linux/amd64 tem o pacote travado; em linux/arm64 o perfil `web-e2e` fica bloqueado até a versão e o hash serem verificados.
- **Contraste**: fundos com imagem ou gradiente e o tema escuro nas telas reais ficam para a revisão humana. O tema escuro é coberto só no design system isolado.
- **Fora da automação**: leitor de tela (NVDA, VoiceOver, Orca), zoom de 200% e 400%, ordem de leitura, mensagens de status anunciadas, linguagem clara e ajuda contextual. Também os critérios 3.3.7/3.3.8 de autenticação acessível (sem teste cognitivo, colar senha permitido).
- **Android**: pendente, junto com o restante da US6, US7 e US8 nativas.
- É necessária a revisão humana WCAG 2.2 AA antes de qualquer declaração de conformidade.
