# Asaas (cobrança dos planos)

!!! abstract ""
    A cobrança do plano Pro (mensal) e da edição Business (anual) é feita pelo Asaas. O Nexus nunca
    vê cartão: ele cria a assinatura, manda a pessoa para a fatura do Asaas (Pix, boleto ou cartão)
    e recebe de volta, por webhook, o que aconteceu.

## Como se encaixa

```mermaid
sequenceDiagram
    participant Dono
    participant Nexus
    participant Asaas
    Dono->>Nexus: dados de cobrança + "Assinar o Pro" (Plano e cobrança)
    Nexus->>Asaas: cria cliente (CPF/CNPJ) e assinatura mensal (valor = time)
    Nexus-->>Dono: redireciona para a fatura do Asaas
    Dono->>Asaas: paga (Pix, boleto ou cartão)
    Asaas->>Nexus: POST /asaas/webhook (PAYMENT_CONFIRMED)
    Nexus->>Nexus: confere o token, aplica uma vez
    Nexus-->>Dono: workspace vira Pro pelo mês da cobrança
    Note over Nexus,Asaas: entradas e saídas de membros atualizam o valor da assinatura
```

No Business o caminho é o mesmo, só que quem cria o pedido é um administrador da instância da
Aamora, a assinatura é anual e o pagamento confirmado emite a chave de licença `NXL-...`, enviada
por e-mail ao contato do cliente.

## O webhook

| | |
|---|---|
| Rota | `POST /asaas/webhook` |
| Autenticação | Cabeçalho `asaas-access-token` conferido com `Asaas:WebhookToken`, o token definido ao criar o webhook no painel do Asaas. Sem cookie, sem antiforgery |
| Eventos tratados | `PAYMENT_CREATED`, `PAYMENT_CONFIRMED`, `PAYMENT_RECEIVED`, `PAYMENT_OVERDUE`, `PAYMENT_REFUNDED`, `PAYMENT_CHARGEBACK_REQUESTED`; os demais são aceitos e ignorados |
| Idempotência | O id do evento é gravado em `AsaasWebhookEvents`; evento repetido não é aplicado de novo |
| Ordem | Um evento mais antigo que o último aplicado à mesma assinatura é ignorado |
| Outros sistemas | A mesma conta do Asaas pode ter outros webhooks: uma cobrança que não é de uma assinatura do Nexus recebe `200` e nada muda |
| Respostas | `200` aplicado, ignorado ou duplicado; `401` token inválido; `404` enquanto a cobrança está desligada. Nunca outro código: um não-2xx faz o Asaas tentar de novo e, depois de quinze falhas, pausar a fila |

Código: `AsaasWebhookHandler`, `BillingService` e `BusinessOrderService`, em
`src/Nexus.Web/Services/Billing/`.

## Ligar e desligar

A cobrança fica **desligada até as duas variáveis existirem** no ambiente do container. Sem elas, o
botão "Assinar o Pro" não aparece, a tela de pedidos Business não cria nada e o webhook responde
`404`: o produto se comporta como antes.

```
Asaas__ApiKey=$aact_...
Asaas__WebhookToken=...                           (32 a 255 caracteres, o mesmo do painel)
Asaas__BaseUrl=https://api-sandbox.asaas.com/v3   (só para testar; o padrão é a produção)
```

!!! warning "A chave começa com `$`"
    No `.env` lido pelo `env_file` do Docker Compose, `$` é interpolado e a chave chegaria vazia ao
    container. Escreva `Asaas__ApiKey=$$aact_...`, com dois cifrões.

Preços no código, não no Asaas: **R$ 149/mês com até 10 pessoas + R$ 14,90 por pessoa extra**
(`BillingService`) e as faixas anuais do Business (`BusinessPricing`). O Nexus calcula o valor e o
informa à assinatura; como o Asaas não faz proporcional, uma mudança no time vale a partir da
cobrança seguinte.

## O que o plano controla

| | Starter | Pro / Business |
|---|---|---|
| Membros | até 5 | sem limite |
| Workspaces próprios | 1 | sem limite |
| Sprints, Gantt e burndown | não | sim |
| Suporte prioritário | não | sim |

Definido em `PlanCapabilities`.
`Plans:EnforceLimits` liga a aplicação dos limites; `Plans:UnlimitedAccounts` lista contas que não
têm limite nenhum (uso interno).

## Cancelamento e inadimplência

- **Cancelar** acontece em "Plano e cobrança", no próprio Nexus: a assinatura é removida do Asaas
  (cobranças em aberto somem, as pagas ficam) e o workspace continua Pro até a data paga e depois
  volta ao Starter sozinho, sem job (`WorkspaceSubscription.EffectivePlan`). Nada é apagado.
- **Fatura vencida** (`PAYMENT_OVERDUE`): o workspace aparece "em atraso" e continua Pro por mais
  **7 dias depois do mês pago**; pagou, volta ao Pro pelo mês da fatura; não pagou, cai para o
  Starter até pagar.
- **Sandbox**: conta separada em `sandbox.asaas.com`, com a própria chave; o painel simula o
  pagamento de uma fatura. Para receber o webhook localmente, use um túnel (ngrok, Cloudflare).

## Business: do pedido à chave

1. Administrador da instância abre **Pedidos Business** (menu da conta) e informa empresa, CNPJ,
   contato, faixa e data de início.
2. O Nexus cria o cliente e a assinatura anual no Asaas e manda a fatura por e-mail ao contato.
3. Pagamento confirmado: a chave `NXL-...` é assinada na instância da Aamora (`License__PrivateKey`)
   e vai por e-mail ao contato, com o link da [instalação](../self-hosted/instalacao.md). A
   renovação anual repete o passo com uma chave nova.
4. O token de leitura do registro de imagens continua emitido à mão pela equipe da Aamora.
