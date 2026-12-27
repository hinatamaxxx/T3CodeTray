using System.Globalization;
using Microsoft.Data.Sqlite;

namespace T3CodeTray;

public sealed record ActiveWorkSnapshot(
    bool QuerySucceeded,
    int ActiveRunCount,
    int ActiveSubagentCount,
    int ActiveTurnCount,
    int ActiveWorkflowCount,
    IReadOnlyList<string> ActiveTopLevelThreadIds,
    string? Error = null,
    int ActiveAuxWorkCount = 0)
{
    /// <summary>
    /// True when any run / subagent / provider turn / workflow / auxiliary active execution is in progress.
    /// When the query failed this is also true so callers never assume idle by mistake.
    /// </summary>
    public bool HasActiveWork =>
        !QuerySucceeded ||
        ActiveRunCount > 0 || ActiveSubagentCount > 0 || ActiveTurnCount > 0 ||
        ActiveWorkflowCount > 0 || ActiveAuxWorkCount > 0;

    public bool IsConfirmedIdle => QuerySucceeded && !HasActiveWork;

    public static ActiveWorkSnapshot Unknown(string error) => new(false, 0, 0, 0, 0, Array.Empty<string>(), error);
}

/// <summary>
/// Strictly read-only inspection of T3 Code's statev2.sqlite.
/// Connections are opened with Mode=ReadOnly and Pooling=False and are closed immediately after each query.
/// </summary>
public sealed class ActiveWorkMonitor
{
    internal static readonly string[] TerminalRunStatuses =
        ["completed", "failed", "cancelled", "interrupted", "rolled_back"];

    internal static readonly string[] TerminalSubagentStatuses =
        ["completed", "failed", "cancelled", "interrupted", "idle"];

    internal static readonly string[] TerminalProviderThreadStatuses =
        ["idle", "not_loaded", "stopped", "completed", "failed", "cancelled", "interrupted"];

    internal static readonly string[] TerminalRuntimeRequestStatuses =
        ["resolved", "cancelled"];

    internal static readonly string[] TerminalWorkflowStatuses =
        ["completed", "failed", "cancelled", "interrupted", "succeeded", "idle", "stopped", "skipped"];

    internal static readonly string[] TerminalLaunchWorkflowStatuses =
        ["completed", "failed", "cancelled", "succeeded"];

    internal static readonly string[] ActiveOutboxStatuses =
        ["pending", "queued", "running", "in_progress", "leased"];

    internal const string DelegatedThreadPrefix = "thread:delegated-task:";
    internal const string SubagentThreadPrefix = "thread:subagent:";

    private readonly string _dbPath;

    public ActiveWorkMonitor(string dbPath)
    {
        _dbPath = dbPath;
    }

    public static ActiveWorkMonitor ForT3Home(string t3HomeDir) =>
        new(Path.Combine(t3HomeDir, "userdata", "statev2.sqlite"));

    public string DatabasePath => _dbPath;

    internal static string SqlStringList(IEnumerable<string> values) =>
        string.Join(",", values.Select(s => "'" + s + "'"));

    internal static bool IsActiveRunStatus(string status) =>
        !TerminalRunStatuses.Contains(status, StringComparer.OrdinalIgnoreCase);

    private SqliteConnection OpenReadOnly()
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 2
        };
        var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA busy_timeout = 2000; PRAGMA query_only = 1;";
            pragma.ExecuteNonQuery();
        }
        return conn;
    }

    public ActiveWorkSnapshot GetSnapshot()
    {
        if (!File.Exists(_dbPath))
        {
            return ActiveWorkSnapshot.Unknown("statev2.sqlite not found");
        }

        try
        {
            using var conn = OpenReadOnly();
            var terminalRuns = SqlStringList(TerminalRunStatuses);
            var terminalSubagents = SqlStringList(TerminalSubagentStatuses);
            var terminalProviderThreads = SqlStringList(TerminalProviderThreadStatuses);
            var terminalRuntimeRequests = SqlStringList(TerminalRuntimeRequestStatuses);
            var terminalWorkflows = SqlStringList(TerminalWorkflowStatuses);
            var terminalLaunchWorkflows = SqlStringList(TerminalLaunchWorkflowStatuses);
            var activeOutbox = SqlStringList(ActiveOutboxStatuses);

            var activeThreadIds = new List<string>();
            int runCount = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    $"SELECT r.thread_id FROM orchestration_v2_projection_runs r " +
                    $"LEFT JOIN orchestration_v2_projection_threads t ON t.thread_id = r.thread_id " +
                    $"WHERE r.status NOT IN ({terminalRuns}) AND t.deleted_at IS NULL";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    runCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            int subagentCount = 0;
            bool hasDeliveryState = TableHasColumn(conn, "orchestration_v2_projection_subagents", "completion_delivery_state");
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = hasDeliveryState
                    ? $"SELECT thread_id FROM orchestration_v2_projection_subagents " +
                      $"WHERE status NOT IN ({terminalSubagents}) OR completion_delivery_state IN ('pending','claimed')"
                    : $"SELECT thread_id FROM orchestration_v2_projection_subagents " +
                      $"WHERE status NOT IN ({terminalSubagents})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    subagentCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            int turnCount = 0;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText =
                    $"SELECT thread_id FROM orchestration_v2_projection_provider_turns " +
                    $"WHERE status NOT IN ({terminalRuns})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    turnCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            int workflowCount = 0;
            if (TableExists(conn, "workflow_runs"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT COUNT(*) FROM workflow_runs " +
                    $"WHERE ended_at IS NULL AND status NOT IN ({terminalWorkflows})";
                workflowCount += Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            if (TableExists(conn, "workflow_steps"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT COUNT(*) FROM workflow_steps " +
                    $"WHERE ended_at IS NULL AND status NOT IN ({terminalWorkflows})";
                workflowCount += Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            int auxCount = 0;

            if (TableExists(conn, "orchestration_v2_projection_run_attempts"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT ra.thread_id FROM orchestration_v2_projection_run_attempts ra " +
                    $"LEFT JOIN orchestration_v2_projection_threads t ON t.thread_id = ra.thread_id " +
                    $"WHERE ra.status NOT IN ({terminalRuns}) AND t.deleted_at IS NULL";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            if (TableExists(conn, "orchestration_v2_projection_provider_threads"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT pt.thread_id FROM orchestration_v2_projection_provider_threads pt " +
                    $"LEFT JOIN orchestration_v2_projection_threads t ON t.thread_id = pt.thread_id " +
                    $"WHERE pt.status NOT IN ({terminalProviderThreads}) AND t.deleted_at IS NULL";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            if (TableExists(conn, "orchestration_v2_projection_runtime_requests"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT rr.thread_id FROM orchestration_v2_projection_runtime_requests rr " +
                    $"LEFT JOIN orchestration_v2_projection_threads t ON t.thread_id = rr.thread_id " +
                    $"WHERE rr.resolved_at IS NULL AND rr.status NOT IN ({terminalRuntimeRequests}) AND t.deleted_at IS NULL";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            if (TableExists(conn, "orchestration_v2_thread_launch_workflows"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT thread_id FROM orchestration_v2_thread_launch_workflows " +
                    $"WHERE status NOT IN ({terminalLaunchWorkflows})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0))
                    {
                        activeThreadIds.Add(reader.GetString(0));
                    }
                }
            }

            if (TableExists(conn, "orchestration_v2_effect_outbox"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT thread_id FROM orchestration_v2_effect_outbox " +
                    $"WHERE status IN ({activeOutbox})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0))
                    {
                        activeThreadIds.Add(reader.GetString(0));
                    }
                }
            }

            if (TableExists(conn, "projection_thread_sessions"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"SELECT thread_id FROM projection_thread_sessions " +
                    $"WHERE status NOT IN ({terminalProviderThreads})";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0))
                    {
                        activeThreadIds.Add(reader.GetString(0));
                    }
                }
            }

            if (TableExists(conn, "projection_threads") &&
                TableHasColumn(conn, "projection_threads", "pending_approval_count") &&
                TableHasColumn(conn, "projection_threads", "pending_user_input_count"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT thread_id FROM projection_threads " +
                    "WHERE deleted_at IS NULL AND (pending_approval_count > 0 OR pending_user_input_count > 0)";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            // Detect background tool_call nodes (e.g. background shells/builds via t3_background_wait)
            // that outlive their parent run. Only scan this large table when all lighter checks report idle,
            // and restrict strictly to kind='tool_call' so historical orphaned todo_list rows never block idle.
            if (runCount == 0 && subagentCount == 0 && turnCount == 0 && workflowCount == 0 && auxCount == 0 &&
                TableExists(conn, "orchestration_v2_projection_nodes"))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    "SELECT n.thread_id FROM orchestration_v2_projection_nodes n " +
                    "LEFT JOIN orchestration_v2_projection_threads t ON t.thread_id = n.thread_id " +
                    "WHERE n.kind = 'tool_call' AND n.status IN ('pending','running','waiting') AND t.deleted_at IS NULL";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    auxCount++;
                    if (!reader.IsDBNull(0)) activeThreadIds.Add(reader.GetString(0));
                }
            }

            var topLevel = new List<string>();
            if (activeThreadIds.Count > 0)
            {
                var parentMap = LoadParentMap(conn);
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var threadId in activeThreadIds)
                {
                    var root = ResolveTopLevelThreadId(threadId, parentMap);
                    if (root is not null && seen.Add(root))
                    {
                        topLevel.Add(root);
                    }
                }
            }

            return new ActiveWorkSnapshot(true, runCount, subagentCount, turnCount, workflowCount, topLevel, null, auxCount);
        }
        catch (Exception ex)
        {
            return ActiveWorkSnapshot.Unknown($"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Returns which of the candidate top-level threads were interrupted (or failed) and are not running anymore.
    /// Returns null when the database could not be read.
    /// </summary>
    public IReadOnlyList<string>? GetInterruptedThreadsSince(IEnumerable<string> candidateThreadIds, DateTimeOffset? since = null)
    {
        var candidates = candidateThreadIds.Where(c => !string.IsNullOrWhiteSpace(c)).Distinct(StringComparer.Ordinal).ToList();
        if (candidates.Count == 0)
        {
            return Array.Empty<string>();
        }

        if (!File.Exists(_dbPath))
        {
            return null;
        }

        try
        {
            using var conn = OpenReadOnly();
            var childrenMap = LoadChildrenMap(conn);
            var result = new List<string>();

            foreach (var candidate in candidates)
            {
                if (IsThreadDeleted(conn, candidate))
                {
                    continue;
                }

                // The whole tree (thread + descendant subagent threads).
                var tree = CollectTree(candidate, childrenMap);

                bool anyActive = false;
                bool anyInterrupted = false;

                foreach (var threadId in tree)
                {
                    var latest = GetLatestRun(conn, threadId);
                    if (latest is null)
                    {
                        continue;
                    }

                    if (IsActiveRunStatus(latest.Value.Status))
                    {
                        anyActive = true;
                        break;
                    }

                    if (IsInterruptedStatus(latest.Value.Status) && IsAfter(latest.Value.Timestamp, since))
                    {
                        anyInterrupted = true;
                    }
                }

                if (anyActive)
                {
                    continue;
                }

                if (!anyInterrupted)
                {
                    anyInterrupted = HasInterruptedSubagent(conn, tree, since);
                }

                if (anyInterrupted)
                {
                    result.Add(candidate);
                }
            }

            return result;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsInterruptedStatus(string status) =>
        status is "interrupted" or "failed";

    private static bool IsAfter(string? timestamp, DateTimeOffset? since)
    {
        if (since is null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(timestamp))
        {
            // Unknown time: treat as eligible (rows without a timestamp are still in progress/aborted).
            return true;
        }

        return DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var ts)
            ? ts >= since.Value
            : true;
    }

    private static bool TableExists(SqliteConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name";
        cmd.Parameters.AddWithValue("$name", table);
        return cmd.ExecuteScalar() is not null;
    }

    private static bool TableHasColumn(SqliteConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsThreadDeleted(SqliteConnection conn, string threadId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT deleted_at FROM orchestration_v2_projection_threads WHERE thread_id = $id";
        cmd.Parameters.AddWithValue("$id", threadId);
        var value = cmd.ExecuteScalar();
        return value is not null && value is not DBNull;
    }

    private static (string Status, string? Timestamp)? GetLatestRun(SqliteConnection conn, string threadId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT status, COALESCE(completed_at, requested_at) FROM orchestration_v2_projection_runs " +
            "WHERE thread_id = $id ORDER BY ordinal DESC LIMIT 1";
        cmd.Parameters.AddWithValue("$id", threadId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read())
        {
            return null;
        }

        return (reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1));
    }

    private static bool HasInterruptedSubagent(SqliteConnection conn, IReadOnlyCollection<string> tree, DateTimeOffset? since)
    {
        foreach (var threadId in tree)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT status, COALESCE(completed_at, updated_at) FROM orchestration_v2_projection_subagents WHERE thread_id = $id";
            cmd.Parameters.AddWithValue("$id", threadId);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var status = reader.GetString(0);
                var ts = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (status == "interrupted" && IsAfter(ts, since))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>child_thread_id -> parent thread_id (from subagents table, plus thread lineage).</summary>
    private static Dictionary<string, string> LoadParentMap(SqliteConnection conn)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText =
                "SELECT child_thread_id, thread_id FROM orchestration_v2_projection_subagents WHERE child_thread_id IS NOT NULL";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var child = reader.GetString(0);
                var parent = reader.GetString(1);
                if (!string.Equals(child, parent, StringComparison.Ordinal))
                {
                    map[child] = parent;
                }
            }
        }

        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "SELECT thread_id, json_extract(payload_json, '$.lineage.parentThreadId') FROM orchestration_v2_projection_threads " +
                "WHERE json_valid(payload_json) AND json_extract(payload_json, '$.lineage.parentThreadId') IS NOT NULL";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var child = reader.GetString(0);
                var parent = reader.IsDBNull(1) ? null : reader.GetString(1);
                if (parent is not null && !map.ContainsKey(child) && !string.Equals(child, parent, StringComparison.Ordinal))
                {
                    map[child] = parent;
                }
            }
        }
        catch
        {
            // Lineage is optional; the subagents table is authoritative.
        }

        return map;
    }

    private static Dictionary<string, List<string>> LoadChildrenMap(SqliteConnection conn)
    {
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var (child, parent) in LoadParentMap(conn))
        {
            if (!children.TryGetValue(parent, out var list))
            {
                list = [];
                children[parent] = list;
            }
            list.Add(child);
        }
        return children;
    }

    private static List<string> CollectTree(string root, Dictionary<string, List<string>> childrenMap)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(root);
        while (queue.Count > 0 && result.Count < 500)
        {
            var id = queue.Dequeue();
            if (!seen.Add(id))
            {
                continue;
            }
            result.Add(id);
            if (childrenMap.TryGetValue(id, out var kids))
            {
                foreach (var k in kids)
                {
                    queue.Enqueue(k);
                }
            }
        }
        return result;
    }

    /// <summary>
    /// Walks child -> parent links up to the top-level thread.
    /// Returns null for a child thread whose parent cannot be resolved (never report subagent threads as top-level).
    /// </summary>
    internal static string? ResolveTopLevelThreadId(string threadId, IReadOnlyDictionary<string, string> parentMap)
    {
        var current = threadId;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        for (int depth = 0; depth < 32; depth++)
        {
            if (!visited.Add(current))
            {
                break;
            }

            if (parentMap.TryGetValue(current, out var parent))
            {
                current = parent;
                continue;
            }

            break;
        }

        return IsChildThreadId(current) ? null : current;
    }

    internal static bool IsChildThreadId(string threadId) =>
        threadId.StartsWith(DelegatedThreadPrefix, StringComparison.Ordinal) ||
        threadId.StartsWith(SubagentThreadPrefix, StringComparison.Ordinal);
}
