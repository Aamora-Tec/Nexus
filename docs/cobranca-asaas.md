# Cobrança pelo Asaas (Pro mensal e Business anual)

A cobrança (#96) está pronta no código e **desligada até `Asaas__ApiKey` e `Asaas__WebhookToken`
existirem**. Sem elas, o botão "Assinar o Pro" não aparece, `/admin/business` recusa pedidos e o
webhook responde 404 — o produto se comporta como antes. Substitui o Stripe (#50, #54), que nunca
foi ligado.

## Preços

- **Pro:** R$ 149/mês com até 10 pessoas + R$ 14,90 por pessoa extra. Quem faz a conta é o Nexus
  (`BillingService.ProMonthlyAmount`) e o valor vai para a assinatura do Asaas; mudou o time, o
  Nexus atualiza o valor da assinatura (`PUT /subscriptions`, com `updatePendingPayments`). O Asaas
  não faz proporcional: a mudança vale a partir da cobrança seguinte (e de uma ainda em aberto).
- **Business:** faixas anuais de `BusinessPricing` (25/50/100/250/ilimitado: R$ 5.900, 9.900,
  16.900, 34.900 e 59.900), as mesmas da landing e de `docs-site/docs/guia/planos.md`. Mudou um,
  mude os três.

## Como ativar

1. **Conta.** A Aamora já tem conta de produção no Asaas. Para testar, crie uma conta separada em
   <https://sandbox.asaas.com> (dados e chaves não se misturam com a produção) e gere a chave de
   API dela em *Integrações → API*.
2. **Formas de pagamento.** As assinaturas são criadas com `billingType = UNDEFINED`: a pessoa
   escolhe Pix, boleto ou cartão na fatura. Deixe os três habilitados na conta.
3. **Webhook.** *Integrações → Webhooks → Novo webhook*:
   - URL: `https://nexus.aamora.com.br/asaas/webhook`.
   - Token de autenticação: um texto aleatório de 32 a 255 caracteres (`openssl rand -base64 48`).
     É o que vai em `Asaas__WebhookToken`; o Asaas o manda no cabeçalho `asaas-access-token`.
   - Eventos: `PAYMENT_CREATED`, `PAYMENT_CONFIRMED`, `PAYMENT_RECEIVED`, `PAYMENT_OVERDUE`,
     `PAYMENT_REFUNDED`, `PAYMENT_CHARGEBACK_REQUESTED`. Os outros são aceitos e ignorados.
   - Tipo de envio: **sequencial**, versão da API 3. A conta aceita até 10 webhooks: o da agenda e o
     do Nexus convivem; cada um ignora as cobranças que não são dele.
4. **Configurar no servidor** (variáveis de ambiente do container; nunca no repositório):

   ```
   Asaas__ApiKey=$aact_...                          (chave da conta: sandbox ou produção)
   Asaas__WebhookToken=...                           (o token do passo 3)
   Asaas__BaseUrl=https://api-sandbox.asaas.com/v3   (só no sandbox; o padrão é a produção)
   License__PrivateKey=...                           (só na nuvem da Aamora: assina as chaves Business)
   ```

   **Atenção ao `$`:** a chave do Asaas começa com `$aact_...`, e o `.env` lido pelo `env_file`
   do Docker Compose interpola `$`: a chave chegaria **vazia** ao container e a cobrança ficaria
   desligada sem erro nenhum. No `.env` escreva `Asaas__ApiKey=$$aact_...` (dois cifrões). Para
   conferir: `docker exec nexus-web-1 printenv Asaas__ApiKey | cut -c1-11` deve mostrar `$aact_prod_`.

   `License__PrivateKey` é a chave privada Ed25519 (base64) do par cuja pública está embutida em
   `LicenseOptions.AamoraPublicKey`, a mesma de `~/.nexus-license-key`. Sem ela, um pedido Business
   pago fica "pago, licença pendente" e o e-mail para o comercial traz o comando da CLI.
5. **Atualizar a landing**: tirar o selo "Em breve" do Pro e a nota "A cobrança ainda não está
   ativa" (`Landing.razor`), e ligar `Plans:EnforceLimits` se for a hora de aplicar os limites do
   Starter (#52/#53).

## Como funciona: Pro

| Momento | O que acontece |
|---|---|
| Dono preenche nome/razão social e CPF/CNPJ e clica "Assinar o Pro" | `BillingService.StartSubscriptionAsync` cria o cliente no Asaas (uma vez; `externalReference = workspace:{id}`) e uma assinatura mensal com o valor do time, e manda o dono para a fatura da primeira cobrança. O Nexus nunca vê o cartão. |
| Pagamento confirmado | Asaas chama o webhook (`PAYMENT_CONFIRMED` ou `PAYMENT_RECEIVED`). `AsaasWebhookHandler` confere o token, aplica uma vez só (id do evento em `AsaasWebhookEvents`) e ignora evento mais velho que o último aplicado. O workspace vira Pro pelo mês que começa no vencimento da cobrança. |
| Alguém entra ou sai do workspace | `BillingService.SyncSeatsAsync` atualiza o valor da assinatura. |
| Cobrança vence sem pagamento | `PAYMENT_OVERDUE`: o workspace fica "em atraso" e **continua Pro até o fim do mês pago mais 7 dias** (`WorkspaceSubscription.PastDueGrace`); depois volta ao Starter sozinho (`EffectivePlan`), sem job. Pagou a fatura, volta ao Pro pelo mês dela. |
| Dono abre "Plano e cobrança" | `/workspaces/{id}/billing`, só para o dono: plano, próxima cobrança, dados de cobrança, as últimas 12 cobranças lidas do Asaas na hora (com o link da fatura; se o Asaas não responder, a página abre sem elas). |
| Dono cancela | Botão na própria página (não há portal do cliente no Asaas): `DELETE /subscriptions` apaga as cobranças pendentes e mantém as pagas; o Pro continua até o fim do período pago e depois cai para o Starter. Nada é apagado; sprints e Gantt voltam se assinar de novo. |
| Estorno da cobrança que pagou o período | O período termina na hora; o workspace volta ao Starter. |

## Como funciona: Business

| Momento | O que acontece |
|---|---|
| Administrador da instância cria o pedido em `/admin/business` | `BusinessOrderService.CreateAsync` valida CNPJ, cria o cliente e uma assinatura **anual** no Asaas (vencimento = data de início; `externalReference = business:{id}`), gera o identificador da licença (`ACME-2027`) e manda ao contato o e-mail com a fatura. |
| Pagamento confirmado | O webhook marca o pedido como pago e, com `License__PrivateKey`, **emite a chave NXL-** (cliente, Business, teto da faixa, validade de um ano a partir do vencimento pago, atualizações até 7 dias depois) e a manda ao contato com o link da instalação. O comercial recebe o lembrete do **token de leitura do registro** (`docs/canal-business.md`), que continua manual. |
| Renovação | O Asaas gera a cobrança do ano seguinte com antecedência (`PAYMENT_CREATED`): o contato recebe a fatura; pago, sai a chave do ano seguinte, com o mesmo identificador. |
| Vencida ou estornada | `PAYMENT_OVERDUE` marca "fatura vencida" (a licença já emitida vale até vencer); `PAYMENT_REFUNDED` cancela o pedido e avisa o comercial. |

## O webhook

| | |
|---|---|
| Rota | `POST /asaas/webhook` |
| Autenticação | Cabeçalho `asaas-access-token` igual a `Asaas__WebhookToken`, comparado em tempo constante. Sem cookie, sem antiforgery |
| Idempotência | Id do evento em `AsaasWebhookEvents` (apagados em 90 dias por `DataRetentionHostedService`) |
| Ordem | Evento mais antigo que o último aplicado à mesma assinatura é ignorado |
| Respostas | `200` aplicado, ignorado ou duplicado (um não-2xx faz o Asaas tentar de novo e, depois de 15 falhas, **pausar a fila inteira**); `401` token inválido; `404` com a cobrança desligada. Os dois últimos levam um corpo de texto: sem ele, o `UseStatusCodePagesWithReExecute` re-executaria o POST na página do Blazor e o Asaas veria `400` (#97) |

Logs de entrega: no painel do Asaas, *Integrações → Webhooks → Logs*. Fila pausada se reativa lá.

## Teste local

Com a chave do sandbox e o webhook apontando para um túnel (`cloudflared tunnel --url
http://localhost:5000` ou ngrok), o fluxo inteiro roda: assinar, pagar a fatura no sandbox
(o próprio painel simula o pagamento), ver o workspace virar Pro; criar um pedido Business, pagar,
receber a chave e conferir com `nexus-license inspect`. Os testes automatizados cobrem o serviço,
o webhook e a emissão (`BillingServiceTests`, `AsaasWebhookHandlerTests`, `BusinessOrderServiceTests`).
