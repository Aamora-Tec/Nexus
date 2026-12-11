using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Nexus.Domain.Collab;
using Nexus.Domain.Entities;
using Nexus.Infrastructure.Data;
using Nexus.Web.Services.Collab;

namespace Nexus.Web.Services;

/// <summary>Quem age: a conta e se ela é Owner/Admin agora (para excluir página de outra pessoa).</summary>
public sealed record DocActor(string? UserId, bool IsAdmin);

// Documentos do workspace pela API e pelo MCP (#210). O texto entra e sai como texto puro, uma
// linha por parágrafo. A gravação passa pelo DocCollabService, o sequenciador da edição
// colaborativa: quem está com o documento aberto recebe a mudança como mais uma operação, e o
// HTML do modo leitura é regravado na revisão que a operação criou.
public class DocService(
    IDbContextFactory<AppDbContext> dbFactory,
    DocCollabService collab,
    AttachmentStorageService? storage = null)
{
    public const int MaxTitleLength = 200;
    public const int MaxContentLength = 200_000;
    private const int MaxAttempts = 3;

    public async Task<IReadOnlyList<DocPage>> ListAsync(Guid workspaceId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.DocPages.AsNoTracking()
            .Where(d => d.WorkspaceId == workspaceId)
            .Include(d => d.CreatedByUser)
            .OrderByDescending(d => d.UpdatedAtUtc ?? d.CreatedAtUtc)
            .Take(500)
            .ToListAsync(ct);
    }

    public async Task<DocPage?> GetAsync(Guid workspaceId, Guid docId, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.DocPages.AsNoTracking()
            .Include(d => d.CreatedByUser)
            .FirstOrDefaultAsync(d => d.Id == docId && d.WorkspaceId == workspaceId, ct);
    }

    public async Task<StructureOutcome<DocPage>> CreateAsync(Guid workspaceId, string? title, string? content, string? userId, CancellationToken ct = default)
    {
        var errors = Validate(title, content, creating: true);
        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        var doc = new DocPage
        {
            Id = Guid.NewGuid(),
            WorkspaceId = workspaceId,
            Title = title!.Trim(),
            Type = DocPageType.Text,
            CreatedByUserId = userId,
            CreatedAtUtc = DateTime.UtcNow,
        };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            db.DocPages.Add(doc);
            await db.SaveChangesAsync(ct);
        }

        if (!string.IsNullOrEmpty(content) && await WriteContentAsync(workspaceId, doc.Id, content, userId, ct) is { } error)
        {
            Add(errors, "content", error);
            return Invalid(errors);
        }

        return new(StructureOutcomeStatus.Ok, (await GetAsync(workspaceId, doc.Id, ct))!);
    }

    /// <param name="title">Null mantém.</param>
    /// <param name="content">Null mantém; informado substitui o texto inteiro (só página de texto).</param>
    public async Task<StructureOutcome<DocPage>> UpdateAsync(Guid workspaceId, Guid docId, string? title, string? content, string? userId, CancellationToken ct = default)
    {
        var errors = Validate(title, content, creating: false);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var doc = await db.DocPages.FirstOrDefaultAsync(d => d.Id == docId && d.WorkspaceId == workspaceId, ct);
        if (doc is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (content is not null && doc.Type != DocPageType.Text)
        {
            Add(errors, "content", "Só páginas de texto têm o conteúdo editado pela API. Planilhas e arquivos importados só mudam de título.");
        }

        if (errors.Count > 0)
        {
            return Invalid(errors);
        }

        if (title is not null && title.Trim() != doc.Title)
        {
            doc.Title = title.Trim();
            doc.UpdatedByUserId = userId;
            doc.UpdatedAtUtc = DateTime.UtcNow;
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Uma operação de edição entrou no meio (Revision é token de concorrência): tenta uma vez de novo.
                await db.Entry(doc).ReloadAsync(ct);
                doc.Title = title.Trim();
                await db.SaveChangesAsync(ct);
            }
        }

        if (content is not null && await WriteContentAsync(workspaceId, docId, content, userId, ct) is { } error)
        {
            Add(errors, "content", error);
            return Invalid(errors);
        }

        return new(StructureOutcomeStatus.Ok, (await GetAsync(workspaceId, docId, ct))!);
    }

    /// <summary>Autor da página, ou Owner/Admin. Mensagens de chat que citavam a página perdem a referência.</summary>
    public async Task<StructureOutcome<DocPage>> DeleteAsync(Guid workspaceId, Guid docId, DocActor actor, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var doc = await db.DocPages.FirstOrDefaultAsync(d => d.Id == docId && d.WorkspaceId == workspaceId, ct);
        if (doc is null)
        {
            return new(StructureOutcomeStatus.NotFound);
        }

        if (!actor.IsAdmin && (actor.UserId is null || doc.CreatedByUserId != actor.UserId))
        {
            var errors = new Dictionary<string, List<string>>();
            Add(errors, "", "Só quem criou a página, ou um Owner/Admin, exclui.");
            return new(StructureOutcomeStatus.Forbidden, doc, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
        }

        // ChatMessage.ReferencedDocPageId é Restrict: a citação sai antes.
        var mentions = await db.ChatMessages.Where(m => m.ReferencedDocPageId == docId).ToListAsync(ct);
        mentions.ForEach(m => m.ReferencedDocPageId = null);
        db.DocPages.Remove(doc);
        await db.SaveChangesAsync(ct);
        if (doc.Type == DocPageType.File && doc.FileStoragePath is not null)
        {
            storage?.Delete(doc.FileStoragePath);
        }

        return new(StructureOutcomeStatus.Ok, doc);
    }

    /// <summary>O texto puro da página: do Delta, quando há; senão, do HTML.</summary>
    public static string? PlainText(DocPage doc)
    {
        if (doc.Type != DocPageType.Text)
        {
            return null;
        }

        if (doc.DeltaJson is not null)
        {
            var text = string.Concat(DeltaJson.Parse(doc.DeltaJson).Ops.Where(o => o.IsTextInsert).Select(o => o.Text));
            return text.EndsWith('\n') ? text[..^1] : text;
        }

        if (string.IsNullOrWhiteSpace(doc.ContentHtml))
        {
            return "";
        }

        var withBreaks = System.Text.RegularExpressions.Regex.Replace(doc.ContentHtml, "</p>|<br\\s*/?>|</li>|</h[1-6]>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var stripped = System.Text.RegularExpressions.Regex.Replace(withBreaks, "<[^>]+>", "");
        return WebUtility.HtmlDecode(stripped).TrimEnd('\n');
    }

    // Substitui o documento inteiro por uma única operação: apaga o que havia e insere o texto.
    // "Atrasado" só quer dizer que alguém editou no meio; como a operação é o documento todo,
    // basta remontá-la sobre a revisão nova.
    private async Task<string?> WriteContentAsync(Guid workspaceId, Guid docId, string content, string? userId, CancellationToken ct)
    {
        var text = Normalize(content);
        var clientId = Guid.NewGuid();
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var snapshot = await collab.LoadAsync(workspaceId, docId, ct);
            if (snapshot is null)
            {
                return "Página de texto não encontrada.";
            }

            DocSubmitResult result;
            if (snapshot.NeedsSeed)
            {
                // Documento de antes da edição colaborativa: a semeadura já é o texto novo.
                result = await collab.SubmitAsync(workspaceId, docId, userId, clientId, attempt + 1, 0,
                    DeltaJson.Serialize(new Delta().Insert(text + "\n")), isSeed: true, ct);
            }
            else
            {
                var current = snapshot.Document is null ? DocDeltaPolicy.EmptyDocument() : DeltaJson.Parse(snapshot.Document);
                var change = new Delta().Insert(text + "\n").Delete(current.Length());
                result = await collab.SubmitAsync(workspaceId, docId, userId, clientId, attempt + 1, snapshot.Revision,
                    DeltaJson.Serialize(change), isSeed: false, ct);
            }

            switch (result.Status)
            {
                case "ack":
                    await collab.SaveHtmlAsync(workspaceId, docId, result.Revision!.Value, ToHtml(text), ct);
                    return null;
                case "rejected":
                    return result.Error ?? "Conteúdo recusado.";
                default:
                    continue; // behind, seeded, busy, resync: relê e tenta de novo
            }
        }

        return "O documento está sendo editado agora; tente de novo em instantes.";
    }

    private static string Normalize(string content) => content.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');

    private static string ToHtml(string text)
    {
        var html = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            html.Append(line.Length == 0 ? "<p><br></p>" : $"<p>{WebUtility.HtmlEncode(line)}</p>");
        }

        return html.ToString();
    }

    private static Dictionary<string, List<string>> Validate(string? title, string? content, bool creating)
    {
        var errors = new Dictionary<string, List<string>>();
        if (creating || title is not null)
        {
            var trimmed = title?.Trim() ?? "";
            if (trimmed.Length == 0)
            {
                Add(errors, "title", "Informe o título.");
            }
            else if (trimmed.Length > MaxTitleLength)
            {
                Add(errors, "title", $"O título pode ter no máximo {MaxTitleLength} caracteres.");
            }
        }

        if (content?.Length > MaxContentLength)
        {
            Add(errors, "content", $"O texto pode ter no máximo {MaxContentLength} caracteres.");
        }

        return errors;
    }

    private static void Add(Dictionary<string, List<string>> errors, string field, string message)
    {
        if (!errors.TryGetValue(field, out var list))
        {
            errors[field] = list = [];
        }

        list.Add(message);
    }

    private static StructureOutcome<DocPage> Invalid(Dictionary<string, List<string>> errors) =>
        new(StructureOutcomeStatus.Invalid, Errors: errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
}
