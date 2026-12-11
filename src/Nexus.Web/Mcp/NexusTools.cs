using System.ComponentModel;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Api;
using Nexus.Web.Services;

namespace Nexus.Web.Mcp;

// Ferramentas do servidor MCP (#67): o que um assistente de IA (Claude, ChatGPT, Copilot) consegue
// fazer num workspace. Mesma chave de API, mesmas regras e mesmo serviço da API de integração:
// o assistente nunca faz nada que a API não deixaria. Cada chamada chega com a ClaimsPrincipal
// da chave; o workspace vem dela, nunca de um argumento do modelo.
[McpServerToolType]
public sealed class NexusTools(
    IDbContextFactory<AppDbContext> dbFactory,
    WorkItemService tasks,
    CheckinService checkins,
    CommentService comments,
    TrashService trash,
    SpaceService spaces,
    ListService lists,
    LabelService labels,
    CustomFieldService customFields,
    SprintService sprints,
    DocService docs,
    Services.Webhooks.WebhookService webhooks,
    AttachmentService attachments,
    MemberService members,
    Services.TimeTracking.TimeTrackingService time,
    IntegrationAdminGuard admin,
    IConfiguration configuration)
{
    private string? BaseUrl => configuration["PUBLIC_BASE_URL"];

    [McpServerTool(Name = "get_workspace"), Description("Identifica o workspace ao qual a chave de API dá acesso: nome, slug e se está arquivado.")]
    public async Task<WorkspaceResponse> GetWorkspace(ClaimsPrincipal user, CancellationToken ct)
    {
        var workspaceId = WorkspaceOf(user);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var workspace = await db.Workspaces.AsNoTracking()
            .Where(w => w.Id == workspaceId)
            .Select(w => new WorkspaceResponse(w.Id, w.Name, w.Slug, w.IsArchived))
            .FirstOrDefaultAsync(ct);
        return workspace ?? throw new McpException("Workspace da chave não encontrado.");
    }

    [McpServerTool(Name = "list_lists"), Description("Lista os spaces, as listas de tarefas e os status de cada lista. Use para descobrir o id da lista (taskListId) e dos status antes de criar ou mover tarefas.")]
    public async Task<IReadOnlyList<SpaceResponse>> ListLists(ClaimsPrincipal user, CancellationToken ct)
    {
        var workspaceId = WorkspaceOf(user);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var spaces = await db.Spaces.AsNoTracking()
            .Where(s => s.WorkspaceId == workspaceId)
            .OrderBy(s => s.SortOrder).ThenBy(s => s.Name)
            .Include(s => s.Lists).ThenInclude(l => l.Statuses)
            .ToListAsync(ct);
        return spaces
            .Select(s => new SpaceResponse(s.Id, s.Name, s.Lists
                .OrderBy(l => l.SortOrder).ThenBy(l => l.Name)
                .Select(l => new ListResponse(l.Id, l.Name, l.Statuses.OrderBy(st => st.SortOrder).Select(ApiMapping.ToResponse).ToList()))
                .ToList()))
            .ToList();
    }

    [McpServerTool(Name = "list_members"), Description("Lista os membros do workspace, com id, nome, e-mail e papel. O id é o que vai em assigneeId.")]
    public async Task<IReadOnlyList<MemberResponse>> ListMembers(ClaimsPrincipal user, CancellationToken ct)
    {
        var workspaceId = WorkspaceOf(user);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var members = await db.WorkspaceMembers.AsNoTracking()
            .Where(m => m.WorkspaceId == workspaceId)
            .OrderBy(m => m.User.DisplayName).ThenBy(m => m.User.Email)
            .Select(m => new { m.UserId, m.User.DisplayName, m.User.Email, m.Role })
            .ToListAsync(ct);
        return members.Select(m => new MemberResponse(m.UserId, ApiMapping.DisplayNameOf(m.DisplayName, m.Email), m.Email, m.Role)).ToList();
    }

    [McpServerTool(Name = "list_tasks"), Description("Lista tarefas do workspace, paginadas (até 100 por página), com filtros opcionais por lista, status, responsável e data da última alteração (updatedSince, ISO 8601).")]
    public async Task<TaskPageResponse> ListTasks(
        ClaimsPrincipal user,
        [Description("Id da lista; omita para todas as listas.")] Guid? taskListId = null,
        [Description("Id do status; omita para todos.")] Guid? statusId = null,
        [Description("Id do responsável; omita para todos.")] string? assigneeId = null,
        [Description("Só tarefas criadas ou alteradas a partir deste instante (ISO 8601).")] DateTime? updatedSince = null,
        [Description("Página, a partir de 1.")] int page = 1,
        [Description("Itens por página, até 100.")] int pageSize = 50,
        CancellationToken ct = default)
    {
        var result = await tasks.ListAsync(WorkspaceOf(user), new WorkItemListFilter(taskListId, statusId, assigneeId, updatedSince, page, pageSize), ct);
        return new TaskPageResponse(result.Items.Select(i => ApiMapping.ToResponse(i, BaseUrl)).ToList(), result.Page, result.PageSize, result.Total);
    }

    [McpServerTool(Name = "get_task"), Description("Busca uma tarefa pelo id ou pelo código mostrado na tela (TASK-12).")]
    public async Task<TaskResponse> GetTask(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode,
        CancellationToken ct)
    {
        var item = await tasks.GetAsync(WorkspaceOf(user), idOrCode, ct);
        return item is null
            ? throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace.")
            : ApiMapping.ToResponse(item, BaseUrl);
    }

    [McpServerTool(Name = "create_task"), Description("Cria uma tarefa numa lista do workspace. Exige chave de leitura e escrita. Informe externalReference para a mesma chamada repetida não duplicar: se já existir, devolve a tarefa existente.")]
    public async Task<TaskResponse> CreateTask(
        ClaimsPrincipal user,
        [Description("Id da lista (veja list_lists).")] Guid taskListId,
        [Description("Título, até 500 caracteres.")] string title,
        [Description("Descrição, opcional.")] string? description = null,
        [Description("Task, Bug, Story ou Epic. Padrão: Task.")] WorkItemType? type = null,
        [Description("Lowest, Low, Medium, High ou Highest. Padrão: Medium.")] WorkItemPriority? priority = null,
        [Description("Id do status inicial; omita para o padrão da lista.")] Guid? statusId = null,
        [Description("Id do responsável (veja list_members).")] string? assigneeId = null,
        [Description("Data de início (ISO 8601).")] DateTime? startDateUtc = null,
        [Description("Prazo (ISO 8601).")] DateTime? dueDateUtc = null,
        [Description("Id da tarefa no sistema de origem, até 100 caracteres.")] string? externalReference = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await tasks.CreateAsync(WorkspaceOf(user),
            new CreateWorkItemRequest(taskListId, title, description, type, priority, statusId, assigneeId, startDateUtc, dueDateUtc, externalReference),
            Actor(user), ct);
        return outcome.Status switch
        {
            WorkItemOutcomeStatus.Ok => ApiMapping.ToResponse(outcome.Item!, BaseUrl),
            WorkItemOutcomeStatus.Conflict => ApiMapping.ToResponse(outcome.Item!, BaseUrl),
            _ => throw new McpException(Errors(outcome)),
        };
    }

    [McpServerTool(Name = "update_task"), Description("Atualiza campos de uma tarefa (id ou código TASK-12). Exige chave de leitura e escrita. Só o que for informado muda; string vazia limpa description, assigneeId ou externalReference. Mudança de status respeita o fluxo da lista.")]
    public async Task<TaskResponse> UpdateTask(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode,
        [Description("Novo título.")] string? title = null,
        [Description("Nova descrição; vazio limpa.")] string? description = null,
        [Description("Task, Bug, Story ou Epic.")] WorkItemType? type = null,
        [Description("Lowest, Low, Medium, High ou Highest.")] WorkItemPriority? priority = null,
        [Description("Id do novo status (da mesma lista).")] Guid? statusId = null,
        [Description("Id do novo responsável; vazio tira o responsável.")] string? assigneeId = null,
        [Description("Data de início (ISO 8601).")] DateTime? startDateUtc = null,
        [Description("Prazo (ISO 8601).")] DateTime? dueDateUtc = null,
        [Description("Referência externa; vazio limpa.")] string? externalReference = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await tasks.UpdateAsync(WorkspaceOf(user), idOrCode,
            new UpdateWorkItemRequest(title, description, type, priority, statusId, assigneeId, startDateUtc, dueDateUtc, externalReference),
            Actor(user), ct);
        return outcome.Status switch
        {
            WorkItemOutcomeStatus.Ok => ApiMapping.ToResponse(outcome.Item!, BaseUrl),
            WorkItemOutcomeStatus.NotFound => throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace."),
            WorkItemOutcomeStatus.Conflict when outcome.Item is not null => throw new McpException($"Já existe outra tarefa com essa externalReference: {outcome.Item.Code}."),
            _ => throw new McpException(Errors(outcome)),
        };
    }

    [McpServerTool(Name = "delete_task"), Description("Exclui uma tarefa (id ou código TASK-12): ela vai para a lixeira e pode ser restaurada por 30 dias. Exige chave de leitura e escrita e confirm=true. Antes de excluir, mostre a tarefa à pessoa e peça confirmação.")]
    public async Task<string> DeleteTask(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar a exclusão.")] bool confirm = false,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var workspaceId = WorkspaceOf(user);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await trash.DeleteAsync(workspaceId, idOrCode, TrashEndpoints.Actor(user, "Assistente via"), ct);
        return outcome.Status == TrashOutcomeStatus.NotFound
            ? throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace.")
            : $"{outcome.Item!.Code} foi para a lixeira. Dá para restaurar com restore_task por {TrashEndpoints.RetentionDays(configuration)} dias.";
    }

    [McpServerTool(Name = "list_trash"), Description("Lista as tarefas na lixeira do workspace, da excluída mais recentemente para a mais antiga, com quem excluiu e quando serão apagadas de vez.")]
    public async Task<IReadOnlyList<TrashedTaskResponse>> ListTrash(ClaimsPrincipal user, CancellationToken ct)
    {
        var items = await trash.ListAsync(WorkspaceOf(user), ct);
        var retention = TrashEndpoints.RetentionDays(configuration);
        return items.Select(i => TrashEndpoints.ToResponse(i, BaseUrl, retention)).ToList();
    }

    [McpServerTool(Name = "restore_task"), Description("Restaura uma tarefa da lixeira (id ou código TASK-12). Exige chave de leitura e escrita.")]
    public async Task<TaskResponse> RestoreTask(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await trash.RestoreAsync(WorkspaceOf(user), idOrCode, TrashEndpoints.Actor(user, "Assistente via"), ct);
        return outcome.Status == TrashOutcomeStatus.NotFound
            ? throw new McpException($"Nenhuma tarefa \"{idOrCode}\" na lixeira deste workspace.")
            : ApiMapping.ToResponse(outcome.Item!, BaseUrl);
    }

    [McpServerTool(Name = "create_space"), Description("Cria um space no workspace. Só Owner/Admin: exige chave de leitura e escrita gerada por quem ainda é Owner ou Admin.")]
    public async Task<SpaceSummaryResponse> CreateSpace(
        ClaimsPrincipal user,
        [Description("Nome do space, até 200 caracteres.")] string name,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await spaces.CreateAsync(workspaceId, name, SpaceEndpoints.Actor(user), ct);
        return outcome.Status == SpaceOutcomeStatus.Ok
            ? SpaceEndpoints.ToResponse(outcome.Space!)
            : throw new McpException(outcome.Error ?? "Space inválido.");
    }

    [McpServerTool(Name = "update_space"), Description("Renomeia ou reordena um space (veja list_lists para o id). Só Owner/Admin. Só o que for informado muda.")]
    public async Task<SpaceSummaryResponse> UpdateSpace(
        ClaimsPrincipal user,
        [Description("Id do space.")] Guid spaceId,
        [Description("Novo nome.")] string? name = null,
        [Description("Nova posição; menor aparece primeiro.")] int? sortOrder = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await spaces.UpdateAsync(workspaceId, spaceId, name, sortOrder, ct);
        return outcome.Status switch
        {
            SpaceOutcomeStatus.Ok => SpaceEndpoints.ToResponse(outcome.Space!),
            SpaceOutcomeStatus.NotFound => throw new McpException("Space não encontrado neste workspace."),
            _ => throw new McpException(outcome.Error ?? "Space inválido."),
        };
    }

    [McpServerTool(Name = "delete_space"), Description("Exclui um space vazio. Só Owner/Admin e com confirm=true. Recusa se o space ainda tiver tarefas ativas; as tarefas dele que estão na lixeira são apagadas de vez junto. Confirme com a pessoa antes.")]
    public async Task<string> DeleteSpace(
        ClaimsPrincipal user,
        [Description("Id do space.")] Guid spaceId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await spaces.DeleteAsync(workspaceId, spaceId, SpaceEndpoints.Actor(user), ct);
        return outcome.Status switch
        {
            SpaceOutcomeStatus.Ok => outcome.PurgedFromTrash > 0
                ? $"Space \"{outcome.Space!.Name}\" excluído, com {outcome.PurgedFromTrash} tarefa(s) que estavam na lixeira."
                : $"Space \"{outcome.Space!.Name}\" excluído.",
            SpaceOutcomeStatus.HasActiveTasks => throw new McpException($"O space ainda tem {outcome.ActiveTasks} tarefa(s) ativa(s). Exclua (delete_task) ou mova as tarefas antes."),
            _ => throw new McpException("Space não encontrado neste workspace."),
        };
    }

    [McpServerTool(Name = "create_list"), Description("Cria uma lista num space. Só Owner/Admin. Sem statuses, nasce com A Fazer (padrão), Em Andamento e Concluído.")]
    public async Task<ListDetailResponse> CreateList(
        ClaimsPrincipal user,
        [Description("Id do space (veja list_lists).")] Guid spaceId,
        [Description("Nome da lista, até 200 caracteres.")] string name,
        [Description("Colunas, na ordem: name, category (ToDo, InProgress, Done), color (#RRGGBB) e isDefault. Omita para as três de sempre.")] IReadOnlyList<StatusRequest>? statuses = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await lists.CreateListAsync(workspaceId, spaceId, name, statuses?.Select(s => s.ToInput()).ToList(), ct);
        return outcome.Status == StructureOutcomeStatus.Ok ? ListEndpoints.ToResponse(outcome.Value!) : throw new McpException(outcome.ErrorText);
    }

    [McpServerTool(Name = "update_list"), Description("Renomeia ou reordena uma lista. Só Owner/Admin. Só o que for informado muda.")]
    public async Task<ListDetailResponse> UpdateList(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("Novo nome.")] string? name = null,
        [Description("Nova posição no space; menor aparece primeiro.")] int? sortOrder = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await lists.UpdateListAsync(workspaceId, listId, name, sortOrder, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => ListEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Lista não encontrada neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "delete_list"), Description("Exclui uma lista sem tarefas ativas. Só Owner/Admin e com confirm=true. As tarefas dela que estão na lixeira são apagadas de vez junto. Confirme com a pessoa antes.")]
    public async Task<string> DeleteList(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await lists.DeleteListAsync(workspaceId, listId, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => $"Lista \"{outcome.Value!.Name}\" excluída.",
            StructureOutcomeStatus.HasActiveTasks => throw new McpException($"A lista ainda tem {outcome.ActiveTasks} tarefa(s) ativa(s). Exclua (delete_task) ou mova as tarefas antes."),
            _ => throw new McpException("Lista não encontrada neste workspace."),
        };
    }

    [McpServerTool(Name = "create_status"), Description("Cria uma coluna de status numa lista. Exige chave de leitura e escrita.")]
    public async Task<StatusDetailResponse> CreateStatus(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("Nome da coluna, até 100 caracteres.")] string name,
        [Description("ToDo, InProgress ou Done. Padrão: ToDo.")] StatusCategory? category = null,
        [Description("Cor #RRGGBB.")] string? color = null,
        [Description("true para virar a coluna padrão da lista.")] bool? isDefault = null,
        [Description("Posição; omita para o fim.")] int? sortOrder = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await lists.CreateStatusAsync(WorkspaceOf(user), listId, new StatusInput(name, category, color, isDefault, sortOrder), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => ListEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Lista não encontrada neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "update_status"), Description("Edita uma coluna de status. Exige chave de leitura e escrita. Só o que for informado muda. A categoria só muda em coluna sem tarefas ativas. Para trocar a coluna padrão, passe isDefault=true na nova.")]
    public async Task<StatusDetailResponse> UpdateStatus(
        ClaimsPrincipal user,
        [Description("Id da coluna (veja list_lists).")] Guid statusId,
        [Description("Novo nome.")] string? name = null,
        [Description("ToDo, InProgress ou Done.")] StatusCategory? category = null,
        [Description("Cor #RRGGBB.")] string? color = null,
        [Description("true para virar a coluna padrão.")] bool? isDefault = null,
        [Description("Nova posição.")] int? sortOrder = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await lists.UpdateStatusAsync(WorkspaceOf(user), statusId, new StatusInput(name, category, color, isDefault, sortOrder), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => ListEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Coluna não encontrada neste workspace."),
            StructureOutcomeStatus.HasActiveTasks => throw new McpException($"A coluna tem {outcome.ActiveTasks} tarefa(s) ativa(s): mova-as antes de mudar a categoria."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "delete_status"), Description("Exclui uma coluna de status sem tarefas ativas. Exige chave de leitura e escrita. A coluna padrão não pode ser excluída; as regras de transição com ela saem junto.")]
    public async Task<string> DeleteStatus(
        ClaimsPrincipal user,
        [Description("Id da coluna.")] Guid statusId,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await lists.DeleteStatusAsync(WorkspaceOf(user), statusId, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => $"Coluna \"{outcome.Value!.Name}\" excluída.",
            StructureOutcomeStatus.NotFound => throw new McpException("Coluna não encontrada neste workspace."),
            StructureOutcomeStatus.HasActiveTasks => throw new McpException($"A coluna tem {outcome.ActiveTasks} tarefa(s) ativa(s): mova-as antes de excluí-la."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "list_transitions"), Description("Regras de transição de status de uma lista. Vazio: qualquer mudança é permitida; com regras, só os pares listados.")]
    public async Task<IReadOnlyList<TransitionResponse>> ListTransitions(ClaimsPrincipal user, [Description("Id da lista.")] Guid listId, CancellationToken ct = default)
    {
        var transitions = await lists.ListTransitionsAsync(WorkspaceOf(user), listId, ct)
            ?? throw new McpException("Lista não encontrada neste workspace.");
        return ListEndpoints.ToResponse(transitions);
    }

    [McpServerTool(Name = "set_transitions"), Description("Troca todas as regras de transição da lista pelas informadas. Só Owner/Admin. Lista vazia libera qualquer mudança de status.")]
    public async Task<IReadOnlyList<TransitionResponse>> SetTransitions(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("Pares permitidos: fromStatusId e toStatusId, ambos da lista.")] IReadOnlyList<TransitionInput> transitions,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await lists.SetTransitionsAsync(workspaceId, listId, transitions, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => ListEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Lista não encontrada neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "list_labels"), Description("Etiquetas de uma lista. A etiqueta pertence à lista e só vale para as tarefas dela.")]
    public async Task<IReadOnlyList<LabelResponse>> ListLabels(ClaimsPrincipal user, [Description("Id da lista.")] Guid listId, CancellationToken ct = default)
    {
        var result = await labels.ListAsync(WorkspaceOf(user), listId, ct) ?? throw new McpException("Lista não encontrada neste workspace.");
        return LabelEndpoints.ToResponse(result);
    }

    [McpServerTool(Name = "create_label"), Description("Cria uma etiqueta numa lista. Só Owner/Admin.")]
    public async Task<LabelResponse> CreateLabel(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("Nome, até 50 caracteres.")] string name,
        [Description("Cor #RRGGBB.")] string color,
        [Description("Quando usar a etiqueta, até 200 caracteres.")] string? description = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await labels.CreateAsync(workspaceId, listId, new LabelInput(name, color, description), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => LabelEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Lista não encontrada neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "update_label"), Description("Edita uma etiqueta. Só Owner/Admin. Só o que for informado muda; description vazia limpa.")]
    public async Task<LabelResponse> UpdateLabel(
        ClaimsPrincipal user,
        [Description("Id da etiqueta.")] Guid labelId,
        [Description("Novo nome.")] string? name = null,
        [Description("Nova cor #RRGGBB.")] string? color = null,
        [Description("Nova descrição; vazio limpa.")] string? description = null,
        [Description("Nova posição.")] int? sortOrder = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await labels.UpdateAsync(workspaceId, labelId, new LabelInput(name, color, description, sortOrder), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => LabelEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Etiqueta não encontrada neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "delete_label"), Description("Exclui uma etiqueta e a tira de todas as tarefas. Só Owner/Admin e com confirm=true. Confirme com a pessoa antes.")]
    public async Task<string> DeleteLabel(
        ClaimsPrincipal user,
        [Description("Id da etiqueta.")] Guid labelId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await labels.DeleteAsync(workspaceId, labelId, ct);
        return outcome.Status == StructureOutcomeStatus.Ok
            ? $"Etiqueta \"{outcome.Value!.Name}\" excluída; saiu de {outcome.ActiveTasks} tarefa(s)."
            : throw new McpException("Etiqueta não encontrada neste workspace.");
    }

    [McpServerTool(Name = "get_task_labels"), Description("Etiquetas de uma tarefa (id ou código TASK-12).")]
    public async Task<IReadOnlyList<LabelResponse>> GetTaskLabels(ClaimsPrincipal user, [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode, CancellationToken ct = default)
    {
        var result = await labels.GetTaskLabelsAsync(WorkspaceOf(user), idOrCode, ct) ?? throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace.");
        return LabelEndpoints.ToResponse(result);
    }

    [McpServerTool(Name = "set_task_labels"), Description("Troca as etiquetas de uma tarefa pelas informadas (todas da lista da tarefa; veja list_labels). Lista vazia tira todas. Exige chave de leitura e escrita.")]
    public async Task<IReadOnlyList<LabelResponse>> SetTaskLabels(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode,
        [Description("Ids das etiquetas que a tarefa deve ter.")] IReadOnlyList<Guid> labelIds,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await labels.SetTaskLabelsAsync(WorkspaceOf(user), idOrCode, labelIds, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => LabelEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "list_custom_fields"), Description("Campos personalizados de uma lista: nome, tipo (Text, Number, Date, Select), obrigatório e opções.")]
    public async Task<IReadOnlyList<CustomFieldResponse>> ListCustomFields(ClaimsPrincipal user, [Description("Id da lista.")] Guid listId, CancellationToken ct = default)
    {
        var result = await customFields.ListAsync(WorkspaceOf(user), listId, ct) ?? throw new McpException("Lista não encontrada neste workspace.");
        return CustomFieldEndpoints.ToResponse(result);
    }

    [McpServerTool(Name = "create_custom_field"), Description("Cria um campo personalizado numa lista. Só Owner/Admin.")]
    public async Task<CustomFieldResponse> CreateCustomField(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("Nome, até 200 caracteres.")] string name,
        [Description("Text, Number, Date ou Select.")] CustomFieldType type,
        [Description("true se a tarefa precisa ter o campo preenchido na tela.")] bool required = false,
        [Description("Só Select: os rótulos das opções, na ordem.")] IReadOnlyList<string>? options = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await customFields.CreateAsync(workspaceId, listId, name, type, required, options, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => CustomFieldEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Lista não encontrada neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "update_custom_field"), Description("Edita um campo personalizado. Só Owner/Admin. O tipo não muda. options (só Select) é a lista completa: com id mantém ou renomeia, sem id cria, ausente sai e esvazia as tarefas que a usavam.")]
    public async Task<CustomFieldResponse> UpdateCustomField(
        ClaimsPrincipal user,
        [Description("Id do campo.")] Guid fieldId,
        [Description("Novo nome.")] string? name = null,
        [Description("Obrigatório ou não.")] bool? required = null,
        [Description("Nova posição.")] int? sortOrder = null,
        [Description("Só Select: lista completa de opções (id opcional, label).")] IReadOnlyList<CustomFieldOptionInput>? options = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await customFields.UpdateAsync(workspaceId, fieldId, name, required, sortOrder, options, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => CustomFieldEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Campo não encontrado neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "delete_custom_field"), Description("Exclui um campo personalizado e os valores dele em todas as tarefas. Só Owner/Admin e com confirm=true. Confirme com a pessoa antes.")]
    public async Task<string> DeleteCustomField(
        ClaimsPrincipal user,
        [Description("Id do campo.")] Guid fieldId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await customFields.DeleteAsync(workspaceId, fieldId, ct);
        return outcome.Status == StructureOutcomeStatus.Ok
            ? $"Campo \"{outcome.Value!.Name}\" excluído, com {outcome.ActiveTasks} valor(es) preenchido(s)."
            : throw new McpException("Campo não encontrado neste workspace.");
    }

    [McpServerTool(Name = "get_task_custom_fields"), Description("Campos personalizados de uma tarefa (id ou código TASK-12), com o valor de cada um (null quando vazio).")]
    public async Task<IReadOnlyList<TaskCustomFieldResponse>> GetTaskCustomFields(ClaimsPrincipal user, [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode, CancellationToken ct = default)
    {
        var result = await customFields.GetTaskValuesAsync(WorkspaceOf(user), idOrCode, ct) ?? throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace.");
        return CustomFieldEndpoints.ToResponse(result);
    }

    [McpServerTool(Name = "set_task_custom_fields"), Description("Preenche campos personalizados de uma tarefa. Exige chave de leitura e escrita. Só os campos informados mudam; vazio limpa. Number com ponto decimal, Date yyyy-MM-dd, Select pelo id ou pelo rótulo da opção.")]
    public async Task<IReadOnlyList<TaskCustomFieldResponse>> SetTaskCustomFields(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode,
        [Description("Id do campo → valor.")] IReadOnlyDictionary<Guid, string?> values,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await customFields.SetTaskValuesAsync(WorkspaceOf(user), idOrCode, values, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => CustomFieldEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace."),
            _ => throw new McpException(string.Join(" ", outcome.Errors!.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}"))),
        };
    }

    [McpServerTool(Name = "list_sprints"), Description("Sprints de uma lista: planejadas e a ativa; includeCompleted=true traz as encerradas.")]
    public async Task<IReadOnlyList<SprintResponse>> ListSprints(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("true para incluir as encerradas.")] bool includeCompleted = false,
        CancellationToken ct = default)
    {
        var result = await sprints.ListAsync(WorkspaceOf(user), listId, includeCompleted, ct) ?? throw new McpException("Lista não encontrada neste workspace.");
        return SprintEndpoints.ToResponse(result);
    }

    [McpServerTool(Name = "create_sprint"), Description("Cria uma sprint planejada numa lista. Exige chave de leitura e escrita.")]
    public async Task<SprintResponse> CreateSprint(
        ClaimsPrincipal user,
        [Description("Id da lista.")] Guid listId,
        [Description("Nome, até 200 caracteres.")] string name,
        [Description("Data de início (yyyy-MM-dd).")] DateOnly startDate,
        [Description("Data de término (yyyy-MM-dd), depois do início.")] DateOnly endDate,
        [Description("Meta da sprint, até 1000 caracteres.")] string? goal = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await sprints.CreateAsync(WorkspaceOf(user), listId, new SprintInput(name, goal, startDate, endDate), ct);
        return SprintResult(outcome, "Lista não encontrada neste workspace.");
    }

    [McpServerTool(Name = "update_sprint"), Description("Edita uma sprint não encerrada. Exige chave de leitura e escrita. Só o que for informado muda; goal vazio limpa.")]
    public async Task<SprintResponse> UpdateSprint(
        ClaimsPrincipal user,
        [Description("Id da sprint.")] Guid sprintId,
        [Description("Novo nome.")] string? name = null,
        [Description("Nova meta; vazio limpa.")] string? goal = null,
        [Description("Nova data de início (yyyy-MM-dd).")] DateOnly? startDate = null,
        [Description("Nova data de término (yyyy-MM-dd).")] DateOnly? endDate = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        return SprintResult(await sprints.UpdateAsync(WorkspaceOf(user), sprintId, new SprintInput(name, goal, startDate, endDate), ct), "Sprint não encontrada neste workspace.");
    }

    [McpServerTool(Name = "start_sprint"), Description("Inicia uma sprint planejada. Só uma ativa por lista. Exige chave de leitura e escrita.")]
    public async Task<SprintResponse> StartSprint(ClaimsPrincipal user, [Description("Id da sprint.")] Guid sprintId, CancellationToken ct = default)
    {
        RequireWrite(user);
        return SprintResult(await sprints.StartAsync(WorkspaceOf(user), sprintId, ct), "Sprint não encontrada neste workspace.");
    }

    [McpServerTool(Name = "complete_sprint"), Description("Encerra a sprint ativa; as tarefas que não estão numa coluna Done voltam ao backlog. Exige chave de leitura e escrita.")]
    public async Task<SprintResponse> CompleteSprint(ClaimsPrincipal user, [Description("Id da sprint.")] Guid sprintId, CancellationToken ct = default)
    {
        RequireWrite(user);
        return SprintResult(await sprints.CompleteAsync(WorkspaceOf(user), sprintId, ct), "Sprint não encontrada neste workspace.");
    }

    [McpServerTool(Name = "delete_sprint"), Description("Exclui uma sprint planejada ou encerrada (nunca a ativa); as tarefas voltam ao backlog e o burndown sai junto. Exige chave de leitura e escrita e confirm=true. Confirme com a pessoa antes.")]
    public async Task<string> DeleteSprint(
        ClaimsPrincipal user,
        [Description("Id da sprint.")] Guid sprintId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var workspaceId = WorkspaceOf(user);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await sprints.DeleteAsync(workspaceId, sprintId, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => $"Sprint \"{outcome.Value!.Name}\" excluída; {outcome.ActiveTasks} tarefa(s) voltaram ao backlog.",
            StructureOutcomeStatus.NotFound => throw new McpException("Sprint não encontrada neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "set_task_sprint"), Description("Põe uma tarefa numa sprint não encerrada da lista dela, ou no backlog (sprintId vazio). Exige chave de leitura e escrita.")]
    public async Task<TaskSprintResponse> SetTaskSprint(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode,
        [Description("Id da sprint; omita para devolver ao backlog.")] Guid? sprintId = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await sprints.SetTaskSprintAsync(WorkspaceOf(user), idOrCode, sprintId, ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => new TaskSprintResponse(outcome.Value!.Id, outcome.Value.Code, outcome.Value.SprintId),
            StructureOutcomeStatus.NotFound => throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "list_docs"), Description("Lista os documentos do workspace (páginas de texto, planilhas e arquivos importados), do alterado mais recentemente para o mais antigo.")]
    public async Task<IReadOnlyList<DocSummaryResponse>> ListDocs(ClaimsPrincipal user, CancellationToken ct = default) =>
        (await docs.ListAsync(WorkspaceOf(user), ct)).Select(DocEndpoints.ToSummary).ToList();

    [McpServerTool(Name = "get_doc"), Description("Lê um documento. content traz o texto puro, uma linha por parágrafo (só páginas de texto).")]
    public async Task<DocResponse> GetDoc(ClaimsPrincipal user, [Description("Id do documento (veja list_docs).")] Guid docId, CancellationToken ct = default)
    {
        var doc = await docs.GetAsync(WorkspaceOf(user), docId, ct) ?? throw new McpException("Documento não encontrado neste workspace.");
        return DocEndpoints.ToResponse(doc);
    }

    [McpServerTool(Name = "create_doc"), Description("Cria uma página de texto no workspace. Exige chave de leitura e escrita.")]
    public async Task<DocResponse> CreateDoc(
        ClaimsPrincipal user,
        [Description("Título, até 200 caracteres.")] string title,
        [Description("Texto puro, uma linha por parágrafo.")] string? content = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await docs.CreateAsync(WorkspaceOf(user), title, content, user.GetKeyCreatorUserId(), ct);
        return outcome.Status == StructureOutcomeStatus.Ok ? DocEndpoints.ToResponse(outcome.Value!) : throw new McpException(outcome.ErrorText);
    }

    [McpServerTool(Name = "update_doc"), Description("Edita um documento. Exige chave de leitura e escrita. title em qualquer página; content (só texto) substitui o texto inteiro, então leia com get_doc antes e mande o texto completo.")]
    public async Task<DocResponse> UpdateDoc(
        ClaimsPrincipal user,
        [Description("Id do documento.")] Guid docId,
        [Description("Novo título.")] string? title = null,
        [Description("Texto completo novo, uma linha por parágrafo.")] string? content = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await docs.UpdateAsync(WorkspaceOf(user), docId, title, content, user.GetKeyCreatorUserId(), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => DocEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Documento não encontrado neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "delete_doc"), Description("Exclui um documento, de forma definitiva. Exige chave de leitura e escrita e confirm=true; só documentos de quem gerou a chave, a menos que essa pessoa seja Owner/Admin. Confirme com a pessoa antes.")]
    public async Task<string> DeleteDoc(
        ClaimsPrincipal user,
        [Description("Id do documento.")] Guid docId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var workspaceId = WorkspaceOf(user);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await docs.DeleteAsync(workspaceId, docId, await DocEndpoints.ActorAsync(user, admin, ct), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => $"Documento \"{outcome.Value!.Title}\" excluído.",
            StructureOutcomeStatus.NotFound => throw new McpException("Documento não encontrado neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "list_webhooks"), Description("Lista os webhooks de saída do workspace: nome, URL, eventos e se está pausado. Só Owner/Admin.")]
    public async Task<IReadOnlyList<WebhookResponse>> ListWebhooks(ClaimsPrincipal user, CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        return (await webhooks.ListAsync(workspaceId, ct)).Select(WebhookEndpoints.ToResponse).ToList();
    }

    [McpServerTool(Name = "create_webhook"), Description("Cadastra um webhook de saída. Só Owner/Admin. A URL precisa ser https e pública. A resposta traz o segredo whsec_ uma única vez: entregue à pessoa para ela guardar no sistema que recebe.")]
    public async Task<WebhookCreatedResponse> CreateWebhook(
        ClaimsPrincipal user,
        [Description("Nome, como o sistema que vai receber (até 80 caracteres).")] string name,
        [Description("URL https pública que recebe os eventos.")] string url,
        [Description("Eventos: task.created, task.updated, task.status_changed, task.assignee_changed, task.deleted, task.restored, comment.created, comment.updated, comment.deleted.")] IReadOnlyList<string> events,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var parsed = WebhookEventNames.Parse(events, out var unknown);
        if (unknown.Count > 0)
        {
            throw new McpException($"Eventos desconhecidos: {string.Join(", ", unknown)}.");
        }

        var result = await webhooks.CreateAsync(workspaceId, name, url, parsed, user.GetKeyCreatorUserId(), ct, user.GetKeyId());
        return result.Status switch
        {
            Services.Webhooks.WebhookCreateStatus.Created => new WebhookCreatedResponse(WebhookEndpoints.ToResponse(result.Webhook!), result.Secret!),
            Services.Webhooks.WebhookCreateStatus.LimitReached => throw new McpException($"O workspace já tem {Services.Webhooks.WebhookService.MaxWebhooksPerWorkspace} webhooks."),
            Services.Webhooks.WebhookCreateStatus.PlanDoesNotIncludeApi => throw new McpException("Webhooks de saída estão nos planos Pro e Business."),
            _ => throw new McpException(result.Error ?? "Webhook inválido."),
        };
    }

    [McpServerTool(Name = "set_webhook_active"), Description("Pausa (false) ou reativa (true) um webhook. Reativar zera as falhas seguidas. Só Owner/Admin.")]
    public async Task<WebhookResponse> SetWebhookActive(
        ClaimsPrincipal user,
        [Description("Id do webhook.")] Guid webhookId,
        [Description("false pausa, true reativa.")] bool isActive,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!await webhooks.SetActiveAsync(workspaceId, webhookId, isActive, ct))
        {
            throw new McpException("Webhook não encontrado neste workspace.");
        }

        return WebhookEndpoints.ToResponse((await webhooks.ListAsync(workspaceId, ct)).First(w => w.Id == webhookId));
    }

    [McpServerTool(Name = "delete_webhook"), Description("Exclui um webhook. Só Owner/Admin e com confirm=true. Para só parar os envios, prefira set_webhook_active com false. Confirme com a pessoa antes.")]
    public async Task<string> DeleteWebhook(
        ClaimsPrincipal user,
        [Description("Id do webhook.")] Guid webhookId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        return await webhooks.DeleteAsync(workspaceId, webhookId, user.GetKeyCreatorUserId(), ct, user.GetKeyId())
            ? "Webhook excluído."
            : throw new McpException("Webhook não encontrado neste workspace.");
    }

    [McpServerTool(Name = "list_webhook_deliveries"), Description("As 20 entregas mais recentes de um webhook, com status HTTP e o começo da resposta. Só Owner/Admin.")]
    public async Task<IReadOnlyList<WebhookDeliveryResponse>> ListWebhookDeliveries(ClaimsPrincipal user, [Description("Id do webhook.")] Guid webhookId, CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if ((await webhooks.ListAsync(workspaceId, ct)).All(w => w.Id != webhookId))
        {
            throw new McpException("Webhook não encontrado neste workspace.");
        }

        return (await webhooks.ListDeliveriesAsync(workspaceId, webhookId, ct)).Select(WebhookEndpoints.ToResponse).ToList();
    }

    [McpServerTool(Name = "test_webhook"), Description("Envia um evento ping de teste para o webhook. A entrega aparece em list_webhook_deliveries. Só Owner/Admin.")]
    public async Task<string> TestWebhook(ClaimsPrincipal user, [Description("Id do webhook.")] Guid webhookId, CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        return await webhooks.SendTestAsync(workspaceId, webhookId, ct)
            ? "Ping enfileirado. Veja o resultado em list_webhook_deliveries em alguns segundos."
            : throw new McpException("Webhook não encontrado neste workspace.");
    }

    [McpServerTool(Name = "list_attachments"), Description("Anexos de uma tarefa (id ou código TASK-12): nome, tipo, tamanho e quem enviou. Para enviar ou baixar arquivos, use a API REST.")]
    public async Task<IReadOnlyList<AttachmentResponse>> ListAttachments(ClaimsPrincipal user, [Description("Id (GUID) ou código, como TASK-12.")] string idOrCode, CancellationToken ct = default)
    {
        var result = await attachments.ListAsync(WorkspaceOf(user), idOrCode, ct) ?? throw new McpException($"Nenhuma tarefa \"{idOrCode}\" neste workspace.");
        return AttachmentEndpoints.ToResponse(result);
    }

    [McpServerTool(Name = "delete_attachment"), Description("Exclui um anexo, de forma definitiva. Exige chave de leitura e escrita e confirm=true; só anexos enviados por quem gerou a chave, a menos que essa pessoa seja Owner/Admin. Confirme com a pessoa antes.")]
    public async Task<string> DeleteAttachment(
        ClaimsPrincipal user,
        [Description("Id do anexo (veja list_attachments).")] Guid attachmentId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var workspaceId = WorkspaceOf(user);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await attachments.DeleteAsync(workspaceId, attachmentId, await AttachmentEndpoints.ActorAsync(user, admin, ct), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => $"Anexo \"{outcome.Value!.FileName}\" excluído.",
            StructureOutcomeStatus.NotFound => throw new McpException("Anexo não encontrado neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "list_invites"), Description("Convites pendentes do workspace, inclusive os expirados. Só Owner/Admin.")]
    public async Task<IReadOnlyList<InviteResponse>> ListInvites(ClaimsPrincipal user, CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        return (await members.ListInvitesAsync(workspaceId, ct)).Select(MemberEndpoints.ToResponse).ToList();
    }

    [McpServerTool(Name = "invite_member"), Description("Convida uma pessoa por e-mail; ela só entra depois de aceitar pelo link. Só Owner/Admin. Papel Member ou Admin (nunca Owner). Confirme o e-mail com a pessoa antes.")]
    public async Task<InviteCreatedResponse> InviteMember(
        ClaimsPrincipal user,
        [Description("E-mail de quem vai ser convidado.")] string email,
        [Description("Member (padrão) ou Admin.")] WorkspaceRole role = WorkspaceRole.Member,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await members.InviteAsync(workspaceId, email, role, MemberEndpoints.Actor(user), ct);
        return outcome.Status == StructureOutcomeStatus.Ok
            ? new InviteCreatedResponse(MemberEndpoints.ToResponse(outcome.Value!), EmailSent: outcome.ActiveTasks == 0)
            : throw new McpException(outcome.ErrorText);
    }

    [McpServerTool(Name = "cancel_invite"), Description("Cancela um convite pendente; o link enviado deixa de funcionar. Só Owner/Admin.")]
    public async Task<string> CancelInvite(ClaimsPrincipal user, [Description("Id do convite (veja list_invites).")] Guid inviteId, CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        return await members.CancelInviteAsync(workspaceId, inviteId, MemberEndpoints.Actor(user), ct)
            ? "Convite cancelado."
            : throw new McpException("Convite pendente não encontrado neste workspace.");
    }

    [McpServerTool(Name = "set_member_role"), Description("Troca o papel de um membro para Member ou Admin. Só Owner/Admin. O papel de um Owner só muda pela tela.")]
    public async Task<MemberResponse> SetMemberRole(
        ClaimsPrincipal user,
        [Description("Id do membro (veja list_members).")] string userId,
        [Description("Member ou Admin.")] WorkspaceRole role,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var outcome = await members.ChangeRoleAsync(workspaceId, userId, role, MemberEndpoints.Actor(user), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => MemberEndpoints.ToResponse(outcome.Value!),
            StructureOutcomeStatus.NotFound => throw new McpException("Membro não encontrado neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "remove_member"), Description("Remove um membro do workspace. Só Owner/Admin e com confirm=true. Owners e quem gerou a chave não são removidos pela API. Confirme com a pessoa antes.")]
    public async Task<string> RemoveMember(
        ClaimsPrincipal user,
        [Description("Id do membro (veja list_members).")] string userId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!confirm)
        {
            throw new McpException("Remoção não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        var outcome = await members.RemoveAsync(workspaceId, userId, MemberEndpoints.Actor(user), ct);
        return outcome.Status switch
        {
            StructureOutcomeStatus.Ok => $"{ApiMapping.DisplayNameOf(outcome.Value!.User.DisplayName, outcome.Value.User.Email)} foi removido do workspace.",
            StructureOutcomeStatus.NotFound => throw new McpException("Membro não encontrado neste workspace."),
            _ => throw new McpException(outcome.ErrorText),
        };
    }

    [McpServerTool(Name = "list_time_entries"), Description("Lançamentos de horas do workspace num período (from/to, padrão: mês atual), opcionalmente de uma pessoa.")]
    public async Task<IReadOnlyList<TimeEntryResponse>> ListTimeEntries(
        ClaimsPrincipal user,
        [Description("Início do período (yyyy-MM-dd).")] DateTime? from = null,
        [Description("Fim do período (yyyy-MM-dd).")] DateTime? to = null,
        [Description("Id da pessoa (veja list_members); omita para todas.")] string? userId = null,
        CancellationToken ct = default)
    {
        var today = DateTime.UtcNow.Date;
        var start = from ?? new DateTime(today.Year, today.Month, 1);
        var end = to ?? start.AddMonths(1).AddDays(-1);
        return (await time.ListAsync(WorkspaceOf(user), userId, start, end, ct)).Select(TimeEntryEndpoints.ToResponse).ToList();
    }

    [McpServerTool(Name = "log_time_entry"), Description("Registra horas de um membro. Exige chave de leitura e escrita. Com dois ou mais contratos ativos no workspace, informe contractId.")]
    public async Task<TimeEntryResponse> LogTimeEntry(
        ClaimsPrincipal user,
        [Description("Id de quem trabalhou (veja list_members).")] string userId,
        [Description("Dia trabalhado (yyyy-MM-dd).")] DateTime date,
        [Description("Horas, até duas casas decimais (até 24).")] decimal hours,
        [Description("Id da tarefa, opcional.")] Guid? taskId = null,
        [Description("Id do contrato, opcional.")] Guid? contractId = null,
        [Description("O que foi feito.")] string? comment = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var result = await time.LogAsync(WorkspaceOf(user), userId, new Services.TimeTracking.TimeEntryInput(date, hours, taskId, null, contractId, comment), ct: ct);
        return result.Status == Services.TimeTracking.TimeEntryStatus.Ok
            ? TimeEntryEndpoints.ToResponse(result.Entry!)
            : throw new McpException(result.Error ?? "Lançamento inválido.");
    }

    [McpServerTool(Name = "update_time_entry"), Description("Edita um lançamento de horas. Exige chave de leitura e escrita; só lançamentos de quem gerou a chave, a menos que essa pessoa seja Owner/Admin. Só o que for informado muda.")]
    public async Task<TimeEntryResponse> UpdateTimeEntry(
        ClaimsPrincipal user,
        [Description("Id do lançamento (veja list_time_entries).")] Guid entryId,
        [Description("Novo dia (yyyy-MM-dd).")] DateTime? date = null,
        [Description("Novas horas.")] decimal? hours = null,
        [Description("Nova tarefa; Guid vazio desvincula.")] Guid? taskId = null,
        [Description("Novo contrato; Guid vazio desvincula.")] Guid? contractId = null,
        [Description("Novo comentário.")] string? comment = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        WorkspaceOf(user);
        var result = await TimeEntryEndpoints.UpdateEntryAsync(user, entryId, new TimeEntryUpdateRequest(date, hours, taskId, null, contractId, comment), time, admin, ct);
        return result.Status switch
        {
            Services.TimeTracking.TimeEntryStatus.Ok => TimeEntryEndpoints.ToResponse(result.Entry!),
            Services.TimeTracking.TimeEntryStatus.NotFound => throw new McpException("Lançamento não encontrado neste workspace."),
            Services.TimeTracking.TimeEntryStatus.Forbidden => throw new McpException(TimeEntryEndpoints.NotYours),
            _ => throw new McpException(result.Error ?? "Lançamento inválido."),
        };
    }

    [McpServerTool(Name = "delete_time_entry"), Description("Exclui um lançamento de horas. Exige chave de leitura e escrita e confirm=true; só lançamentos de quem gerou a chave, a menos que essa pessoa seja Owner/Admin. Confirme com a pessoa antes.")]
    public async Task<string> DeleteTimeEntry(
        ClaimsPrincipal user,
        [Description("Id do lançamento.")] Guid entryId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        WorkspaceOf(user);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        return await TimeEntryEndpoints.DeleteEntryAsync(user, entryId, time, admin, ct) switch
        {
            Services.TimeTracking.TimeEntryStatus.Ok => "Lançamento excluído.",
            Services.TimeTracking.TimeEntryStatus.Forbidden => throw new McpException(TimeEntryEndpoints.NotYours),
            _ => throw new McpException("Lançamento não encontrado neste workspace."),
        };
    }

    [McpServerTool(Name = "update_checkin"), Description("Edita um check-in pelo id (veja list_checkins). Só Owner/Admin. Só o que for informado muda; a semana não muda.")]
    public async Task<CheckinResponse> UpdateCheckin(
        ClaimsPrincipal user,
        [Description("Id do check-in.")] Guid checkinId,
        [Description("OnTrack, Frozen, OffTrack ou AtRisk.")] CheckinPerception? perception = null,
        [Description("O que foi concluído.")] string? finished = null,
        [Description("O que está em andamento.")] string? inProgress = null,
        [Description("Próximos passos.")] string? nextSteps = null,
        [Description("Observações.")] string? observations = null,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        var result = await checkins.UpdateAsync(workspaceId, checkinId, perception, finished, inProgress, nextSteps, observations, user.GetKeyCreatorUserId(), ct);
        return result.Status is CheckinSaveStatus.Created or CheckinSaveStatus.Updated
            ? CheckinEndpoints.ToResponse((await checkins.GetAsync(workspaceId, checkinId, ct))!)
            : throw new McpException(result.Error ?? "Check-in não encontrado neste workspace.");
    }

    [McpServerTool(Name = "delete_checkin"), Description("Exclui um check-in. Só Owner/Admin e com confirm=true. Confirme com a pessoa antes.")]
    public async Task<string> DeleteCheckin(
        ClaimsPrincipal user,
        [Description("Id do check-in.")] Guid checkinId,
        [Description("Precisa ser true. Passe true só depois de a pessoa confirmar.")] bool confirm = false,
        CancellationToken ct = default)
    {
        var workspaceId = await RequireAdminAsync(user, ct);
        if (!confirm)
        {
            throw new McpException("Exclusão não confirmada. Confirme com a pessoa e chame de novo com confirm=true.");
        }

        return await checkins.DeleteAsync(workspaceId, checkinId, user.GetKeyCreatorUserId(), user.GetKeyId(), ct)
            ? "Check-in excluído."
            : throw new McpException("Check-in não encontrado neste workspace.");
    }

    [McpServerTool(Name = "list_checkins"), Description("Lista os check-ins semanais do workspace, do mais recente para o mais antigo: percepção (OnTrack, Frozen, OffTrack, AtRisk) e os quatro textos.")]
    public async Task<IReadOnlyList<CheckinResponse>> ListCheckins(ClaimsPrincipal user, CancellationToken ct)
    {
        var list = await checkins.ListAsync(WorkspaceOf(user), ct: ct);
        return list.Select(CheckinEndpoints.ToResponse).ToList();
    }

    [McpServerTool(Name = "draft_checkin"), Description("Sugere o rascunho do check-in de uma semana a partir do quadro: tarefas concluídas na semana e em andamento. Use antes de post_checkin, e mostre o texto à pessoa antes de postar.")]
    public async Task<CheckinDraft> DraftCheckin(ClaimsPrincipal user, [Description("Qualquer data da semana (ISO 8601); padrão: hoje.")] DateTime? weekDate = null, CancellationToken ct = default)
        => await checkins.DraftAsync(WorkspaceOf(user), weekDate ?? DateTime.UtcNow, ct);

    [McpServerTool(Name = "post_checkin"), Description("Registra ou atualiza o check-in da semana. Exige chave de leitura e escrita. Pelo menos um de finished, inProgress ou nextSteps.")]
    public async Task<CheckinResponse> PostCheckin(
        ClaimsPrincipal user,
        [Description("OnTrack, Frozen, OffTrack ou AtRisk.")] CheckinPerception perception,
        [Description("O que foi concluído na semana.")] string? finished = null,
        [Description("O que está em andamento.")] string? inProgress = null,
        [Description("Próximos passos.")] string? nextSteps = null,
        [Description("Observações, riscos, pedidos.")] string? observations = null,
        [Description("Qualquer data da semana (ISO 8601); padrão: hoje.")] DateTime? weekDate = null,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var result = await checkins.SaveAsync(WorkspaceOf(user),
            new CheckinInput(weekDate ?? DateTime.UtcNow, perception, finished, inProgress, nextSteps, observations),
            user.GetKeyCreatorUserId(), ct);
        return result.Status == CheckinSaveStatus.Invalid
            ? throw new McpException(result.Error ?? "Check-in inválido.")
            : CheckinEndpoints.ToResponse(result.Checkin!);
    }

    [McpServerTool(Name = "list_comments"), Description("Lista os comentários de uma tarefa (id ou código TASK-12), do mais antigo para o mais recente, paginados (até 100 por página).")]
    public async Task<CommentPageResponse> ListComments(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string taskIdOrCode,
        [Description("Página, a partir de 1.")] int page = 1,
        [Description("Itens por página, até 100.")] int pageSize = 50,
        CancellationToken ct = default)
    {
        var result = await comments.ListAsync(WorkspaceOf(user), taskIdOrCode, page, pageSize, ct)
            ?? throw new McpException($"Nenhuma tarefa \"{taskIdOrCode}\" neste workspace.");
        return new CommentPageResponse(result.Items.Select(CommentEndpoints.ToResponse).ToList(), result.Page, result.PageSize, result.Total);
    }

    [McpServerTool(Name = "create_comment"), Description("Comenta numa tarefa (id ou código TASK-12). Exige chave de leitura e escrita. O comentário fica em nome de quem gerou a chave.")]
    public async Task<CommentResponse> CreateComment(
        ClaimsPrincipal user,
        [Description("Id (GUID) ou código, como TASK-12.")] string taskIdOrCode,
        [Description("Texto do comentário, até 4000 caracteres.")] string content,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await comments.CreateAsync(WorkspaceOf(user), taskIdOrCode, content, user.GetKeyCreatorUserId(), EventActorOf(user), ct);
        return outcome.Status switch
        {
            CommentOutcomeStatus.Ok => CommentEndpoints.ToResponse(outcome.Comment!),
            CommentOutcomeStatus.TaskNotFound => throw new McpException($"Nenhuma tarefa \"{taskIdOrCode}\" neste workspace."),
            _ => throw new McpException(outcome.Error ?? "Comentário inválido."),
        };
    }

    [McpServerTool(Name = "update_comment"), Description("Edita um comentário. Exige chave de leitura e escrita. Só comentários de quem gerou a chave.")]
    public async Task<CommentResponse> UpdateComment(
        ClaimsPrincipal user,
        [Description("Id do comentário (veja list_comments).")] Guid commentId,
        [Description("Novo texto, até 4000 caracteres.")] string content,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await comments.UpdateAsync(WorkspaceOf(user), commentId, content, user.GetKeyCreatorUserId(), EventActorOf(user), ct);
        return outcome.Status == CommentOutcomeStatus.Ok
            ? CommentEndpoints.ToResponse(outcome.Comment!)
            : throw new McpException(CommentError(outcome));
    }

    [McpServerTool(Name = "delete_comment"), Description("Exclui um comentário, de forma definitiva. Exige chave de leitura e escrita. Só comentários de quem gerou a chave. Confirme com a pessoa antes de excluir.")]
    public async Task<string> DeleteComment(
        ClaimsPrincipal user,
        [Description("Id do comentário (veja list_comments).")] Guid commentId,
        CancellationToken ct = default)
    {
        RequireWrite(user);
        var outcome = await comments.DeleteAsync(WorkspaceOf(user), commentId, user.GetKeyCreatorUserId(), EventActorOf(user), ct);
        return outcome.Status == CommentOutcomeStatus.Ok
            ? "Comentário excluído."
            : throw new McpException(CommentError(outcome));
    }

    // As mesmas recusas dos endpoints de /api/v1 (plano sem API, workspace arquivado), como erro
    // de ferramenta legível para o modelo, em vez de 403.
    private static Guid WorkspaceOf(ClaimsPrincipal user)
    {
        if (!user.HasApiAccess())
        {
            throw new McpException("A API de integração não faz parte do plano deste workspace. Disponível nos planos Pro e Business.");
        }

        if (user.HasClaim(ApiKeyClaims.WorkspaceArchived, "true"))
        {
            throw new McpException("Este workspace está arquivado. Desarquive nas configurações para voltar a usar a API.");
        }

        return user.GetWorkspaceId();
    }

    private async Task<Guid> RequireAdminAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var workspaceId = WorkspaceOf(user);
        RequireWrite(user);
        if (!await admin.IsAdminKeyAsync(user, ct))
        {
            throw new McpException(IntegrationAdminGuard.DeniedDetail);
        }

        return workspaceId;
    }

    private static void RequireWrite(ClaimsPrincipal user)
    {
        if (!user.CanWrite())
        {
            throw new McpException("Esta chave é só de leitura. Gere uma chave de leitura e escrita em Configurações do workspace, Integrações.");
        }
    }

    private static WorkItemActor Actor(ClaimsPrincipal user) =>
        new(user.GetKeyCreatorUserId(), $"Assistente via \"{user.GetKeyName()}\"");

    private static Services.Webhooks.EventActor EventActorOf(ClaimsPrincipal user) =>
        new(user.GetKeyCreatorUserId(), $"Assistente via \"{user.GetKeyName()}\"");

    private static string CommentError(CommentOutcome outcome) => outcome.Status switch
    {
        CommentOutcomeStatus.NotFound => "Comentário não encontrado neste workspace.",
        CommentOutcomeStatus.NotAuthor => "A chave só edita ou exclui comentários de quem a gerou.",
        _ => outcome.Error ?? "Comentário inválido.",
    };

    private static SprintResponse SprintResult(StructureOutcome<Sprint> outcome, string notFound) => outcome.Status switch
    {
        StructureOutcomeStatus.Ok => SprintEndpoints.ToResponse(outcome.Value!),
        StructureOutcomeStatus.NotFound => throw new McpException(notFound),
        _ => throw new McpException(outcome.ErrorText),
    };

    private static string Errors(WorkItemOutcome outcome) =>
        outcome.Errors is null
            ? "A tarefa não pôde ser gravada."
            : string.Join(" ", outcome.Errors.Select(e => $"{e.Key}: {string.Join(" ", e.Value)}"));
}
