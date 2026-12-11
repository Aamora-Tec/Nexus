# Assistentes de IA (MCP)

!!! abstract ""
    O Nexus expõe um servidor **MCP** (Model Context Protocol) em `https://nexus.aamora.com.br/mcp`.
    Com ele, o Claude, o ChatGPT, o Copilot ou qualquer cliente MCP opera as tarefas de um workspace:
    "cria uma tarefa na lista Pedidos com prazo sexta", "o que está atrasado?", "move a TASK-12 para
    Feito". Issue #67.

## Em um minuto

| | |
|---|---|
| Endereço | `https://nexus.aamora.com.br/mcp` (transporte Streamable HTTP, sem sessão); self-hosted: `https://<seu-nexus>/mcp`, ver [Integrações na sua instalação](../self-hosted/integracoes.md) |
| Autenticação | A mesma chave da [API de Integração](api.md): `Authorization: Bearer nxk_...` |
| Escopo | O workspace da chave. Chave só de leitura: só as ferramentas de consulta |
| Limite | O mesmo da API: 120 chamadas por minuto por chave, contando ferramentas e rotas juntas |
| Planos | Pro e Business |

Tarefas criadas pelo assistente ficam registradas em nome de quem gerou a chave, e a notificação de
atribuição diz `Assistente via "<nome da chave>" atribuiu TASK-n ...`. Os [webhooks de saída](webhooks.md)
disparam normalmente.

## Ferramentas

| Ferramenta | Faz | Precisa de escrita |
|---|---|---|
| `get_workspace` | Nome, slug e situação do workspace da chave | não |
| `list_lists` | Spaces, listas e status (os ids que `create_task` e `update_task` usam) | não |
| `list_members` | Membros, com o id que vai em `assigneeId` | não |
| `list_tasks` | Tarefas paginadas, filtros por lista, status, responsável e `updatedSince` | não |
| `get_task` | Uma tarefa pelo id ou pelo código (`TASK-12`) | não |
| `create_task` | Cria uma tarefa; `externalReference` evita duplicar | sim |
| `update_task` | Atualiza campos; mudança de status respeita o fluxo da lista | sim |
| `create_space` | Cria um space (Owner/Admin) | sim |
| `update_space` | Renomeia ou reordena um space (Owner/Admin) | sim |
| `delete_space` | Exclui um space sem tarefas ativas; exige `confirm: true` (Owner/Admin) | sim |
| `create_list` | Cria uma lista, com as colunas que você quiser (Owner/Admin) | sim |
| `update_list` | Renomeia ou reordena uma lista (Owner/Admin) | sim |
| `delete_list` | Exclui uma lista sem tarefas ativas; exige `confirm: true` (Owner/Admin) | sim |
| `create_status` | Cria uma coluna de status | sim |
| `update_status` | Edita nome, cor, categoria, ordem ou coluna padrão | sim |
| `delete_status` | Exclui uma coluna sem tarefas ativas | sim |
| `list_transitions` | Regras de transição de uma lista | não |
| `set_transitions` | Troca todas as regras de transição (Owner/Admin) | sim |
| `list_labels` | Etiquetas de uma lista | não |
| `create_label` | Cria uma etiqueta (Owner/Admin) | sim |
| `update_label` | Edita uma etiqueta (Owner/Admin) | sim |
| `delete_label` | Exclui uma etiqueta e a tira das tarefas; exige `confirm: true` (Owner/Admin) | sim |
| `get_task_labels` | Etiquetas de uma tarefa | não |
| `set_task_labels` | Troca as etiquetas de uma tarefa | sim |
| `list_custom_fields` | Campos personalizados de uma lista | não |
| `create_custom_field` | Cria um campo (Owner/Admin) | sim |
| `update_custom_field` | Edita nome, obrigatório, ordem e opções (Owner/Admin) | sim |
| `delete_custom_field` | Exclui um campo e os valores dele; exige `confirm: true` (Owner/Admin) | sim |
| `get_task_custom_fields` | Campos de uma tarefa, com os valores | não |
| `set_task_custom_fields` | Preenche campos de uma tarefa | sim |
| `list_sprints` | Sprints de uma lista | não |
| `create_sprint` | Cria uma sprint planejada | sim |
| `update_sprint` | Edita uma sprint não encerrada | sim |
| `start_sprint` | Inicia uma sprint (uma ativa por lista) | sim |
| `complete_sprint` | Encerra a sprint ativa; o que não terminou volta ao backlog | sim |
| `delete_sprint` | Exclui uma sprint planejada ou encerrada; exige `confirm: true` | sim |
| `set_task_sprint` | Põe a tarefa numa sprint ou no backlog | sim |
| `list_docs` | Documentos do workspace | não |
| `get_doc` | Lê um documento, com o texto puro | não |
| `create_doc` | Cria uma página de texto | sim |
| `update_doc` | Renomeia ou substitui o texto de um documento | sim |
| `delete_doc` | Exclui um documento; exige `confirm: true` | sim |
| `list_webhooks` | Webhooks de saída (Owner/Admin) | sim |
| `create_webhook` | Cadastra um webhook; devolve o segredo uma vez (Owner/Admin) | sim |
| `set_webhook_active` | Pausa ou reativa um webhook (Owner/Admin) | sim |
| `delete_webhook` | Exclui um webhook; exige `confirm: true` (Owner/Admin) | sim |
| `list_webhook_deliveries` | Últimas entregas de um webhook (Owner/Admin) | sim |
| `test_webhook` | Envia um ping de teste (Owner/Admin) | sim |
| `list_attachments` | Anexos de uma tarefa, com o link para baixar pela API | não |
| `delete_attachment` | Exclui um anexo; exige `confirm: true` | sim |
| `list_invites` | Convites pendentes (Owner/Admin) | sim |
| `invite_member` | Convida por e-mail, como Member ou Admin (Owner/Admin) | sim |
| `cancel_invite` | Cancela um convite pendente (Owner/Admin) | sim |
| `set_member_role` | Troca o papel para Member ou Admin; nunca mexe em Owner (Owner/Admin) | sim |
| `remove_member` | Remove um membro; exige `confirm: true`; nunca Owner (Owner/Admin) | sim |
| `delete_task` | Manda a tarefa para a lixeira; exige `confirm: true` | sim |
| `list_trash` | Tarefas na lixeira, com quem excluiu e quando serão apagadas de vez | não |
| `restore_task` | Tira uma tarefa da lixeira | sim |
| `list_checkins` | Check-ins semanais, do mais recente para o mais antigo | não |
| `draft_checkin` | Rascunho do check-in da semana a partir do quadro | não |
| `post_checkin` | Registra ou atualiza o check-in da semana | sim |
| `update_checkin` | Edita um check-in pelo id (Owner/Admin) | sim |
| `delete_checkin` | Exclui um check-in; exige `confirm: true` (Owner/Admin) | sim |
| `list_time_entries` | Lançamentos de horas num período | não |
| `log_time_entry` | Registra horas de um membro | sim |
| `update_time_entry` | Edita um lançamento (o de quem gerou a chave, ou qualquer um com chave de Owner/Admin) | sim |
| `delete_time_entry` | Exclui um lançamento; exige `confirm: true` | sim |
| `list_comments` | Comentários de uma tarefa, do mais antigo para o mais recente | não |
| `create_comment` | Comenta numa tarefa, em nome de quem gerou a chave | sim |
| `update_comment` | Edita um comentário de quem gerou a chave | sim |
| `delete_comment` | Exclui de vez um comentário de quem gerou a chave | sim |

As regras são as da API: lista do workspace, status da lista, responsável membro, datas em ordem,
transição permitida. Um erro vira uma mensagem para o modelo ("assigneeId: O responsável precisa
ser membro do workspace."), que costuma corrigir sozinho.

## Conectar o Claude Desktop

Em *Configurações → Conectores → Adicionar conector personalizado* (ou no arquivo de
configuração, conforme a versão):

```json
{
  "mcpServers": {
    "nexus": {
      "url": "https://nexus.aamora.com.br/mcp",
      "headers": { "Authorization": "Bearer nxk_sua_chave" }
    }
  }
}
```

## Conectar o Claude Code

```bash
claude mcp add --transport http nexus https://nexus.aamora.com.br/mcp \
  --header "Authorization: Bearer nxk_sua_chave"
```

Depois, no chat: *"usa o nexus para listar as tarefas atrasadas da lista Pedidos"*.

## Outros clientes

Qualquer cliente que fale Streamable HTTP funciona: informe a URL e o cabeçalho `Authorization`.
Como o servidor é sem sessão, cada chamada é independente; não há `Mcp-Session-Id` para guardar.

## Boas práticas

- **Uma chave por assistente**, com nome ("Claude da Ana", "Copilot do suporte"), para o log de
  auditoria e as notificações dizerem quem fez o quê. Revogue quando a pessoa sair.
- **Só leitura para quem só consulta.** Um assistente que faz relatórios não precisa criar tarefa.
- **Peça `externalReference`** quando o assistente criar tarefas a partir de outro sistema, para
  reenvios não duplicarem.
- O assistente vê o workspace inteiro da chave, como qualquer membro. Não dê a ele uma chave de um
  workspace que a pessoa não deveria ver.
