# Toolchain Android

**Feature**: [001-garagem-pessoal](../specs/001-garagem-pessoal/spec.md)  
**Verificado em**: 2026-11-09  
**Decisões humanas atualizadas em**: 2026-11-11, nesta conversa, conforme [esclarecimentos da spec](../specs/001-garagem-pessoal/spec.md).  
**Origem**: IA assistida. **Revisor humano**: CEO da Altivy e owner do GarageMotor.

## Escopo e estado

Esta toolchain serve exclusivamente a build e testes Android dentro de containers, conforme a exceção aprovada na [constituição](../.specify/memory/constitution.md). Não pode ser executada no host, distribuída com o app, usada para iOS ou tomada como autorização para publicar.

As versões e metadados abaixo foram consultados nas fontes oficiais. Os arquivos não foram baixados nem tiveram seus hashes recalculados localmente. Os checksums são os valores publicados pelas origens. As dependências transitivas do AGP ainda precisam da auditoria prevista em T005 antes de qualquer resolução/uso.

| Componente | Versão/artefato fixado | Origem e integridade publicada | Licença/termos | Estado |
|---|---|---|---|---|
| Eclipse Temurin JDK | 21.0.13+9, Linux x64; `OpenJDK21U-jdk_x64_linux_hotspot_21.0.13_9.tar.gz` | [Release oficial](https://github.com/adoptium/temurin21-binaries/releases/tag/jdk-21.0.13%2B9); [arquivo](https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13%2B9/OpenJDK21U-jdk_x64_linux_hotspot_21.0.13_9.tar.gz); SHA-256 `d7f5d5cf865a2902b70ff549b97586a7d3f234e016f041ab447ea740c7d66d1c`, [checksum oficial](https://github.com/adoptium/temurin21-binaries/releases/download/jdk-21.0.13%2B9/OpenJDK21U-jdk_x64_linux_hotspot_21.0.13_9.tar.gz.sha256.txt) | GPL-2.0-only com Classpath Exception; coberto pela exceção humana restrita a ferramentas Android | Em uso no toolchain local (2026-12-11); SHA-256 conferido no build |
| Gradle | 8.14.3, `gradle-8.14.3-bin.zip` | [Distribuição oficial](https://downloads.gradle.org/distributions/gradle-8.14.3-bin.zip); SHA-256 `bd71102213493060956ec229d946beee57158dbd89d0e62b91bca0fa2c5f3531`, [checksum oficial](https://downloads.gradle.org/distributions/gradle-8.14.3-bin.zip.sha256) | Apache-2.0 | Em uso no toolchain local (2026-12-11); SHA-256 conferido no build |
| Android Gradle Plugin | 8.13.0, `com.android.tools.build:gradle:8.13.0` | [JAR oficial](https://dl.google.com/dl/android/maven2/com/android/tools/build/gradle/8.13.0/gradle-8.13.0.jar); SHA-256 `d0195874497b4ac3eaeb3a8525bf794d3a5b63a9a01084ca9ac330fb63060d01`, [checksum oficial](https://dl.google.com/dl/android/maven2/com/android/tools/build/gradle/8.13.0/gradle-8.13.0.jar.sha256) | Apache-2.0, declarada no [POM oficial](https://dl.google.com/dl/android/maven2/com/android/tools/build/gradle/8.13.0/gradle-8.13.0.pom) | Resolvido em 2026-12-11 com verificação SHA-256 (`frontend/web/android/gradle/verification-metadata.xml`) |
| Android SDK Platform | API 36, pacote estável `platforms;android-36`, revisão 2 (`platform-36_r02.zip`) | [Catálogo oficial](https://dl.google.com/android/repository/repository2-1.xml); SHA-1 publicado `2c1a80dd4d9f7d0e6dd336ec603d9b5c55a6f576` | `android-sdk-license`; aceite humano declarado em 2026-11-11 | Em uso no toolchain local (2026-12-11); SHA-1 publicado e SHA-256 local travados |
| Android SDK Build-Tools | 36.0.0, Linux (`build-tools_r36_linux.zip`) | [Catálogo oficial](https://dl.google.com/android/repository/repository2-1.xml); SHA-1 publicado `b0b6376977657e8ad9b969bacf4093601da2c6fb` | `android-sdk-license`; aceite humano declarado em 2026-11-11 | Em uso no toolchain local (2026-12-11); SHA-1 publicado e SHA-256 local travados |

O catálogo oficial do SDK publica SHA-1 para Platform API 36 e Build-Tools 36.0.0; não foi encontrado SHA-256 desses dois arquivos no metadado consultado. Os valores acima são checksums anunciados pelo fornecedor, não verificação local de artefatos.

## Aceite e uso

O identificador `android-sdk-license` corresponde ao contrato de licença do Android SDK incorporado ao catálogo oficial. O catálogo informa que quem aceita em nome de uma organização precisa ter autoridade para vinculá-la. Em 2026-11-11, o CEO da Altivy e owner do GarageMotor respondeu "Esta aceito" à pendência dos termos do SDK apresentada nesta conversa. Esse é o registro de aceite humano para os artefatos fixados acima; não é aceite automatizado pelo agente nem cobre novos contratos ou termos alterados. O gate de aceite desses termos foi atendido; integridade, auditoria, versões mantidas e compatibilidade continuam exigências antes do uso.

Nenhuma ferramenta foi baixada ou executada nesta atualização documental. Uso posterior exige tarefa de implementação autorizada, container Linux, versão e origem fixadas, verificação do checksum do artefato obtido contra o valor publicado e conclusão da auditoria de dependências/avisos de T005. Nenhuma validação de build, teste, runtime ou compatibilidade Android foi realizada. O aceite não comprova instalação, compatibilidade ou prontidão do app.

### Aceite dos termos do emulador (2026-12-11)

Em 2026-12-11, o owner respondeu "aceito os termos do emulador" à pendência da matriz API 35/36. O aceite cobre só os artefatos do canal estável fixados no componente `android-emulator` de `deploy/images.lock.json`. Todos usam o mesmo contrato `android-sdk-license`:

- `platform-tools` 37.0.3;
- `emulator` 37.3.10;
- `system-images;android-35;google_apis;x86_64` r9;
- `system-images;android-36;google_apis;x86_64` r7.

As versões do canal preview (`platform-tools` 37.0.4 e `emulator` 37.4.3) usam `android-sdk-preview-license`, que não foi aceita, e ficaram fora. Não há imagem AOSP (`default`) para as APIs 35 e 36. Por isso, a imagem `google_apis` x86_64 é a estável disponível, e o app não depende dos serviços do Google. O aceite vale só para teste em container e não cobre novos contratos nem termos alterados.

## Identidade, Compatibilidade e Assinatura

Por decisão humana de 2026-11-11, o mínimo suportado é Android 15/API35 (`minSdk 35`); `compileSdk`/`targetSdk` continuam API36 e a matriz inicial API35/36. O identificador permanente recomendado e aceito é `it.altivy.garagemotor`, tanto para `applicationId` quanto para o `appId` Capacitor. Essas configurações ainda devem ser implementadas e conferidas no pacote gerado.

A chave de assinatura e suas senhas ficam sob guarda persistente do vault corporativo, com acesso seguro pelo GitHub para jobs autorizados. Não armazenar o material em arquivos versionados, logs, caches ou artefatos; não solicitar conteúdo de chave, senha ou token pela conversa. O owner indicou "Azure Vault ou 1password via op"; as opções são Azure Key Vault e 1Password via `op`, sem seleção definitiva nem uso simultâneo implícito. Não criar réplica persistente da chave no GitHub por padrão; a diretriz de guarda não significa integração já configurada ou autorização para deploy/publicação. A chave que assina o app não é a mesma coisa que as chaves do Keystore do dispositivo destinadas à sessão do usuário.

**Decisão do owner em 2026-12-11: Azure Key Vault.** O cofre de assinatura do app é o Azure Key Vault; o 1Password via `op` deixa de ser alternativa para o CI. O desenho a implementar na T067, com o mesmo modelo para os outros apps Android da Altivy:

- Play App Signing ligado: a chave que assina o app instalado é gerada e guardada pelo Google. A Altivy guarda só a chave de upload, que a Play permite trocar se vazar ou se perder.
- Uma chave de upload por app, nunca compartilhada entre produtos.
- Um Key Vault de release Android exclusivo do GarageMotor, separado dos cofres de runtime dos serviços, com RBAC de privilégio mínimo e auditoria. Como é exclusivo, entra por Terraform em `deploy/azure/` deste repositório ([ADR 2026-0002](adr/2026-0002-terraform-infra-azure.md)). Os outros apps da Altivy seguem o mesmo modelo, cada um com o próprio cofre no próprio repositório.
- Job de assinatura no GitHub Actions com identidade federada (OIDC), environment protegido, revisão humana e bloqueio para PRs e forks não confiáveis. O material só existe no container durante o job e é descartado ao fim, inclusive em falha.
- Cópia de segurança da chave de upload fora do Azure, com acesso restrito e sem integração com o CI.

A IA não gera, lê nem transfere a chave. A criação da chave de upload, do cofre, das identidades e do environment é ação humana ou de job aprovado. A decisão não autoriza publicação nem deploy.

## Opções de Acesso Pelo GitHub Actions

| Alternativa informada pelo owner | Mecanismo documentado | Estado |
|---|---|---|
| Azure Key Vault | Identidade Entra com confiança federada restrita ao repositório/environment; GitHub OIDC e acesso temporário com privilégio mínimo | Recomendação técnica para CI; sem recursos, RBAC ou federação configurados |
| 1Password via `op` | No caminho documentado de service account, autenticação com `OP_SERVICE_ACCOUNT_TOKEN`; o token é credencial de bootstrap, não a chave de assinatura | Alternativa informada; não instalada, sem token criado e sem aprovação de licença/versão da CLI como dependência |

Em ambas, o job de assinatura deve usar environment protegido e revisão humana, negar acesso a PRs/forks não confiáveis, obter somente o material necessário e descartá-lo ao término, inclusive em falha. Nunca apresentar credenciais na conversa ou logs. O backend definitivo, as referências não secretas dos itens e as políticas precisam ser confirmados antes da implementação. Nenhum serviço pago ou ferramenta restritiva é incorporado ao app ou imposto ao operador self-hosted por essa indicação corporativa; qualquer adoção de ferramenta continua sujeita à política de dependências.

Referências consultadas em 2026-11-11: [GitHub Actions com Azure OIDC](https://learn.microsoft.com/en-us/azure/developer/github/connect-from-azure-openid-connect) e [service accounts com 1Password CLI](https://www.1password.dev/service-accounts/use-with-1password-cli/). A consulta foi documental; nenhum recurso Azure ou cofre foi enumerado ou acessado.

## Build do app (T065, 2026-12-11)

O toolchain virou a imagem local `localhost/garagemotor/android-toolchain` (`deploy/Dockerfile.android`, entradas `android-base` e `android-toolchain` de `deploy/images.lock.json`). A base é `ubuntu:24.04` fixada por digest. O build baixa o JDK, o Gradle, a plataforma 36 e o build-tools 36.0.0 e confere cada um contra o hash publicado pela origem. No SDK, confere também o SHA-256 calculado localmente sobre os mesmos arquivos e travado no lock. Qualquer divergência falha o build. `curl` e `unzip` ficam só no estágio de download, e a imagem não é publicada.

`tools/scripts/build-android.ps1` roda tudo em Podman rootless:

1. no runner Node travado e sem rede, o build Angular de produção e o `cap sync android`;
2. no toolchain, com o cache Gradle num volume privado:
   - a auditoria de licenças do runtime (`:app:auditRuntimeLicenses`), que falha fechada fora de Apache-2.0, MIT ou BSD;
   - o APK debug e o APK e o AAB de release sem assinatura;
3. a conferência do manifest dentro dos APKs gerados (`aapt2`): `applicationId`, `minSdk 35`, `target`/`compile 36`, sem backup, sem tráfego em claro, `networkSecurityConfig`, `dataExtractionRules` e release não depurável.

As dependências Maven são conferidas pelo `verification-metadata.xml`. O arquivo foi gravado na primeira resolução (`-WriteVerificationMetadata`) e passou a valer em todos os builds seguintes. O AGP não baixa componentes do SDK (`android.builder.sdkDownload=false`). Em rede com proxy, o script repassa `HTTPS_PROXY`/`NO_PROXY` ao Gradle como propriedades de sistema. Proxy com credencial embutida na URL é recusado. A chave de debug que o AGP gera para o APK debug fica só num tmpfs do container.

Resultados de 2026-12-11:

- build completo passou; as 50 dependências do runtime do app são Apache-2.0 (relatório em `app/build/reports/runtime-licenses.tsv`, não versionado);
- o APK e o AAB de release saíram sem assinatura; a única permissão é `INTERNET`, além da permissão interna `DYNAMIC_RECEIVER_NOT_EXPORTED_PERMISSION` do androidx.core;
- mutações detectadas e revertidas:
  - um SHA-256 alterado no `verification-metadata.xml` falhou com "Dependency verification failed";
  - `allowBackup="true"` no manifest falhou na conferência do APK.

Pendências:

- **Matriz API 35/36.** O aceite foi dado em 2026-12-11 e a execução está registrada em "Matriz API 35/36".
- **Testes instrumentados.** Os do template (`junit:junit`, EPL-1.0) foram removidos. A forma de testar entra na T061 com decisão própria.
- **CA privada em instalação própria.** O release confia só nas CAs do sistema. CA de usuário vale apenas em builds depuráveis (`debug-overrides`), para os testes. Confiar numa CA privada da instalação própria no release é decisão do owner.
- **Assinatura.** O build não assina. A chave de upload, o Azure Key Vault (decisão de 2026-12-11) e o job autorizado ficam com a T067.

## Matriz API 35/36 (T065, 2026-12-11)

`deploy/Dockerfile.android-emulator` estende o toolchain com `platform-tools`, o emulador e as duas imagens de sistema. Cada um é conferido pelo SHA-1 do catálogo e pelo SHA-256 travado no componente `android-emulator`. As bibliotecas do emulador headless vêm do snapshot `20261210T000000Z` do arquivo Ubuntu, o que mantém as versões reproduzíveis.

`tools/scripts/test-android.ps1` (perfil `android` de `validate-feature.ps1`) sobe cada API num container Podman rootless sem rede, com `/dev/kvm`. O AVD e o HOME ficam em tmpfs. Em cada API, o script:

1. espera o sistema ficar pronto;
2. desliga animações e diálogos de ANR do sistema;
3. instala o APK debug e confere no pacote instalado `versionName`, `minSdk 35`, `targetSdk 36` e a ausência de `ALLOW_BACKUP`;
4. abre a `MainActivity` e confere, pela árvore de acessibilidade, que o WebView renderiza a página inicial do SPA local;
5. confere que o processo segue vivo e que não há falha fatal no buffer de crash.

Resultados:

- três rodadas seguidas passaram nas APIs 35 e 36;
- mutação: uma `MainActivity` que lança exceção ao abrir reprovou a matriz, foi revertida e o APK foi gerado de novo.

Achados na qualificação, tratados no script:

- logo após o boot, o emulador por software sobrecarregava a System UI ("System UI isn't responding" sobre o app);
- com `-no-boot-anim`, a API 36 deixa `init.svc.bootanim` vazio;
- `grep -q` fechava o pipe antes de o `am start -W` terminar.

Limites: é um teste de fumaça de instalação e abertura. As jornadas (instância, sessão, Keystore pelo front-end, TLS contra a borda, mudança de instância e revogação) ficam com a T061, a T066 e a T068.

