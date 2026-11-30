# Modelagem: casos de uso e modelo de dados

Esta página reúne os dois diagramas de modelagem do Nexus, os mesmos que aparecem no artigo do TCC:
o diagrama de casos de uso, com os cinco atores do sistema, e um recorte do Diagrama
Entidade-Relacionamento (DER) com as entidades centrais. Os diagramas estão em Mermaid e são
renderizados pelo próprio GitLab. A lista completa de entidades, enumerados e decisões de modelagem
está na página [Modelo de Dados](https://gitlab.com/senac-projetos-de-desenvolvimento/2025-pedro-gentil/tcc_2/nexus/-/wikis/Modelo-de-Dados)
da wiki.

## Atores

| Ator | Quem é |
|---|---|
| **Visitante** | Usuário não autenticado: vê a landing page e as páginas legais e passa pelo cadastro ou login. |
| **Membro** | Usuário autenticado vinculado a um ou mais workspaces. |
| **Administrador do workspace** | Owner ou Admin de um workspace: gestão de membros, configuração, contratos, integrações e plano. |
| **Administrador da instalação** | Só na edição Business self-hosted: cuida da licença, dos administradores e do Active Directory. |
| **Sistema externo / assistente de IA** | Um ERP, script ou assistente de IA que opera por chave de API ou pelo servidor MCP, sem sessão de usuário. |

## Diagrama de casos de uso

```mermaid
flowchart LR
    subgraph Atores
        direction TB
        V[Visitante]
        M[Membro]
        A[Administrador<br/>do workspace]
        I[Administrador<br/>da instalação]
        E[Sistema externo /<br/>assistente de IA]
    end
    subgraph Nexus
        direction TB
        UC1([Autenticar-se])
        UC2([Gerenciar tarefas])
        UC3([Planejar sprint])
        UC4([Conversar no chat])
        UC5([Editar docs em conjunto])
        UC6([Apontar horas])
        UC7([Gerenciar membros])
        UC8([Gerar chave / webhook])
        UC9([Gerir licença e AD])
        UC10([Operar tarefas pela API])
    end
    V --> UC1
    M --> UC1
    M --> UC2
    M --> UC3
    M --> UC4
    M --> UC5
    M --> UC6
    A --> UC2
    A --> UC7
    A --> UC8
    I --> UC9
    E --> UC10
```

O Administrador do workspace herda tudo o que o Membro faz; o diagrama mostra só o que é exclusivo dele.

## Casos de uso por ator

| Ator | Caso de uso |
|---|---|
| Visitante | Cadastrar-se / autenticar-se (senha, 2FA, passkey ou senha da rede) |
| Membro | Gerenciar tarefas (Lista, Kanban, Backlog, Calendário, Gantt) |
| Membro | Planejar sprint e acompanhar burndown |
| Membro | Comentar e anexar arquivos em uma tarefa |
| Membro | Conversar no canal, em conversa direta ou em grupo |
| Membro | Editar documento ou planilha em conjunto |
| Membro | Importar arquivo como documento / exportar planilha |
| Membro | Apontar horas (cronômetro ou manual) e consultar saldo do contrato |
| Membro | Consultar dashboard, check-ins e realizar busca global |
| Membro | Assinar o feed iCalendar das próprias tarefas |
| Membro | Exercer direitos LGPD (exportar / excluir dados) |
| Administrador do workspace | Convidar / remover membro e alterar papel |
| Administrador do workspace | Configurar workflow, labels e campos customizados |
| Administrador do workspace | Cadastrar contratos e registrar o check-in semanal |
| Administrador do workspace | Gerar chaves de API e cadastrar webhooks |
| Administrador do workspace | Gerenciar plano e cobrança do workspace (nuvem) |
| Administrador da instalação | Instalar a chave de licença e acompanhar usuários ativos |
| Administrador da instalação | Configurar o Active Directory e promover administradores |
| Sistema externo | Consultar e criar tarefas, horas e check-ins pela API ou pelo MCP |
| Sistema externo | Receber webhooks de alteração de tarefas |

## Diagrama Entidade-Relacionamento (recorte)

O modelo é implementado no PostgreSQL via Entity Framework Core, com 38 entidades mapeadas (mais a
conta de usuário do ASP.NET Identity) e 19 tipos enumerados. Por legibilidade, o recorte abaixo mostra
as entidades centrais; entidades de apoio (`WorkItemComment`, `WorkItemAttachment`, `CustomFieldValue`,
`WebhookDelivery`, `AuditLogEntry`, tabelas de junção como `WorkItemLabel`) seguem o mesmo padrão de
relacionamento com sua entidade principal.

```mermaid
erDiagram
    ApplicationUser ||--o{ WorkspaceMember : participa
    Workspace ||--o{ WorkspaceMember : tem
    Workspace ||--o| WorkspaceSubscription : assina
    Workspace ||--o{ Space : contem
    Space ||--o{ TaskList : contem
    TaskList ||--o{ WorkItem : contem
    TaskList ||--o{ Sprint : planeja
    Sprint |o--o{ WorkItem : aloca
    ApplicationUser |o--o{ WorkItem : responsavel
    WorkItem |o--o{ TimeEntry : recebe
    WorkspaceContract |o--o{ TimeEntry : consome
    ApplicationUser ||--o{ TimeEntry : aponta
    Workspace ||--o{ WorkspaceContract : contrata
    Workspace ||--o{ WorkspaceCheckin : registra
    Workspace ||--o{ ChatConversation : tem
    ChatConversation ||--o{ ChatConversationMember : reune
    ChatConversation ||--o{ ChatMessage : registra
    Workspace ||--o{ DocPage : tem
    DocPage ||--o{ DocOperation : acumula
    Workspace ||--o{ WorkspaceApiKey : emite
    Workspace ||--o{ WorkspaceWebhook : cadastra
    ApplicationUser ||--o{ Notification : recebe
    InstanceSetting {
        string Key PK
        string Value
    }
```

### O que o recorte mostra

- **`Workspace` é a entidade central.** Todo conteúdo (spaces, listas, tarefas, sprints, conversas,
  documentos, contratos, horas, check-ins, chaves de API, webhooks, assinatura de plano) pertence a
  exatamente um workspace. É a base do isolamento multi-tenant (requisito RNF02): a autorização por
  recurso verifica o workspace de tudo que é lido ou alterado.
- **`WorkspaceMember` liga pessoa e workspace e carrega o papel** (`Owner`, `Admin` ou `Member`). A mesma
  pessoa pode ter papéis diferentes em workspaces diferentes.
- **As integrações têm o mesmo isolamento.** `WorkspaceApiKey` (da qual o banco guarda só o hash)
  pertence a um workspace e só enxerga ele; a API e o servidor MCP passam pelos mesmos handlers de
  autorização das pessoas, com a identidade da chave.
- **Duas entidades sustentam o tempo real.** `ChatConversation` distingue o canal do workspace, conversas
  diretas e grupos, com os participantes em `ChatConversationMember`; `DocOperation` é o log ordenado de
  alterações aceitas de cada `DocPage`, usado pela edição colaborativa (Transformação Operacional com
  sequenciador no servidor).
- **Horas nascem na tarefa.** `TimeEntry` aponta opcionalmente para um `WorkItem` e para um
  `WorkspaceContract`; o saldo do contrato é o contratado menos o apontado.
- **`InstanceSetting` é a única entidade fora do workspace**, por desenho: um par chave-valor da
  instalação inteira, onde a edição Business guarda a chave de licença, a data da primeira subida, a
  configuração do Active Directory (com a senha da conta de serviço cifrada) e os administradores da
  instalação.

## Por que a modelagem importou no desenvolvimento

- O DER com tudo pendurado no `Workspace` foi o que permitiu tratar isolamento multi-tenant como regra
  única de autorização, e não como verificação caso a caso; quando a API, os webhooks e o MCP entraram,
  herdaram esse isolamento sem código novo de permissão.
- Os casos de uso fixaram os papéis Owner, Admin e Membro e o ator Sistema externo. Esse ator é o motivo
  de a API e o MCP exporem exatamente as operações que um Membro ou Administrador faria pela tela, com as
  mesmas regras de negócio: uma regra violada vira uma mensagem que o sistema externo (ou o modelo de IA)
  lê e corrige.
- Índices únicos e tokens de concorrência que codificam invariantes do modelo (uma revisão por documento,
  um membro por pessoa e workspace, uma sprint ativa por lista) foram o remédio para as condições de
  corrida encontradas ao longo do projeto; entraram no desenho do schema, não só onde um bug apareceu.

As entidades vivem em `src/Nexus.Domain/Entities` e as configurações de mapeamento em
`src/Nexus.Infrastructure/Data`.
