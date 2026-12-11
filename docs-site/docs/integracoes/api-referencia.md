# Referência da API de Integração

Todas as rotas abaixo ficam em `https://nexus.aamora.com.br/api/v1`, exigem
`Authorization: Bearer <chave>` e respondem JSON. Os erros comuns a todas (`401`, `403`, `429`)
estão em [API de Integração](api.md#respostas-de-erro). A fonte da verdade é a especificação gerada
pelo app em [`/openapi/v1.json`](https://nexus.aamora.com.br/openapi/v1.json), que também pode ser
navegada em [Especificação OpenAPI](../api/index.md).

Os exemplos usam duas variáveis de shell, como nas [Receitas](api-receitas.md):

```bash
NEXUS=https://nexus.aamora.com.br
KEY=nxk_sua_chave
```

## Rotas

| Método | Rota | O que faz |
|---|---|---|
| <span class="nx-verb nx-verb--get">GET</span> | [`/workspace`](#get-workspace) | Dados do workspace da chave |
| <span class="nx-verb nx-verb--get">GET</span> | [`/lists`](#get-lists) | Spaces, listas e os status de cada lista |
| <span class="nx-verb nx-verb--get">GET</span> | [`/members`](#get-members) | Membros do workspace |
| <span class="nx-verb nx-verb--get">GET</span> | [`/spaces`](#get-spaces) | Spaces, na ordem da barra lateral |
| <span class="nx-verb nx-verb--post">POST</span> | [`/spaces`](#post-spaces) | Cria um space (Owner/Admin) |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/spaces/{id}`](#patch-space) | Renomeia ou reordena um space (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/spaces/{id}?confirm=true`](#delete-space) | Exclui um space vazio (Owner/Admin) |
| <span class="nx-verb nx-verb--post">POST</span> | [`/lists`](#post-lists) | Cria uma lista (Owner/Admin) |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/lists/{id}`](#patch-list) | Renomeia ou reordena uma lista (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/lists/{id}?confirm=true`](#delete-list) | Exclui uma lista vazia (Owner/Admin) |
| <span class="nx-verb nx-verb--post">POST</span> | [`/lists/{id}/statuses`](#post-status) | Cria uma coluna de status |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/statuses/{id}`](#patch-status) | Edita uma coluna de status |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/statuses/{id}`](#delete-status) | Exclui uma coluna de status |
| <span class="nx-verb nx-verb--get">GET</span> | [`/lists/{id}/transitions`](#get-transitions) | Regras de transição da lista |
| <span class="nx-verb nx-verb--put">PUT</span> | [`/lists/{id}/transitions`](#put-transitions) | Troca as regras de transição (Owner/Admin) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/lists/{id}/labels`](#get-labels) | Etiquetas de uma lista |
| <span class="nx-verb nx-verb--post">POST</span> | [`/lists/{id}/labels`](#post-labels) | Cria uma etiqueta (Owner/Admin) |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/labels/{id}`](#patch-label) | Edita uma etiqueta (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/labels/{id}?confirm=true`](#delete-label) | Exclui uma etiqueta (Owner/Admin) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/tasks/{idOrCode}/labels`](#get-task-labels) | Etiquetas de uma tarefa |
| <span class="nx-verb nx-verb--put">PUT</span> | [`/tasks/{idOrCode}/labels`](#put-task-labels) | Troca as etiquetas de uma tarefa |
| <span class="nx-verb nx-verb--get">GET</span> | [`/lists/{id}/custom-fields`](#get-custom-fields) | Campos personalizados de uma lista |
| <span class="nx-verb nx-verb--post">POST</span> | [`/lists/{id}/custom-fields`](#post-custom-fields) | Cria um campo (Owner/Admin) |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/custom-fields/{id}`](#patch-custom-field) | Edita um campo (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/custom-fields/{id}?confirm=true`](#delete-custom-field) | Exclui um campo (Owner/Admin) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/tasks/{idOrCode}/custom-fields`](#get-task-custom-fields) | Campos de uma tarefa, com os valores |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/tasks/{idOrCode}/custom-fields`](#patch-task-custom-fields) | Preenche campos de uma tarefa |
| <span class="nx-verb nx-verb--get">GET</span> | [`/lists/{id}/sprints`](#get-sprints) | Sprints de uma lista |
| <span class="nx-verb nx-verb--post">POST</span> | [`/lists/{id}/sprints`](#post-sprints) | Cria uma sprint |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/sprints/{id}`](#patch-sprint) | Edita uma sprint |
| <span class="nx-verb nx-verb--post">POST</span> | [`/sprints/{id}/start`](#start-sprint) | Inicia uma sprint |
| <span class="nx-verb nx-verb--post">POST</span> | [`/sprints/{id}/complete`](#complete-sprint) | Encerra a sprint ativa |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/sprints/{id}?confirm=true`](#delete-sprint) | Exclui uma sprint |
| <span class="nx-verb nx-verb--put">PUT</span> | [`/tasks/{idOrCode}/sprint`](#put-task-sprint) | Põe a tarefa numa sprint ou no backlog |
| <span class="nx-verb nx-verb--get">GET</span> | [`/docs`](#get-docs) | Documentos do workspace |
| <span class="nx-verb nx-verb--get">GET</span> | [`/docs/{id}`](#get-doc) | Lê um documento |
| <span class="nx-verb nx-verb--post">POST</span> | [`/docs`](#post-docs) | Cria uma página de texto |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/docs/{id}`](#patch-doc) | Edita um documento |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/docs/{id}?confirm=true`](#delete-doc) | Exclui um documento |
| <span class="nx-verb nx-verb--get">GET</span> | [`/webhooks`](#get-webhooks) | Webhooks de saída (Owner/Admin) |
| <span class="nx-verb nx-verb--post">POST</span> | [`/webhooks`](#post-webhooks) | Cadastra um webhook (Owner/Admin) |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/webhooks/{id}`](#patch-webhook) | Pausa ou reativa (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/webhooks/{id}?confirm=true`](#delete-webhook) | Exclui um webhook (Owner/Admin) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/webhooks/{id}/deliveries`](#get-webhook-deliveries) | Últimas entregas (Owner/Admin) |
| <span class="nx-verb nx-verb--post">POST</span> | [`/webhooks/{id}/test`](#post-webhook-test) | Envia um ping de teste (Owner/Admin) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/tasks/{idOrCode}/attachments`](#get-attachments) | Anexos de uma tarefa |
| <span class="nx-verb nx-verb--post">POST</span> | [`/tasks/{idOrCode}/attachments`](#post-attachments) | Anexa um arquivo (multipart) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/attachments/{id}/content`](#get-attachment-content) | Baixa um anexo |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/attachments/{id}?confirm=true`](#delete-attachment) | Exclui um anexo |
| <span class="nx-verb nx-verb--get">GET</span> | [`/invites`](#get-invites) | Convites pendentes (Owner/Admin) |
| <span class="nx-verb nx-verb--post">POST</span> | [`/invites`](#post-invites) | Convida uma pessoa (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/invites/{id}`](#delete-invite) | Cancela um convite (Owner/Admin) |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/members/{userId}`](#patch-member) | Troca o papel de um membro (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/members/{userId}?confirm=true`](#delete-member) | Remove um membro (Owner/Admin) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/tasks`](#get-tasks) | Lista tarefas, paginada, com filtros |
| <span class="nx-verb nx-verb--get">GET</span> | [`/tasks/{idOrCode}`](#get-task) | Uma tarefa pelo id ou pelo código |
| <span class="nx-verb nx-verb--post">POST</span> | [`/tasks`](#post-tasks) | Cria uma tarefa |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/tasks/{idOrCode}`](#patch-task) | Atualiza parte de uma tarefa |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/tasks/{idOrCode}?confirm=true`](#delete-task) | Exclui uma tarefa (vai para a lixeira) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/trash`](#get-trash) | Tarefas na lixeira |
| <span class="nx-verb nx-verb--post">POST</span> | [`/tasks/{idOrCode}/restore`](#post-restore) | Restaura uma tarefa da lixeira |
| <span class="nx-verb nx-verb--get">GET</span> | [`/time-entries`](#get-time-entries) | Lista lançamentos de horas |
| <span class="nx-verb nx-verb--post">POST</span> | [`/time-entries`](#post-time-entries) | Registra horas de um membro |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/time-entries/{id}`](#patch-time-entry) | Edita um lançamento |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/time-entries/{id}?confirm=true`](#delete-time-entry) | Exclui um lançamento |
| <span class="nx-verb nx-verb--get">GET</span> | [`/checkins`](#get-checkins) | Lista os check-ins semanais |
| <span class="nx-verb nx-verb--post">POST</span> | [`/checkins`](#post-checkins) | Registra ou atualiza o check-in de uma semana |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/checkins/{id}`](#patch-checkin) | Edita um check-in (Owner/Admin) |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/checkins/{id}?confirm=true`](#delete-checkin) | Exclui um check-in (Owner/Admin) |
| <span class="nx-verb nx-verb--get">GET</span> | [`/tasks/{idOrCode}/comments`](#get-comments) | Comentários de uma tarefa |
| <span class="nx-verb nx-verb--post">POST</span> | [`/tasks/{idOrCode}/comments`](#post-comments) | Comenta numa tarefa |
| <span class="nx-verb nx-verb--patch">PATCH</span> | [`/comments/{id}`](#patch-comment) | Edita um comentário |
| <span class="nx-verb nx-verb--delete">DELETE</span> | [`/comments/{id}`](#delete-comment) | Exclui um comentário |

As rotas `POST`, `PATCH` e `DELETE` (inclusive `restore`) exigem uma chave de **leitura e escrita**. Com uma chave só de leitura,
respondem `403`.

## Workspace, listas e membros

### <span class="nx-verb nx-verb--get">GET</span> `/workspace` { #get-workspace }

Dados do workspace ao qual a chave dá acesso.

=== "Requisição"

    ```bash
    curl -s $NEXUS/api/v1/workspace -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    ```json
    { "id": "...", "name": "Acme", "slug": "acme", "isArchived": false }
    ```

### <span class="nx-verb nx-verb--get">GET</span> `/lists` { #get-lists }

Spaces, listas e os status de cada lista. É aqui que se descobre o `taskListId` para criar tarefas
e os `statusId` para filtrar ou mover. Os status vêm na ordem das colunas do quadro.

=== "Requisição"

    ```bash
    curl -s $NEXUS/api/v1/lists -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    ```json
    [
      {
        "id": "...",
        "name": "Operações",
        "lists": [
          {
            "id": "4f1c...",
            "name": "Pedidos",
            "statuses": [
              { "id": "...", "name": "A fazer",  "category": "ToDo",       "isDefault": true },
              { "id": "...", "name": "Fazendo",  "category": "InProgress", "isDefault": false },
              { "id": "...", "name": "Feito",    "category": "Done",       "isDefault": false }
            ]
          }
        ]
      }
    ]
    ```

### <span class="nx-verb nx-verb--get">GET</span> `/members` { #get-members }

Membros do workspace. O `id` é o que vai em `assigneeId` (tarefas) e em `userId` (horas).
`role` é `Owner`, `Admin` ou `Member`.

=== "Requisição"

    ```bash
    curl -s $NEXUS/api/v1/members -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    ```json
    [
      { "id": "...", "name": "Ana Souza", "email": "ana@acme.com.br", "role": "Owner" },
      { "id": "...", "name": "Bruno Lima", "email": "bruno@acme.com.br", "role": "Member" }
    ]
    ```

## Spaces

Criar, editar e excluir space é de Owner ou Admin, como na tela: a chave precisa ser de leitura e
escrita e quem a gerou precisa continuar Owner ou Admin do workspace. Senão, `403`.

### <span class="nx-verb nx-verb--get">GET</span> `/spaces` { #get-spaces }

```json
[ { "id": "...", "name": "Operações", "sortOrder": 0 } ]
```

As listas e os status de cada space vêm em [`/lists`](#get-lists).

### <span class="nx-verb nx-verb--post">POST</span> `/spaces` { #post-spaces }

| Campo | Obrigatório | Regras |
|---|---|---|
| `name` | sim | Até 200 caracteres |

O space entra no fim da ordem. Resposta `201` com o space criado; a criação vai para o log de
auditoria com a chave como autora.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | O space criado |
| <span class="nx-status nx-status--client">400</span> | `name` vazio ou longo demais, em `errors.name` |
| <span class="nx-status nx-status--client">403</span> | Chave só de leitura, ou quem gerou a chave não é Owner/Admin |

### <span class="nx-verb nx-verb--patch">PATCH</span> `/spaces/{id}` { #patch-space }

| Campo | Regras |
|---|---|
| `name` | Até 200 caracteres |
| `sortOrder` | Número; menor aparece primeiro |

Campo ausente não muda. Respostas: `200` com o space, `400`, `403` ou `404`.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/spaces/{id}?confirm=true` { #delete-space }

Exclui o space e as listas dele, **só se não houver tarefas ativas**: antes, exclua as tarefas
(elas vão para a lixeira) ou mova-as para outro space. As tarefas desse space que estão na lixeira
são apagadas de vez junto, com comentários e anexos.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">204</span> | Excluído |
| <span class="nx-status nx-status--client">400</span> | Faltou `confirm=true` |
| <span class="nx-status nx-status--client">403</span> | Chave só de leitura, ou quem gerou a chave não é Owner/Admin |
| <span class="nx-status nx-status--client">404</span> | Space não existe neste workspace |
| <span class="nx-status nx-status--client">409</span> | O space ainda tem tarefas ativas; `detail` diz quantas |

## Listas, colunas e transições

Criar, editar e excluir **lista** e trocar as **regras de transição** é de Owner ou Admin, como na
tela de fluxo de status. Criar, editar e excluir **coluna** vale para qualquer chave de leitura e
escrita, como no quadro, onde qualquer membro cria coluna.

Regras que protegem as tarefas, iguais às da tela:

- A lista tem sempre exatamente uma coluna padrão (onde nasce a tarefa sem `statusId`).
- Coluna com tarefas ativas não é excluída nem muda de `category`: mova as tarefas antes (`409`).
- A coluna padrão não é excluída; marque outra como padrão antes.
- Lista só é excluída sem tarefas ativas. As tarefas dela que estão na lixeira são apagadas de vez junto.
- Ao excluir uma coluna, as tarefas dela que estão na lixeira passam para a coluna padrão, e as
  regras de transição com a coluna saem junto.

### <span class="nx-verb nx-verb--post">POST</span> `/lists` { #post-lists }

| Campo | Obrigatório | Regras |
|---|---|---|
| `spaceId` | sim | Space do workspace (veja [`/spaces`](#get-spaces)) |
| `name` | sim | Até 200 caracteres |
| `statuses` | não | Colunas na ordem do quadro, até 30, cada uma com `name`, `category`, `color` e `isDefault`. Sem `statuses`: A Fazer (padrão), Em Andamento e Concluído |

=== "Requisição"

    ```bash
    curl -s -X POST $NEXUS/api/v1/lists \
      -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
      -d '{
        "spaceId": "...",
        "name": "Suporte",
        "statuses": [
          { "name": "Triagem", "category": "ToDo", "isDefault": true },
          { "name": "Atendendo", "category": "InProgress", "color": "#3B82F6" },
          { "name": "Resolvido", "category": "Done" }
        ]
      }'
    ```

=== "Resposta 201"

    ```json
    { "id": "...", "spaceId": "...", "name": "Suporte", "sortOrder": 1,
      "statuses": [ { "id": "...", "name": "Triagem", "category": "ToDo", "isDefault": true, "color": "#5B5CEB", "sortOrder": 0 } ] }
    ```

Erros de validação vêm por campo: `name`, `spaceId`, `statuses`, `statuses[1].name`, `statuses[1].color`.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/lists/{id}` { #patch-list }

`name` e `sortOrder` (menor aparece primeiro no space). Campo ausente não muda. Respostas `200`, `400`, `403` ou `404`.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/lists/{id}?confirm=true` { #delete-list }

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">204</span> | Excluída |
| <span class="nx-status nx-status--client">400</span> | Faltou `confirm=true` |
| <span class="nx-status nx-status--client">403</span> | Chave só de leitura, ou quem gerou a chave não é Owner/Admin |
| <span class="nx-status nx-status--client">404</span> | Lista não existe neste workspace |
| <span class="nx-status nx-status--client">409</span> | A lista ainda tem tarefas ativas |

### <span class="nx-verb nx-verb--post">POST</span> `/lists/{id}/statuses` { #post-status }

| Campo | Obrigatório | Regras |
|---|---|---|
| `name` | sim | Até 100 caracteres |
| `category` | não | `ToDo` (padrão), `InProgress` ou `Done`. `Done` é o que conta como concluída nos relatórios |
| `color` | não | `#RRGGBB` |
| `isDefault` | não | `true` torna esta a coluna padrão (a anterior deixa de ser) |
| `sortOrder` | não | Posição; sem ela, a coluna entra no fim |

Resposta `201` com a coluna: `{ "id", "name", "category", "isDefault", "color", "sortOrder" }`.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/statuses/{id}` { #patch-status }

Mesmos campos, todos opcionais. `category` só muda em coluna sem tarefas ativas (`409`). Para trocar
a coluna padrão, mande `isDefault: true` na nova; `isDefault: false` na atual responde `400`.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/statuses/{id}` { #delete-status }

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">204</span> | Excluída |
| <span class="nx-status nx-status--client">400</span> | É a coluna padrão da lista |
| <span class="nx-status nx-status--client">404</span> | Coluna não existe neste workspace |
| <span class="nx-status nx-status--client">409</span> | A coluna ainda tem tarefas ativas |

### <span class="nx-verb nx-verb--get">GET</span> `/lists/{id}/transitions` { #get-transitions }

```json
[ { "id": "...", "fromStatusId": "...", "fromStatusName": "A Fazer", "toStatusId": "...", "toStatusName": "Em Andamento" } ]
```

Lista vazia: qualquer mudança de status é permitida. Com regras, só os pares listados; o
[`PATCH /tasks`](#patch-task) e o quadro respeitam.

### <span class="nx-verb nx-verb--put">PUT</span> `/lists/{id}/transitions` { #put-transitions }

Substitui **todas** as regras da lista. Mande a lista completa; `[]` libera qualquer mudança.

```bash
curl -s -X PUT $NEXUS/api/v1/lists/$LIST/transitions \
  -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
  -d '{ "transitions": [ { "fromStatusId": "...", "toStatusId": "..." } ] }'
```

Os dois status de cada par precisam ser desta lista e diferentes entre si (erro em
`transitions[n]`). Pares repetidos são ignorados. Até 500 regras por lista.

## Etiquetas

No Nexus a etiqueta é **da lista**: só vale para as tarefas dela. Criar, editar e excluir é de
Owner ou Admin, como na tela de etiquetas; aplicar numa tarefa vale para qualquer chave de
leitura e escrita, como no painel da tarefa.

### <span class="nx-verb nx-verb--get">GET</span> `/lists/{id}/labels` { #get-labels }

```json
[ { "id": "...", "listId": "...", "name": "Bug", "description": "Defeito em produção", "color": "#EB5A46", "sortOrder": 0 } ]
```

### <span class="nx-verb nx-verb--post">POST</span> `/lists/{id}/labels` { #post-labels }

| Campo | Obrigatório | Regras |
|---|---|---|
| `name` | sim | Até 50 caracteres |
| `color` | sim | `#RRGGBB` |
| `description` | não | Até 200 caracteres |
| `sortOrder` | não | Posição; sem ela, entra no fim |

Até 100 etiquetas por lista. Resposta `201` com a etiqueta.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/labels/{id}` { #patch-label }

Mesmos campos, todos opcionais; `description: ""` limpa.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/labels/{id}?confirm=true` { #delete-label }

A etiqueta sai de todas as tarefas que a usam. Sem `confirm=true`, `400`.

### <span class="nx-verb nx-verb--get">GET</span> `/tasks/{idOrCode}/labels` { #get-task-labels }

As etiquetas da tarefa, no mesmo formato de [`/lists/{id}/labels`](#get-labels).

### <span class="nx-verb nx-verb--put">PUT</span> `/tasks/{idOrCode}/labels` { #put-task-labels }

Substitui **todas** as etiquetas da tarefa. `[]` tira todas. Todas precisam ser da lista da tarefa
(senão `400` em `labelIds`); até 20 por tarefa. A tarefa ganha `updatedAtUtc` novo, então uma
sincronização com `updatedSince` percebe a mudança.

```bash
curl -s -X PUT $NEXUS/api/v1/tasks/TASK-12/labels \
  -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
  -d '{ "labelIds": ["...", "..."] }'
```

## Campos personalizados

Como a etiqueta, o campo é **da lista**. Criar, editar e excluir é de Owner ou Admin, como na tela
de campos; preencher numa tarefa vale para qualquer chave de leitura e escrita.

### <span class="nx-verb nx-verb--get">GET</span> `/lists/{id}/custom-fields` { #get-custom-fields }

```json
[ { "id": "...", "listId": "...", "name": "Região", "type": "Select", "required": true, "sortOrder": 0,
    "options": [ { "id": "...", "label": "Sul" }, { "id": "...", "label": "Sudeste" } ] } ]
```

### <span class="nx-verb nx-verb--post">POST</span> `/lists/{id}/custom-fields` { #post-custom-fields }

| Campo | Obrigatório | Regras |
|---|---|---|
| `name` | sim | Até 200 caracteres |
| `type` | sim | `Text`, `Number`, `Date` ou `Select`. Não muda depois |
| `required` | não | `true`: a tela exige o campo preenchido ao salvar a tarefa |
| `options` | só `Select` | Rótulos, na ordem, sem repetir; até 100 |

Até 50 campos por lista.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/custom-fields/{id}` { #patch-custom-field }

`name`, `required`, `sortOrder` e, nos campos `Select`, `options` com a **lista completa**:

```json
{ "options": [ { "id": "<id de Sudeste>", "label": "Sudeste e RJ" }, { "label": "Norte" } ] }
```

Opção com `id` é mantida (e renomeada, se o rótulo mudou); sem `id` é criada; a que não vier sai,
e as tarefas que a usavam ficam com o campo vazio.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/custom-fields/{id}?confirm=true` { #delete-custom-field }

Apaga o campo e os valores dele em todas as tarefas. Sem `confirm=true`, `400`.

### <span class="nx-verb nx-verb--get">GET</span> `/tasks/{idOrCode}/custom-fields` { #get-task-custom-fields }

Todos os campos da lista da tarefa, preenchidos ou não:

```json
[ { "fieldId": "...", "name": "Região", "type": "Select", "required": true, "value": "<id da opção>", "optionLabel": "Sul" },
  { "fieldId": "...", "name": "Valor", "type": "Number", "required": false, "value": null, "optionLabel": null } ]
```

### <span class="nx-verb nx-verb--patch">PATCH</span> `/tasks/{idOrCode}/custom-fields` { #patch-task-custom-fields }

Só os campos informados mudam; `null` ou `""` limpa (campo obrigatório não pode ser limpo).

| Tipo | Formato do valor |
|---|---|
| `Text` | Texto, até 2.000 caracteres |
| `Number` | Ponto decimal, sem separador de milhar: `1250.50` |
| `Date` | `yyyy-MM-dd` |
| `Select` | O `id` da opção ou o rótulo (sem diferença de maiúsculas) |

```bash
curl -s -X PATCH $NEXUS/api/v1/tasks/TASK-12/custom-fields \
  -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
  -d '{ "values": { "<id do campo Valor>": "1250.50", "<id do campo Região>": "Sul" } }'
```

Os erros vêm por campo, com o id do campo como chave. A tarefa ganha `updatedAtUtc` novo.

## Sprints

A sprint é **da lista**. Qualquer chave de leitura e escrita planeja, como no backlog, onde
qualquer membro cria sprint e arrasta tarefas.

Ciclo de vida: `Planned` → `Active` → `Completed`. Só uma sprint ativa por lista.

### <span class="nx-verb nx-verb--get">GET</span> `/lists/{id}/sprints` { #get-sprints }

As planejadas e a ativa; `?includeCompleted=true` traz as encerradas.

```json
[ { "id": "...", "listId": "...", "name": "Sprint 12", "goal": "Fechar o módulo de pedidos",
    "startDate": "2026-12-14", "endDate": "2026-12-28", "status": "Active",
    "createdAtUtc": "...", "startedAtUtc": "...", "completedAtUtc": null } ]
```

### <span class="nx-verb nx-verb--post">POST</span> `/lists/{id}/sprints` { #post-sprints }

| Campo | Obrigatório | Regras |
|---|---|---|
| `name` | sim | Até 200 caracteres |
| `startDate`, `endDate` | sim | `yyyy-MM-dd`; término depois do início |
| `goal` | não | Até 1.000 caracteres |

A sprint nasce `Planned`.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/sprints/{id}` { #patch-sprint }

Mesmos campos, opcionais; `goal: ""` limpa. Sprint encerrada não é editada (`400`).

### <span class="nx-verb nx-verb--post">POST</span> `/sprints/{id}/start` { #start-sprint }

Só sprint `Planned`. Se a lista já tem uma ativa, `400`. Grava o ponto zero do burndown.

### <span class="nx-verb nx-verb--post">POST</span> `/sprints/{id}/complete` { #complete-sprint }

Só a ativa. As tarefas que não estão numa coluna `Done` voltam ao backlog; as concluídas ficam
na sprint, para o histórico.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/sprints/{id}?confirm=true` { #delete-sprint }

Sprint planejada ou encerrada (a ativa, encerre antes). As tarefas dela voltam ao backlog e o
burndown é apagado.

### <span class="nx-verb nx-verb--put">PUT</span> `/tasks/{idOrCode}/sprint` { #put-task-sprint }

```json
{ "sprintId": "..." }
```

Uma sprint não encerrada da lista da tarefa; `null` devolve ao backlog. A tarefa entra no fim e
ganha `updatedAtUtc` novo. Resposta: `{ "taskId", "code", "sprintId" }`.

## Documentos

Os documentos do workspace: páginas de texto, planilhas e arquivos importados. Pela API, o
texto entra e sai como **texto puro**, uma linha por parágrafo; a formatação feita na tela
(negrito, listas, títulos) não vem na leitura e é substituída numa gravação de `content`.

A gravação passa pelo mesmo mecanismo da edição colaborativa: quem está com o documento aberto
na tela recebe a mudança na hora, sem recarregar.

### <span class="nx-verb nx-verb--get">GET</span> `/docs` { #get-docs }

```json
[ { "id": "...", "title": "Ata da reunião", "type": "Text", "createdBy": { "id": "...", "name": "Ana Souza", "email": "..." },
    "createdAtUtc": "...", "updatedAtUtc": "..." } ]
```

`type`: `Text`, `Spreadsheet` ou `File`. Até 500, do alterado mais recentemente para o mais antigo.

### <span class="nx-verb nx-verb--get">GET</span> `/docs/{id}` { #get-doc }

Os mesmos campos, mais `content` (texto puro; `null` em planilhas e arquivos), `fileName` e
`fileSizeBytes` (só arquivos) e `revision` (quantas alterações a página já teve).

### <span class="nx-verb nx-verb--post">POST</span> `/docs` { #post-docs }

| Campo | Obrigatório | Regras |
|---|---|---|
| `title` | sim | Até 200 caracteres |
| `content` | não | Texto puro, até 200.000 caracteres |

Cria uma página de texto, em nome de quem gerou a chave.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/docs/{id}` { #patch-doc }

`title` em qualquer documento. `content` só em página de texto, e **substitui o texto inteiro**:
leia com `GET` antes e mande o texto completo. Se alguém editar na tela ao mesmo tempo, a
alteração da API entra depois da dela, como uma edição a mais.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/docs/{id}?confirm=true` { #delete-doc }

Exclusão definitiva. A chave exclui os documentos de quem a gerou; os de outras pessoas, só se
quem gerou a chave for Owner ou Admin (`403` nos outros casos). Mensagens de chat que citavam o
documento perdem o link.

## Webhooks

O mesmo cadastro da aba **Configurações → Integrações**, para montar uma integração sem abrir a
tela. Como lá, tudo é de Owner ou Admin, **inclusive listar** (a lista mostra para onde os dados
do workspace vão): chave de leitura e escrita gerada por quem ainda é Owner ou Admin. O que cada
evento traz e como validar a assinatura está em [Webhooks de saída](webhooks.md).

### <span class="nx-verb nx-verb--get">GET</span> `/webhooks` { #get-webhooks }

```json
[ { "id": "...", "name": "ERP", "url": "https://erp.acme.com.br/nexus", "events": ["task.created", "task.deleted"],
    "isActive": true, "pausedAtUtc": null, "consecutiveFailures": 0, "createdAtUtc": "...", "lastDeliveryAtUtc": "..." } ]
```

### <span class="nx-verb nx-verb--post">POST</span> `/webhooks` { #post-webhooks }

| Campo | Obrigatório | Regras |
|---|---|---|
| `name` | sim | Até 80 caracteres |
| `url` | sim | `https`, endereço público (nada de `localhost` ou rede interna), até 500 caracteres |
| `events` | sim | Pelo menos um: `task.created`, `task.updated`, `task.status_changed`, `task.assignee_changed`, `task.deleted`, `task.restored`, `comment.created`, `comment.updated`, `comment.deleted` |

=== "Resposta 201"

    ```json
    { "webhook": { "id": "...", "name": "ERP", "...": "..." }, "secret": "whsec_..." }
    ```

    **O `secret` só aparece nesta resposta.** Guarde no sistema que recebe; o Nexus guarda cifrado e
    não mostra de novo.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | Cadastrado |
| <span class="nx-status nx-status--client">400</span> | Nome, URL ou eventos inválidos (`errors[""]` ou `errors.events`) |
| <span class="nx-status nx-status--client">403</span> | Chave sem poder de Owner/Admin |
| <span class="nx-status nx-status--client">409</span> | O workspace já tem 10 webhooks |

### <span class="nx-verb nx-verb--patch">PATCH</span> `/webhooks/{id}` { #patch-webhook }

```json
{ "isActive": false }
```

`false` pausa; `true` reativa e zera as falhas seguidas (o Nexus pausa sozinho depois de 50).

### <span class="nx-verb nx-verb--delete">DELETE</span> `/webhooks/{id}?confirm=true` { #delete-webhook }

Exclui o webhook; as entregas pendentes não saem mais. Para só parar por um tempo, prefira o
`PATCH` com `isActive: false`.

### <span class="nx-verb nx-verb--get">GET</span> `/webhooks/{id}/deliveries` { #get-webhook-deliveries }

As 20 entregas mais recentes: `eventType`, `status` (`Pending`, `Delivered`, `Failed`), `attempts`,
`responseStatusCode` e o começo da resposta em `responseSummary`.

### <span class="nx-verb nx-verb--post">POST</span> `/webhooks/{id}/test` { #post-webhook-test }

Enfileira um evento `ping`. Resposta `202`; o resultado aparece em `/deliveries` em alguns segundos.

## Anexos

### <span class="nx-verb nx-verb--get">GET</span> `/tasks/{idOrCode}/attachments` { #get-attachments }

```json
[ { "id": "...", "taskId": "...", "fileName": "nota-fiscal.pdf", "contentType": "application/pdf", "sizeBytes": 183044,
    "uploadedBy": { "id": "...", "name": "Ana Souza", "email": "..." }, "uploadedAtUtc": "...",
    "contentUrl": "/api/v1/attachments/.../content" } ]
```

### <span class="nx-verb nx-verb--post">POST</span> `/tasks/{idOrCode}/attachments` { #post-attachments }

`multipart/form-data`, com o arquivo no campo `file`. O anexo fica em nome de quem gerou a chave.

```bash
curl -s -X POST $NEXUS/api/v1/tasks/TASK-12/attachments \
  -H "Authorization: Bearer $KEY" \
  -F "file=@nota-fiscal.pdf;type=application/pdf"
```

| Regra | |
|---|---|
| Tamanho | Conforme o plano: Pro 25 MB, Business 100 MB (configuráveis no self-hosted). Pela tela, 10 MB |
| Tipos | PNG, JPEG, WebP, GIF, PDF, texto, CSV, Word, Excel e ZIP |
| Conteúdo | Os primeiros bytes precisam bater com o tipo declarado: um `.exe` renomeado para `.pdf` é recusado |
| Quantidade | Até 100 anexos por tarefa |

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | O anexo criado |
| <span class="nx-status nx-status--client">400</span> | Sem arquivo, tipo não permitido ou conteúdo que não bate com o tipo (`errors.file`) |
| <span class="nx-status nx-status--client">404</span> | Tarefa não existe neste workspace |
| <span class="nx-status nx-status--client">413</span> | Passa do limite do plano; `detail` diz qual é |

### <span class="nx-verb nx-verb--get">GET</span> `/attachments/{id}/content` { #get-attachment-content }

O arquivo, sempre como download (`Content-Disposition: attachment`), com o tipo e o nome originais.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/attachments/{id}?confirm=true` { #delete-attachment }

O arquivo é apagado de vez. A chave exclui os anexos enviados por quem a gerou; os de outras
pessoas, só se quem gerou a chave for Owner ou Admin (`403` nos outros casos).

## Membros e convites

Tudo aqui é de Owner ou Admin, e com regras **mais estreitas que as da tela**, para que uma chave
vazada não consiga tomar o workspace:

- convite e troca de papel só para `Member` ou `Admin`; nunca `Owner`;
- o papel de um Owner não muda, e um Owner não é removido, pela API (isso continua na tela);
- a chave não remove quem a gerou.

A lista de membros é a de sempre, em [`GET /members`](#get-members). Tudo vai para o log de
auditoria com a chave como autora.

### <span class="nx-verb nx-verb--get">GET</span> `/invites` { #get-invites }

```json
[ { "id": "...", "email": "nova@acme.com.br", "role": "Member", "createdAtUtc": "...", "expiresAtUtc": "...", "expired": false } ]
```

Inclui os expirados, que podem ser reenviados convidando o mesmo e-mail de novo.

### <span class="nx-verb nx-verb--post">POST</span> `/invites` { #post-invites }

| Campo | Obrigatório | Regras |
|---|---|---|
| `email` | sim | E-mail de quem vai entrar |
| `role` | não | `Member` (padrão) ou `Admin` |

O Nexus manda o e-mail com o link de aceite (válido por 7 dias); **ninguém entra sem aceitar**.
Convidar de novo um e-mail com convite pendente reenvia o mesmo convite.

=== "Resposta 201"

    ```json
    { "invite": { "id": "...", "email": "nova@acme.com.br", "role": "Member", "...": "..." }, "emailSent": true }
    ```

    `emailSent: false` quer dizer que o convite foi gravado mas o e-mail não saiu: avise a pessoa
    por outro canal.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | Convite enviado |
| <span class="nx-status nx-status--client">400</span> | E-mail inválido, a pessoa já é membro, ou `role: Owner` |
| <span class="nx-status nx-status--client">403</span> | Chave sem poder de Owner/Admin |
| <span class="nx-status nx-status--client">409</span> | O plano não tem mais lugar (convites pendentes contam) |

### <span class="nx-verb nx-verb--delete">DELETE</span> `/invites/{id}` { #delete-invite }

Cancela um convite pendente; o link enviado deixa de funcionar.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/members/{userId}` { #patch-member }

```json
{ "role": "Admin" }
```

`Member` ou `Admin`. O `userId` é o `id` de [`/members`](#get-members). Num Owner, `403`.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/members/{userId}?confirm=true` { #delete-member }

A pessoa perde o acesso ao workspace; as tarefas atribuídas a ela continuam existindo. Owners e
quem gerou a chave não são removidos pela API (`403`).

## Tarefas

### <span class="nx-verb nx-verb--get">GET</span> `/tasks` { #get-tasks }

Lista tarefas do workspace, paginada, em ordem crescente de `number`.

| Parâmetro | Tipo | Padrão | O que faz |
|---|---|---|---|
| `listId` | GUID | — | Só tarefas dessa lista |
| `statusId` | GUID | — | Só tarefas nesse status |
| `assigneeId` | texto | — | Só tarefas desse responsável |
| `updatedSince` | data ISO | — | Tarefas criadas ou alteradas a partir desse instante (compara `updatedAtUtc`, ou `createdAtUtc` quando nunca editada) |
| `page` | inteiro | 1 | Página, a partir de 1 |
| `pageSize` | inteiro | 50 | Itens por página, **máximo 100** |

=== "Requisição"

    ```bash
    curl -s "$NEXUS/api/v1/tasks?listId=4f1c...&pageSize=100" \
      -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    ```json
    { "items": [ { "...": "tarefa" } ], "page": 1, "pageSize": 50, "total": 137 }
    ```

    Cada item tem o formato do objeto [Tarefa](#tarefa).

### <span class="nx-verb nx-verb--get">GET</span> `/tasks/{idOrCode}` { #get-task }

Uma tarefa pelo `id` ou pelo código (`TASK-12`; só o número, `12`, também vale).

=== "Requisição"

    ```bash
    curl -s $NEXUS/api/v1/tasks/TASK-12 -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    O objeto [Tarefa](#tarefa).

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">200</span> | A tarefa |
| <span class="nx-status nx-status--client">404</span> | Não existe neste workspace (inclusive quando existe em outro) |

### <span class="nx-verb nx-verb--post">POST</span> `/tasks` { #post-tasks }

Cria uma tarefa.

| Campo | Obrigatório | Regras |
|---|---|---|
| `taskListId` | sim | Lista do workspace da chave |
| `title` | sim | Até 500 caracteres; espaços nas pontas são removidos |
| `description` | não | Até 10.000 caracteres |
| `type` | não | Padrão `Task` |
| `priority` | não | Padrão `Medium` |
| `statusId` | não | Status da lista. Sem informar: o status inicial da lista (`isDefault`), ou o primeiro |
| `assigneeId` | não | Membro do workspace |
| `startDateUtc`, `dueDateUtc` | não | Início não pode ser depois do prazo |
| `externalReference` | não | Até 100 caracteres. Se já existir no workspace, responde `409` |

=== "Requisição"

    ```bash
    curl -s -X POST $NEXUS/api/v1/tasks \
      -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
      -d '{
        "taskListId": "4f1c...",
        "title": "Separar pedido 1001",
        "priority": "High",
        "assigneeId": "...",
        "dueDateUtc": "2026-11-21",
        "externalReference": "PEDIDO-1001"
      }'
    ```

=== "Resposta 201"

    O objeto [Tarefa](#tarefa) criado, com `Location: /api/v1/tasks/{id}`.

=== "Resposta 409"

    ```json
    { "message": "...", "task": { "...": "tarefa existente" } }
    ```

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | A tarefa criada. `Location: /api/v1/tasks/{id}` |
| <span class="nx-status nx-status--client">400</span> | [Erro de validação](#erro-de-validacao) |
| <span class="nx-status nx-status--client">409</span> | A `externalReference` já existe; `task` traz a tarefa existente |

O responsável, se informado, recebe a mesma notificação (e o mesmo e-mail) que receberia se alguém
o atribuísse pela tela. A tarefa fica registrada como criada por quem gerou a chave, e a notificação
diz `Integração "<nome da chave>" atribuiu TASK-n ...`.

### <span class="nx-verb nx-verb--patch">PATCH</span> `/tasks/{idOrCode}` { #patch-task }

Atualização parcial. Mande só o que muda.

| Campo | Regras |
|---|---|
| `title` | Mesmas regras do `POST` |
| `description` | `""` limpa |
| `type`, `priority` | |
| `statusId` | Status da mesma lista. Se a lista tem regras de transição, a mudança precisa ser permitida a partir do status atual |
| `assigneeId` | Membro do workspace; `""` tira o responsável |
| `startDateUtc`, `dueDateUtc` | Validados contra o valor que ficar (enviado ou atual) |
| `externalReference` | `""` limpa; se já existir em outra tarefa, `409` |

=== "Requisição"

    ```bash
    curl -s -X PATCH $NEXUS/api/v1/tasks/TASK-12 \
      -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
      -d '{ "statusId": "...", "assigneeId": "" }'
    ```

=== "Resposta 200"

    O objeto [Tarefa](#tarefa) atualizado, com `updatedAtUtc` preenchido.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">200</span> | A tarefa atualizada |
| <span class="nx-status nx-status--client">400</span> | Erro de validação, inclusive transição de status proibida (campo `statusId`) |
| <span class="nx-status nx-status--client">404</span> | Tarefa não existe neste workspace |

### <span class="nx-verb nx-verb--delete">DELETE</span> `/tasks/{idOrCode}?confirm=true` { #delete-task }

Manda a tarefa para a lixeira do workspace. Ela some das telas e da API, e qualquer membro pode
restaurá-la por 30 dias (na tela, aba Lixeira do workspace, ou com [`restore`](#post-restore)).
Depois disso é apagada de vez, com comentários e anexos; as horas lançadas nela ficam, como avulsas.

`confirm=true` na query string é obrigatório, para um script com o id errado não excluir nada por
acidente. A exclusão fica no log de auditoria com a chave como autora e dispara `task.deleted`.

```bash
curl -s -X DELETE "$NEXUS/api/v1/tasks/TASK-12?confirm=true" -H "Authorization: Bearer $KEY"
```

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">204</span> | Foi para a lixeira |
| <span class="nx-status nx-status--client">400</span> | Faltou `confirm=true` |
| <span class="nx-status nx-status--client">404</span> | Tarefa não existe neste workspace (ou já está na lixeira) |

### <span class="nx-verb nx-verb--get">GET</span> `/trash` { #get-trash }

As tarefas na lixeira, da excluída mais recentemente para a mais antiga.

=== "Resposta 200"

    ```json
    [ { "task": { "id": "...", "code": "TASK-12", "title": "Separar pedido 1001", "...": "..." },
        "deletedAtUtc": "2026-12-10T13:00:00Z",
        "deletedBy": "Integração \"ERP\"",
        "purgeAfterUtc": "2027-01-09T13:00:00Z" } ]
    ```

`task` é a [Tarefa](#tarefa) como estava. `purgeAfterUtc` é quando ela será apagada de vez.

### <span class="nx-verb nx-verb--post">POST</span> `/tasks/{idOrCode}/restore` { #post-restore }

Tira a tarefa da lixeira, de volta à mesma lista e ao mesmo status. Dispara `task.restored`. Se,
enquanto ela estava na lixeira, outra tarefa recebeu a mesma `externalReference`, a restaurada volta
sem a referência, para a deduplicação continuar valendo.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">200</span> | A [Tarefa](#tarefa) restaurada |
| <span class="nx-status nx-status--client">404</span> | A tarefa não está na lixeira deste workspace |
| <span class="nx-status nx-status--client">409</span> | Com `task`: outra tarefa já usa a `externalReference`. Sem `task`: a tarefa foi alterada por outra pessoa durante a chamada; leia de novo e repita |

Novo responsável recebe a notificação de atribuição; trocar para o mesmo responsável não notifica.

## Horas

### <span class="nx-verb nx-verb--get">GET</span> `/time-entries` { #get-time-entries }

Lançamentos de horas do workspace, do mais recente para o mais antigo.

| Parâmetro | Tipo | Padrão | O que faz |
|---|---|---|---|
| `from` | data | 1º dia do mês atual | Início do período (inclusive) |
| `to` | data | Último dia do mês de `from` | Fim do período (inclusive) |
| `userId` | texto | — | Só as horas dessa pessoa |
| `taskId` | GUID | — | Só as horas dessa tarefa |
| `contractId` | GUID | — | Só as horas desse contrato |

=== "Requisição"

    ```bash
    curl -s "$NEXUS/api/v1/time-entries?from=2026-11-01&to=2026-11-30" \
      -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    Uma lista de [Lançamento de horas](#lancamento-de-horas).

### <span class="nx-verb nx-verb--post">POST</span> `/time-entries` { #post-time-entries }

Registra horas de um membro. A chave é do workspace, não de uma pessoa, por isso `userId` é
obrigatório.

| Campo | Obrigatório | Regras |
|---|---|---|
| `userId` | sim | Membro do workspace (veja [`GET /members`](#get-members)) |
| `date` | sim | Entre um ano atrás e amanhã |
| `hours` | sim | Mais que zero e até 24 por lançamento; arredondado em duas casas |
| `taskId` | não | Tarefa do workspace |
| `activityId` | não | Atividade do workspace (Desenvolvimento, Reunião…) |
| `contractId` | não | Contrato que recebe as horas. Sem informar: com um contrato ativo, vincula a ele; com dois ou mais, responde `400` pedindo a escolha; sem contrato, fica sem vínculo |
| `comment` | não | Até 500 caracteres |

=== "Requisição"

    ```bash
    curl -s -X POST $NEXUS/api/v1/time-entries \
      -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
      -d '{
        "userId": "...",
        "date": "2026-11-16",
        "hours": 1.5,
        "taskId": "9b2e4c1a-...",
        "comment": "Separação do pedido 1001"
      }'
    ```

=== "Resposta 201"

    O [Lançamento de horas](#lancamento-de-horas) criado, com
    `Location: /api/v1/time-entries/{id}`.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | O lançamento criado |
| <span class="nx-status nx-status--client">400</span> | Sem `userId`, horas ou data fora da regra, tarefa, atividade ou contrato de outro workspace, contrato travado ou encerrado, ou contrato não escolhido quando há mais de um ativo. A mensagem vem em `errors[""]` |
| <span class="nx-status nx-status--client">403</span> | A pessoa não é membro do workspace |

### <span class="nx-verb nx-verb--patch">PATCH</span> `/time-entries/{id}` { #patch-time-entry }

Os mesmos campos do `POST` (menos `userId`), todos opcionais: o que não vier fica como está.
`taskId`, `activityId` e `contractId` com o Guid vazio (`00000000-0000-0000-0000-000000000000`)
desvinculam. As regras de data, horas e contrato são as do `POST`.

A chave edita os lançamentos de quem a gerou; os de outras pessoas, só se quem gerou a chave for
Owner ou Admin (`403` nos outros casos).

### <span class="nx-verb nx-verb--delete">DELETE</span> `/time-entries/{id}?confirm=true` { #delete-time-entry }

Mesma regra do `PATCH`. A exclusão das horas de outra pessoa vai para o log de auditoria, com a
chave como autora.

## Check-in semanal

### <span class="nx-verb nx-verb--get">GET</span> `/checkins` { #get-checkins }

Os check-ins do workspace, do mais recente para o mais antigo, até 26 semanas.

=== "Requisição"

    ```bash
    curl -s $NEXUS/api/v1/checkins -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    Uma lista de [Check-in](#check-in).

### <span class="nx-verb nx-verb--post">POST</span> `/checkins` { #post-checkins }

Registra o check-in da semana da data informada (segunda a domingo). Se a semana já tem check-in,
ele é atualizado, como na tela.

| Campo | Obrigatório | Regras |
|---|---|---|
| `weekDate` | sim | Qualquer dia da semana; não vale semana que ainda não começou |
| `perception` | sim | `OnTrack`, `Frozen`, `OffTrack` ou `AtRisk` |
| `finished`, `inProgress`, `nextSteps` | pelo menos um | O que foi concluído, o que está em andamento e os próximos passos. Até 4.000 caracteres cada |
| `observations` | não | Até 4.000 caracteres |

=== "Requisição"

    ```bash
    curl -s -X POST $NEXUS/api/v1/checkins \
      -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
      -d '{
        "weekDate": "2026-11-17",
        "perception": "OnTrack",
        "finished": "Integração do pedido com o ERP.",
        "nextSteps": "Homologar com o financeiro."
      }'
    ```

=== "Resposta 201"

    O [Check-in](#check-in) criado. Quando a semana já tinha check-in, a resposta é `200` com o
    check-in atualizado.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | Check-in criado para a semana |
| <span class="nx-status nx-status--ok">200</span> | Check-in da semana atualizado |
| <span class="nx-status nx-status--client">400</span> | Semana futura, percepção inválida, texto acima do limite ou nenhum dos três campos principais preenchido. A mensagem vem em `errors[""]` |

## Comentários

Pela API, o comentário fica em nome de quem gerou a chave. Editar e excluir valem só para
comentários dessa mesma conta: o comentário de outra pessoa responde `403`.

### <span class="nx-verb nx-verb--get">GET</span> `/tasks/{idOrCode}/comments` { #get-comments }

Os comentários da tarefa, do mais antigo para o mais recente. Paginado com `page` e `pageSize`
(até 100, padrão 50), como `/tasks`.

=== "Requisição"

    ```bash
    curl -s "$NEXUS/api/v1/tasks/TASK-12/comments?pageSize=100" -H "Authorization: Bearer $KEY"
    ```

=== "Resposta 200"

    ```json
    { "items": [ { "id": "...", "taskId": "...", "content": "Cliente ligou", "author": { "id": "...", "name": "Ana Souza", "email": "ana@acme.com.br" }, "createdAtUtc": "2026-12-10T13:00:00Z", "updatedAtUtc": null } ],
      "page": 1, "pageSize": 100, "total": 1 }
    ```

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">200</span> | Página de [Comentário](#comentario) |
| <span class="nx-status nx-status--client">404</span> | Tarefa não existe neste workspace |

### <span class="nx-verb nx-verb--post">POST</span> `/tasks/{idOrCode}/comments` { #post-comments }

| Campo | Obrigatório | Regras |
|---|---|---|
| `content` | sim | Texto do comentário, até 4.000 caracteres |

=== "Requisição"

    ```bash
    curl -s -X POST $NEXUS/api/v1/tasks/TASK-12/comments \
      -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
      -d '{ "content": "Pedido faturado no ERP." }'
    ```

=== "Resposta 201"

    O [Comentário](#comentario) criado. Dispara o webhook `comment.created`.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">201</span> | Comentário criado |
| <span class="nx-status nx-status--client">400</span> | `content` vazio ou acima do limite, em `errors.content` |
| <span class="nx-status nx-status--client">404</span> | Tarefa não existe neste workspace |

### <span class="nx-verb nx-verb--patch">PATCH</span> `/comments/{id}` { #patch-comment }

Troca o texto. Mesmo corpo do `POST`. Dispara `comment.updated`, com o texto anterior em
`previous.content`.

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">200</span> | O [Comentário](#comentario) editado, com `updatedAtUtc` preenchido |
| <span class="nx-status nx-status--client">400</span> | `content` vazio ou acima do limite |
| <span class="nx-status nx-status--client">403</span> | O comentário é de outra pessoa |
| <span class="nx-status nx-status--client">404</span> | Comentário não existe neste workspace |

### <span class="nx-verb nx-verb--delete">DELETE</span> `/comments/{id}` { #delete-comment }

Exclui o comentário de vez; não há lixeira de comentários. Dispara `comment.deleted`, com o
comentário como estava.

```bash
curl -s -X DELETE $NEXUS/api/v1/comments/$ID -H "Authorization: Bearer $KEY"
```

| Resposta | |
|---|---|
| <span class="nx-status nx-status--ok">204</span> | Excluído |
| <span class="nx-status nx-status--client">403</span> | O comentário é de outra pessoa |
| <span class="nx-status nx-status--client">404</span> | Comentário não existe neste workspace |

### <span class="nx-verb nx-verb--patch">PATCH</span> `/checkins/{id}` { #patch-checkin }

`perception`, `finished`, `inProgress`, `nextSteps` e `observations`, todos opcionais; a semana não
muda. Só Owner ou Admin, como na tela de check-in. As regras são as do `POST`.

### <span class="nx-verb nx-verb--delete">DELETE</span> `/checkins/{id}?confirm=true` { #delete-checkin }

Só Owner ou Admin. Vai para o log de auditoria.

## Objetos

### Tarefa

```json
{
  "id": "9b2e4c1a-...",
  "code": "TASK-12",
  "number": 12,
  "title": "Separar pedido 1001",
  "description": "Cliente pediu entrega até sexta.",
  "type": "Task",
  "priority": "High",
  "status": { "id": "...", "name": "A fazer", "category": "ToDo", "isDefault": true },
  "list": { "id": "4f1c...", "name": "Pedidos" },
  "assignee": { "id": "...", "name": "Ana Souza", "email": "ana@acme.com.br" },
  "startDateUtc": null,
  "dueDateUtc": "2026-11-21T00:00:00Z",
  "externalReference": "PEDIDO-1001",
  "createdAtUtc": "2026-11-16T12:00:00Z",
  "updatedAtUtc": null,
  "url": "https://nexus.aamora.com.br/lists/4f1c.../list"
}
```

| Campo | Tipo | Observação |
|---|---|---|
| `id` | GUID | Imutável |
| `code` / `number` | texto / inteiro | Sequencial por workspace (`TASK-1`, `TASK-2`…), nunca reaproveitado |
| `type` | `Task` `Bug` `Story` `Epic` | |
| `priority` | `Lowest` `Low` `Medium` `High` `Highest` | |
| `status` | objeto | `category` é `ToDo`, `InProgress` ou `Done`; `isDefault` marca o status inicial da lista |
| `assignee` | objeto ou `null` | Membro do workspace |
| `startDateUtc`, `dueDateUtc` | data ISO ou `null` | Sempre UTC |
| `externalReference` | texto (até 100) ou `null` | Id da tarefa no sistema de origem; único por workspace |
| `updatedAtUtc` | data ou `null` | `null` enquanto a tarefa nunca foi editada |
| `url` | texto | Lista da tarefa no Nexus |

### Lançamento de horas

```json
{
  "id": "...",
  "userId": "...",
  "userName": "Ana Souza",
  "taskId": "9b2e4c1a-...",
  "taskCode": "TASK-12",
  "contractId": "...",
  "contractName": "Suporte 2026",
  "activityId": "...",
  "activityName": "Desenvolvimento",
  "date": "2026-11-16T00:00:00Z",
  "hours": 1.5,
  "comment": "Separação do pedido 1001",
  "source": "Manual",
  "createdAtUtc": "2026-11-16T18:00:00Z"
}
```

| Campo | Tipo | Observação |
|---|---|---|
| `taskId`, `contractId`, `activityId` | GUID ou `null` | Com o código ou o nome ao lado (`taskCode`, `contractName`, `activityName`) |
| `date` | data | O dia trabalhado, sem hora |
| `hours` | número | Até duas casas decimais |
| `source` | `Manual` `Timer` | `Timer` quando veio do cronômetro da tela |

### Check-in

```json
{
  "id": "...",
  "weekStartUtc": "2026-11-16T00:00:00Z",
  "perception": "OnTrack",
  "finished": "Integração do pedido com o ERP.",
  "inProgress": "",
  "nextSteps": "Homologar com o financeiro.",
  "observations": "",
  "authorName": "Ana Souza",
  "createdAtUtc": "2026-11-17T12:00:00Z",
  "updatedAtUtc": null
}
```

| Campo | Tipo | Observação |
|---|---|---|
| `weekStartUtc` | data | Segunda-feira da semana |
| `perception` | `OnTrack` `Frozen` `OffTrack` `AtRisk` | Na tela: No planejado, Congelado, Fora do planejado, Sob risco |
| `authorName` | texto ou `null` | Quem registrou; pela API, quem gerou a chave |

### Comentário { #comentario }

| Campo | Tipo | Observação |
|---|---|---|
| `taskId` | id | A tarefa comentada |
| `content` | texto | Até 4.000 caracteres |
| `author` | pessoa ou `null` | Quem escreveu; `null` se a conta foi removida |
| `updatedAtUtc` | data ou `null` | Preenchido quando o comentário foi editado |

### Erro de validação (`400`) { #erro-de-validacao }

`application/problem+json` com `errors`: objeto cujo nome é o campo em camelCase (`title`,
`taskListId`, `statusId`, `assigneeId`, `startDateUtc`, `description`, `externalReference`) e o valor
é uma lista de mensagens em português. Todos os erros vêm de uma vez. Nas rotas de horas e
check-in, a regra violada vem com o nome vazio (`errors[""]`).

## Limites e números

| | |
|---|---|
| Chamadas por minuto, por chave | 120 (resposta `429`) |
| Chaves ativas por workspace | 20 |
| Itens por página | até 100 |
| Título | 500 caracteres |
| Descrição | 10.000 caracteres |
| `externalReference` | 100 caracteres |
| Nome da chave | 80 caracteres |
| Nome do space e da lista | 200 caracteres |
| Nome da coluna de status | 100 caracteres |
| Colunas por lista | 30 |
| Regras de transição por lista | 500 |
| Etiquetas por lista / por tarefa | 100 / 20 |
| Nome da etiqueta | 50 caracteres |
| Campos por lista / opções por campo | 50 / 100 |
| Valor de campo personalizado | 2.000 caracteres |
| Nome / meta da sprint | 200 / 1.000 caracteres |
| Título / texto de documento | 200 / 200.000 caracteres |
| Webhooks por workspace | 10 |
| Anexo pela API | Pro 25 MB, Business 100 MB; até 100 por tarefa |
| Horas por lançamento | até 24 |
| Texto de cada campo do check-in | 4.000 caracteres |
| Comentário | 4.000 caracteres |
