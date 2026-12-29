using Dapper;
using MolaGPT.Core.Chat.Tools;

namespace MolaGPT.Storage.Repositories;

public sealed record DispatchTask(string Id, string ParentId, string ChildId, ToolPermissionMode Mode,
    string Status, long CreatedAt, long? EndedAt, long? DeliveredAt);

public sealed record DispatchCard
{
    public bool IsDetail { get; init; }
    public string? WorkDir { get; init; }
    public string CreatedText => LocalTime(CreatedAt);
    public string? EndedText => EndedAt is long end ? LocalTime(end) : null;
    private static string LocalTime(long time) =>
        DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
    public long Cursor { get; init; }
    public string Id { get; init; } = "";
    public string ChildId { get; init; } = "";
    public string Status { get; init; } = "";
    public string Title { get; init; } = "";
    public string? ModelId { get; init; }
    public string? ProviderId { get; init; }
    public string? Failure { get; init; }
    public string? WaitReason { get; init; }
    public string Report { get; init; } = "";
    public string Workspace { get; init; } = "";
    public long CreatedAt { get; init; }
    public long? EndedAt { get; init; }
    public bool Archived { get; init; }
    public bool Stalled { get; init; }
    public bool CanStop { get; init; }
    public bool CanResume { get; init; }
    public bool IsActive => EndedAt is null;
    public bool CanRetry => !IsActive && Report is "blocked" or "deferred";
    public bool CanArchive => !IsActive && Report is "manual" or "cancelled" or "delivered";
    public string ProviderName => Core.Chat.Agents.External.ExternalAgents.NameOfProvider(ProviderId) ?? "MolaGPT";
    public string Label => $"{ProviderName} · {Title}";
    public bool IsCompleted => Status == "completed" && !CanRetry;
    public bool IsWarning => CanRetry || Stalled || Status == "waiting";
    public bool IsFailure => Status is "failed" or "interrupted" or "unknown";
    public string OpenLabel => Status == "waiting" && WaitReason == "question" ? "回答问题" : "打开子对话";
    public bool AwaitsApproval => Status == "waiting" && WaitReason == "approval";
    public bool Grouped { get; init; }
    public string ReportMode => Report == "manual" ? "手动查看" : Grouped ? "合并回报" : "逐个回报";
    public string StopLabel => Status == "queued" ? "取消排队" : "停止";
    public string RetryLabel => Report == "deferred" ? "继续回报" : "重新回报";
    public bool NeedsAttention => !Archived && (IsWarning || IsFailure);
    public string StateText => Stalled ? "暂无进展" : Status switch
    {
        "waiting" => WaitReason == "approval" ? "待审批" : "待回答", "running" => "运行中",
        "queued" => "排队中", "failed" => "失败", "interrupted" => "已中断",
        "completed" => "已完成", "stopped" => "已停止", _ => "状态未知"
    };
    public string? WorkspaceText => Workspace switch
        { "worktree" => "独立工作树", "shared" => "共享目录", "separate" => "独立目录", _ => null };
    public string Detail => string.Join(" · ", new[] { ReportMode, ModelId == "default" ? null : ModelId, WorkspaceText, ReportText }.Where(s => !string.IsNullOrEmpty(s)));
    public string ArchiveAction => Archived ? "restore" : "archive";
    public string ArchiveLabel => Archived ? "移出归档" : "归档";
    public string? FailureText => Failure switch
    {
        "auth_required" => "需要登录", "permission_denied" => "权限不足", "workspace_missing" => "工作目录不可用",
        "budget_exceeded" => "已达自动运行上限", "cli_unavailable" => "引擎不可用", "connection" => "连接中断",
        "interrupted" => "应用关闭时任务未结束", "unconfirmed" => "未收到结束状态",
        null => null, _ => "执行失败，请查看来源对话"
    };
    public string ReportText => IsActive ? "" : Report switch
    {
        "pending" => "待回报", "sending" => "回报中", "deferred" => "回报已暂缓",
        "blocked" => "回报未确认", "delivered" => "已回报", "cancelled" => "回报已取消", _ => ""
    };
}

public sealed partial class ConversationRepository
{
    private const string TaskColumns = """
        SELECT id AS Id, parent_id AS ParentId, child_id AS ChildId, mode AS Mode,
               status AS Status, created_at AS CreatedAt, ended_at AS EndedAt, delivered_at AS DeliveredAt
          FROM agent_tasks
        """;

    public DispatchTask[] PendingNotices(string parentId, bool user = false, bool idle = true)
    {
        using var conn = _db.Open();
        return conn.Query<DispatchTask>(TaskColumns + """
             WHERE parent_id=@parentId AND delivered_at IS NULL AND cancelled_at IS NULL
               AND ended_at IS NOT NULL AND (report_state='pending' OR (@user AND report_state='deferred'))
               AND (report_group IS NULL OR (@idle AND NOT EXISTS (
                   SELECT 1 FROM agent_tasks sibling WHERE sibling.parent_id=@parentId
                   AND sibling.report_group=agent_tasks.report_group AND sibling.ended_at IS NULL)))
             ORDER BY created_at
            """, new { parentId, user, idle }).ToArray();
    }

    public Dictionary<string, object> LatestDispatches(string parentId, string[] children)
    {
        using var conn = _db.Open();
        return conn.Query<(string Child, string Id, string Status)>("""
            SELECT c.value, t.id, t.status FROM json_each(@keys) c JOIN agent_tasks t ON t.rowid=(
                SELECT rowid FROM agent_tasks WHERE parent_id=@parentId AND child_id=c.value ORDER BY rowid DESC LIMIT 1)
            """, new { parentId, keys = System.Text.Json.JsonSerializer.Serialize(children) })
            .ToDictionary(t => t.Child, t => (object)new { task_id = t.Id, status = t.Status });
    }

    // A single grouped read for sidebar rows, including persisted states after restart.
    public Dictionary<string, string> DispatchAlerts(string? parent = null)
    {
        using var conn = _db.Open();
        return conn.Query<(string Parent, int Priority)>("""
            SELECT t.parent_id, MAX(CASE
                WHEN t.stalled THEN 4
                WHEN t.report_state IN ('blocked','deferred') THEN 3
                WHEN t.status IN ('failed','interrupted','unknown') THEN 2
                ELSE 1 END)
            FROM agent_tasks t JOIN conversations child ON child.id=t.child_id
            WHERE t.archived_at IS NULL AND child.deleted_at IS NULL AND (@parent IS NULL OR t.parent_id=@parent)
              AND (t.stalled=1 OR t.report_state IN ('blocked','deferred')
                   OR t.status IN ('failed','interrupted','unknown')
                   OR (t.ended_at IS NOT NULL AND t.report_state IN ('sending','pending')))
            GROUP BY t.parent_id
            """, new { parent }).ToDictionary(r => r.Parent, r => r.Priority switch
            {
                4 => "暂无进展", 3 => "待回报", 2 => "需关注", _ => "回报中"
            });
    }

    private const string Attention = """
        t.archived_at IS NULL AND (t.status IN ('failed','unknown','interrupted','waiting')
            OR t.stalled OR t.report_state IN ('blocked','deferred'))
        """;

    public (bool Available, int AttentionCount) DispatchSummary(string parentId, Func<string?, bool> allowed)
    {
        using var conn = _db.Open();
        var groups = conn.Query<(string? Provider, int Alerts)>($"""
            SELECT c.provider_id, SUM(CASE WHEN {Attention} THEN 1 ELSE 0 END)
            FROM agent_tasks t JOIN conversations c ON c.id=t.child_id
            WHERE t.parent_id=@parentId AND c.deleted_at IS NULL
            GROUP BY c.provider_id
            """, new { parentId }).Where(x => allowed(x.Provider)).ToArray();
        return (groups.Length > 0, groups.Sum(x => x.Alerts));
    }

    public bool HasPendingGroup(string parentId)
    {
        using var conn = _db.Open();
        return conn.ExecuteScalar<bool>("SELECT EXISTS(SELECT 1 FROM agent_tasks WHERE parent_id=@parentId AND report_group IS NOT NULL AND report_state='pending' AND ended_at IS NOT NULL AND delivered_at IS NULL AND cancelled_at IS NULL)", new { parentId });
    }

    private const string CardColumns = """
        SELECT t.rowid AS Cursor, t.id, t.child_id AS ChildId, t.status, t.created_at AS CreatedAt,
               t.ended_at AS EndedAt, c.provider_id AS ProviderId, COALESCE(t.model_snapshot,c.model_id) AS ModelId,
               c.title, c.work_dir AS WorkDir, t.failure, t.wait_reason AS WaitReason, t.report_state AS Report, t.report_group IS NOT NULL AS Grouped, t.stalled,
               t.status IN ('interrupted','failed') AND t.pending_input IS NOT NULL AND t.archived_at IS NULL
                   AND t.report_state!='sending' AS CanResume,
               t.archived_at IS NOT NULL AS Archived, COALESCE(t.workspace,'unknown') AS Workspace,
               t.ended_at IS NULL AND (t.status='queued' OR NOT EXISTS (
                   SELECT 1 FROM agent_tasks a WHERE a.child_id=t.child_id AND a.ended_at IS NULL
                   AND a.status!='queued' AND a.id!=t.id)) AS CanStop
        FROM agent_tasks t JOIN conversations c ON c.id=t.child_id
        WHERE c.deleted_at IS NULL AND t.parent_id=@parentId
        """;

    public IReadOnlyList<DispatchCard> DispatchCards(string parentId, string filter = "recent",
        long before = long.MaxValue, string[]? ids = null, Func<string?, bool>? allowed = null)
    {
        using var conn = _db.Open();
        // Apply visibility before LIMIT, including the inner window of recent results.
        if (allowed != null) conn.CreateFunction("dispatch_visible", allowed);
        var visible = allowed == null ? "" : " AND dispatch_visible(c.provider_id)";
        var clause = filter switch
        {
            "active" => "AND (t.ended_at IS NULL OR t.report_state IN ('blocked','deferred','sending','pending')) ORDER BY t.rowid DESC",
            "recent" => $"""
                AND t.rowid IN (
                    SELECT rowid FROM agent_tasks WHERE parent_id=@parentId AND ended_at IS NULL
                    UNION SELECT rowid FROM agent_tasks WHERE parent_id=@parentId AND delivered_at IS NULL
                        AND cancelled_at IS NULL AND ended_at IS NOT NULL
                    UNION SELECT rowid FROM (SELECT t.rowid AS rowid FROM agent_tasks t JOIN conversations c ON c.id=t.child_id
                        WHERE t.parent_id=@parentId AND c.deleted_at IS NULL{visible}
                        AND t.ended_at IS NOT NULL AND t.archived_at IS NULL ORDER BY t.rowid DESC LIMIT 32))
                ORDER BY t.rowid DESC
                """,
            "references" => "AND t.id IN (SELECT value FROM json_each(@keys))",
            "history" => "AND t.ended_at IS NOT NULL AND t.archived_at IS NULL AND t.rowid < @before ORDER BY t.rowid DESC LIMIT 33",
            "archive" => "AND t.archived_at IS NOT NULL AND t.rowid < @before ORDER BY t.rowid DESC LIMIT 33",
            "attention" => $"AND {Attention} AND t.rowid < @before ORDER BY t.rowid DESC LIMIT 33",
            _ => throw new ArgumentException("无效的任务筛选。")
        };
        return conn.Query<DispatchCard>(CardColumns + visible + " " + clause, new
        {
            parentId, before, keys = System.Text.Json.JsonSerializer.Serialize(ids)
        }).AsList();
    }

    public bool ChangeDispatch(string parentId, string id, string action, string[]? tidyProviders = null)
    {
        using var conn = _db.Open();
        if (action == "tidy")
            return conn.Execute("""
                UPDATE agent_tasks SET archived_at=@now WHERE parent_id=@parentId AND archived_at IS NULL
                    AND ended_at IS NOT NULL AND report_state IN ('delivered','cancelled','manual')
                    AND (@providers IS NULL OR child_id IN (
                        SELECT id FROM conversations WHERE deleted_at IS NULL
                            AND provider_id IN (SELECT value FROM json_each(@providers))))
                """, new { parentId, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    providers = tidyProviders is null ? null : System.Text.Json.JsonSerializer.Serialize(tidyProviders) }) > 0;
        var change = action switch
        {
            "retry" => "SET report_state='pending' WHERE report_state IN ('blocked','deferred') AND cancelled_at IS NULL AND delivered_at IS NULL",
            "archive" => "SET archived_at=@now WHERE archived_at IS NULL AND report_state IN ('delivered','cancelled','manual')",
            "restore" => "SET archived_at=NULL WHERE archived_at IS NOT NULL",
            "dismiss" => "SET cancelled_at=@now, report_state='cancelled' WHERE report_state IN ('blocked','deferred','pending')",
            _ => throw new ArgumentException("无效的任务操作。")
        };
        return conn.Execute("UPDATE agent_tasks " + change + " AND ended_at IS NOT NULL AND parent_id=@parentId AND id=@id",
            new { parentId, id, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }) == 1;
    }

    public void SetReportState(string[] ids, string state)
    {
        if (ids.Length == 0) return;
        using var conn = _db.Open();
        conn.Execute("""
            UPDATE agent_tasks SET report_state=@state WHERE id IN @ids
            AND cancelled_at IS NULL AND delivered_at IS NULL AND ended_at IS NOT NULL
            AND (report_state='sending' OR @state IN ('sending','deferred'))
            """, new { ids, state });
    }

    public IReadOnlyList<(string Parent, bool Pending)> ResolveDispatches(string[] ids, string status)
    {
        if (ids.Length == 0 || status == "unknown") return [];
        using var conn = _db.Open();
        // Only a sending report can be acknowledged. A late result invalidates that
        // acknowledgement and queues the corrected status once, even during delivery.
        return conn.Query<(string Parent, bool Pending)>("""
            UPDATE agent_tasks SET status=@status, failure=CASE WHEN @status='failed' THEN 'failed' END,
                report_state=CASE WHEN report_state IN ('sending','delivered') AND cancelled_at IS NULL
                    AND archived_at IS NULL THEN 'pending' ELSE report_state END,
                delivered_at=CASE WHEN report_state='delivered' AND cancelled_at IS NULL
                    AND archived_at IS NULL THEN NULL ELSE delivered_at END
            WHERE id IN @ids AND status='unknown'
            RETURNING parent_id, report_state='pending' AND delivered_at IS NULL AND cancelled_at IS NULL
            """, new { ids, status }).GroupBy(t => t.Parent).Select(g => (g.Key, g.Any(t => t.Pending))).ToArray();
    }

    public void SetStalled(string[] ids, bool stalled)
    {
        using var conn = _db.Open();
        conn.Execute("UPDATE agent_tasks SET stalled=@stalled WHERE id IN @ids AND ended_at IS NULL AND status='running'", new { ids, stalled });
    }

    public bool CancelDispatchNotices(string parentId, string? taskId = null)
    {
        using var conn = _db.Open();
        return conn.Execute("""
            UPDATE agent_tasks SET cancelled_at=@now, report_state='cancelled'
            WHERE parent_id=@parentId AND (@taskId IS NULL OR id=@taskId) AND delivered_at IS NULL AND cancelled_at IS NULL
            """, new { parentId, taskId, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }) != 0;
    }

    public void InterruptDispatches()
    {
        using var conn = _db.Open();
        conn.Execute("""
            UPDATE agent_tasks SET status='interrupted', failure='interrupted', ended_at=@now, stalled=0, wait_reason=NULL WHERE ended_at IS NULL;
            UPDATE agent_tasks SET pending_input=NULL WHERE status='interrupted' AND cancelled_at IS NOT NULL;
            UPDATE agent_tasks SET report_state='blocked' WHERE report_state='sending';
            UPDATE agent_tasks SET report_state='deferred' WHERE report_state='pending' AND delivered_at IS NULL;
            """,
            new { now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public sealed record InterruptedDispatch(string Child, string Input, ToolPermissionMode Mode, bool Report, string? Group);

    public InterruptedDispatch? InterruptedInput(string parent, string id)
    {
        using var conn = _db.Open();
        var row = conn.QuerySingleOrDefault<(string Child, string Input, ToolPermissionMode Mode, bool Report, string? Group)>("""
            SELECT child_id, pending_input, mode, report_state NOT IN ('manual','cancelled'), report_group
            FROM agent_tasks WHERE parent_id=@parent AND id=@id AND status IN ('interrupted','failed')
                AND pending_input IS NOT NULL AND archived_at IS NULL AND report_state!='sending'
            """, new { parent, id });
        return row.Child is null ? null : new(row.Child, row.Input, row.Mode, row.Report, row.Group);
    }

    public void AddDispatch(DispatchTask task, string? group = null, string workspace = "shared", string? model = null,
        string? input = null, string? resumedFrom = null)
    {
        using var conn = _db.Open();
        using var tx = conn.BeginTransaction();
        if (resumedFrom is not null && conn.Execute("""
            UPDATE agent_tasks SET pending_input=NULL,
                cancelled_at=CASE WHEN delivered_at IS NULL THEN @now ELSE cancelled_at END,
                report_state=CASE WHEN delivered_at IS NULL THEN 'cancelled' ELSE report_state END
            WHERE id=@resumedFrom AND parent_id=@ParentId AND child_id=@ChildId AND status IN ('interrupted','failed')
                AND pending_input IS NOT NULL AND archived_at IS NULL AND report_state!='sending'
            """, new { resumedFrom, task.ParentId, task.ChildId, now = task.CreatedAt }, tx) != 1)
            throw new InvalidOperationException("任务已恢复或状态已更新。");
        // Restart deferred the entire group, including results that were already ready.
        if (resumedFrom is not null && group is not null && task.DeliveredAt is null)
            conn.Execute("""
                UPDATE agent_tasks SET report_state='pending'
                WHERE parent_id=@ParentId AND report_group=@groupKey AND report_state='deferred'
                    AND cancelled_at IS NULL AND delivered_at IS NULL
                """, new { task.ParentId, groupKey = group }, tx);
        conn.Execute("""
            INSERT INTO agent_tasks (id, parent_id, child_id, mode, status, created_at, delivered_at,
                report_state, report_group, workspace, model_snapshot, pending_input, resumed_from)
              VALUES (@Id, @ParentId, @ChildId, @Mode, @Status, @CreatedAt, @DeliveredAt,
                CASE WHEN @DeliveredAt IS NULL THEN 'pending' ELSE 'manual' END, @groupKey, @workspace, @model, @input, @resumedFrom)
            """, new { task.Id, task.ParentId, task.ChildId, Mode = task.Mode.ToString(), task.Status, task.CreatedAt, task.DeliveredAt, groupKey = group, workspace, model, input, resumedFrom }, tx);
        tx.Commit();
    }

    /// <summary>Where each task received by a conversation starts and ends in its history.</summary>
    public List<(string Id, string Parent, string Status, string? Start, string? Result)> DispatchMessages(string child)
    {
        using var conn = _db.Open();
        return conn.Query<(string, string, string, string?, string?)>("""
            SELECT id, parent_id, status, start_message_id, result_message_id FROM agent_tasks WHERE child_id=@child
            """, new { child }).AsList();
    }

    public void StartDispatch(string id, string messageId)
    {
        using var conn = _db.Open();
        conn.Execute("UPDATE agent_tasks SET start_message_id=@messageId WHERE id=@id", new { id, messageId });
    }

    public bool UpdateDispatch(DispatchTask task, string? failure = null, bool cancelReport = false, string? waitReason = null,
        string? resultMessage = null)
    {
        using var conn = _db.Open();
        return conn.ExecuteScalar<bool>("""
            UPDATE agent_tasks SET status=@Status, mode=@mode, ended_at=@EndedAt, failure=@failure,
                result_message_id=@resultMessage,
                wait_reason=@waitReason, stalled=0,
                pending_input=CASE WHEN @EndedAt IS NULL OR
                    (@Status='failed' AND resumed_from IS NOT NULL AND NOT @cancelReport AND cancelled_at IS NULL)
                    THEN pending_input END,
                report_state=CASE WHEN @cancelReport THEN 'cancelled' ELSE report_state END,
                cancelled_at=CASE WHEN @cancelReport THEN @EndedAt ELSE cancelled_at END
            WHERE id=@Id AND ended_at IS NULL
            RETURNING ended_at IS NOT NULL AND delivered_at IS NULL AND cancelled_at IS NULL
            """, new { task.Id, task.Status, mode = task.Mode.ToString(), task.EndedAt, failure, cancelReport, waitReason, resultMessage });
    }

    public void MarkDispatchesDelivered(string[] ids, bool readDirectly = false)
    {
        if (ids.Length == 0) return;
        using var conn = _db.Open();
        conn.Execute("""
            UPDATE agent_tasks SET delivered_at=@now, report_state='delivered'
            WHERE id IN @ids AND report_state=@expected AND delivered_at IS NULL AND cancelled_at IS NULL
            """, new { ids, expected = readDirectly ? "pending" : "sending", now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
    }

    public IReadOnlyList<string> ChildIds(string parentId)
    {
        using var conn = _db.Open();
        return conn.Query<string>("SELECT id FROM conversations WHERE parent_id=@parentId AND deleted_at IS NULL", new { parentId }).AsList();
    }
}
