using Microsoft.Data.Sqlite;

namespace Minnex.Photos.Sidecar;

/// <summary>The engine's part of the library schema.</summary>
public static class EngineSchema
{
  /// <summary>The record of migrations, and jobs with their subtasks and work items, events, warnings and counters.</summary>
  public static LibrarySchemaPart Part { get; } = new("engine", new[]
  {
    """
    CREATE TABLE IF NOT EXISTS schema_migrations (
            migration_id TEXT PRIMARY KEY,
            applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
            description TEXT NOT NULL
    );
    """,
    """
    CREATE TABLE IF NOT EXISTS jobs (
            id TEXT PRIMARY KEY,
            type TEXT NOT NULL CHECK (type IN ('import', 'enrichment', 'rerun')),
            name TEXT NOT NULL,
            state TEXT NOT NULL DEFAULT 'creating' CHECK (state IN ('creating', 'pending', 'running', 'paused', 'resuming', 'cancelling', 'completed', 'completed_with_errors', 'failed', 'cancelled')),
            enabled_stages TEXT NOT NULL CHECK (json_valid(enabled_stages)),
            enabled_gates TEXT NOT NULL DEFAULT '[]' CHECK (json_valid(enabled_gates)),
            resolved_dag TEXT NOT NULL CHECK (json_valid(resolved_dag)),
            profile TEXT NOT NULL DEFAULT 'standard',
            parallelism_config TEXT NOT NULL CHECK (json_valid(parallelism_config)),
            peer_priority_overrides TEXT CHECK (peer_priority_overrides IS NULL OR json_valid(peer_priority_overrides)),
            job_params TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(job_params)),
            source_job_id TEXT,
            rerun_scope TEXT CHECK (rerun_scope IS NULL OR rerun_scope IN ('all', 'failed', 'pending')),
            created_at TEXT NOT NULL,
            started_at TEXT,
            completed_at TEXT,
            total_items INTEGER NOT NULL DEFAULT 0 CHECK (total_items >= 0),
            completed_items INTEGER NOT NULL DEFAULT 0 CHECK (completed_items >= 0),
            failed_items INTEGER NOT NULL DEFAULT 0 CHECK (failed_items >= 0),
            warning_count INTEGER NOT NULL DEFAULT 0 CHECK (warning_count >= 0),
            error_count INTEGER NOT NULL DEFAULT 0 CHECK (error_count >= 0),
            control_requested TEXT CHECK (control_requested IS NULL OR control_requested IN ('pause', 'cancel')),
            control_requested_at TEXT,
            items_pruned INTEGER NOT NULL DEFAULT 0 CHECK (items_pruned IN (0, 1)),
            FOREIGN KEY (source_job_id) REFERENCES jobs(id)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_jobs_state ON jobs(state);",
    "CREATE INDEX IF NOT EXISTS idx_jobs_type ON jobs(type);",
    "CREATE INDEX IF NOT EXISTS idx_jobs_created ON jobs(created_at);",
    "CREATE INDEX IF NOT EXISTS idx_jobs_source ON jobs(source_job_id, created_at) WHERE source_job_id IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS job_subtasks (
            id TEXT PRIMARY KEY,
            job_id TEXT NOT NULL,
            stage_id TEXT NOT NULL,
            display_name TEXT NOT NULL,
            execution_class TEXT NOT NULL DEFAULT 'streaming-item-worker' CHECK (execution_class IN ('streaming-item-worker', 'convergence-sweep', 'provider-bound', 'model-bound-batch')),
            state TEXT NOT NULL DEFAULT 'pending' CHECK (state IN ('pending', 'running', 'paused', 'completed', 'completed_with_errors', 'failed', 'cancelled', 'skipped')),
            total_items INTEGER NOT NULL DEFAULT 0 CHECK (total_items >= 0),
            ready_items INTEGER NOT NULL DEFAULT 0 CHECK (ready_items >= 0),
            queued_items INTEGER NOT NULL DEFAULT 0 CHECK (queued_items >= 0),
            active_items INTEGER NOT NULL DEFAULT 0 CHECK (active_items >= 0),
            completed_items INTEGER NOT NULL DEFAULT 0 CHECK (completed_items >= 0),
            failed_items INTEGER NOT NULL DEFAULT 0 CHECK (failed_items >= 0),
            blocked_items INTEGER NOT NULL DEFAULT 0 CHECK (blocked_items >= 0),
            blocked_reasons TEXT NOT NULL DEFAULT '{}' CHECK (json_valid(blocked_reasons)),
            created_at TEXT NOT NULL,
            started_at TEXT,
            completed_at TEXT,
            last_checkpoint TEXT CHECK (last_checkpoint IS NULL OR json_valid(last_checkpoint)),
            control_requested TEXT CHECK (control_requested IS NULL OR control_requested IN ('pause', 'cancel')),
            control_requested_at TEXT,
            FOREIGN KEY (job_id) REFERENCES jobs(id)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_subtasks_job ON job_subtasks(job_id);",
    "CREATE INDEX IF NOT EXISTS idx_subtasks_state_created ON job_subtasks(state, created_at, id);",
    """
    -- Counters that a stage adds in the same transaction as its item writes; the job summaries read them.
    CREATE TABLE IF NOT EXISTS subtask_counts (
            subtask_id TEXT NOT NULL REFERENCES job_subtasks(id),
            counter TEXT NOT NULL,
            label TEXT NOT NULL DEFAULT '',
            total INTEGER NOT NULL CHECK (total >= 0),
            PRIMARY KEY (subtask_id, counter, label)
    ) WITHOUT ROWID;
    """,
    """
    -- One row per work item and subtask. minnex_item_id names the minnex item the work item is about.
    CREATE TABLE IF NOT EXISTS job_subtask_items (
            id TEXT PRIMARY KEY,
            subtask_id TEXT NOT NULL,
            job_id TEXT NOT NULL,
            file_path TEXT,
            minnex_item_id TEXT,
            item_index INTEGER NOT NULL DEFAULT 0 CHECK (item_index >= 0),
            state TEXT NOT NULL DEFAULT 'ready' CHECK (state IN ('ready', 'queued', 'active', 'completed', 'failed', 'blocked')),
            blocked_reason TEXT,
            leased_at TEXT,
            leased_by TEXT,
            lease_expires_at TEXT,
            error_message TEXT,
            error_stack TEXT,
            output_fields TEXT CHECK (output_fields IS NULL OR json_valid(output_fields)),
            created_at TEXT NOT NULL,
            started_at TEXT,
            completed_at TEXT,
            discovered_file_id TEXT,
            CHECK (file_path IS NOT NULL OR minnex_item_id IS NOT NULL),
            FOREIGN KEY (subtask_id) REFERENCES job_subtasks(id),
            FOREIGN KEY (job_id) REFERENCES jobs(id)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_items_lease ON job_subtask_items(leased_at) WHERE state = 'active';",
    "CREATE INDEX IF NOT EXISTS idx_items_job ON job_subtask_items(job_id);",
    "CREATE INDEX IF NOT EXISTS idx_items_job_incomplete ON job_subtask_items(job_id, item_index) WHERE state IN ('failed', 'blocked');",
    "CREATE INDEX IF NOT EXISTS idx_items_claim ON job_subtask_items(subtask_id, state, item_index);",
    "CREATE INDEX IF NOT EXISTS idx_items_blocked_reason ON job_subtask_items(subtask_id, blocked_reason, item_index) WHERE state = 'blocked';",
    "CREATE INDEX IF NOT EXISTS idx_items_without_sensitivity_model ON job_subtask_items(subtask_id, item_index) WHERE state = 'completed' AND output_fields LIKE '%not_installed%';",
    "CREATE INDEX IF NOT EXISTS idx_items_leased ON job_subtask_items(lease_expires_at, subtask_id) WHERE state IN ('queued', 'active') AND lease_expires_at IS NOT NULL;",
    "CREATE INDEX IF NOT EXISTS idx_items_unfinished ON job_subtask_items(discovered_file_id) WHERE state IN ('blocked', 'failed') AND discovered_file_id IS NOT NULL;",
    """
    CREATE TABLE IF NOT EXISTS job_events (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            job_id TEXT NOT NULL,
            subtask_id TEXT,
            event_type TEXT NOT NULL CHECK (event_type IN ('state_change', 'warning', 'error', 'info')),
            priority TEXT NOT NULL DEFAULT 'NORMAL' CHECK (priority IN ('CRITICAL', 'HIGH', 'NORMAL', 'LOW')),
            message TEXT NOT NULL,
            details TEXT CHECK (details IS NULL OR json_valid(details)),
            created_at TEXT NOT NULL,
            FOREIGN KEY (job_id) REFERENCES jobs(id)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_events_job ON job_events(job_id, created_at);",
    "CREATE INDEX IF NOT EXISTS idx_events_job_id ON job_events(job_id, id);",
    """
    CREATE TABLE IF NOT EXISTS job_warnings (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            job_id TEXT NOT NULL,
            subtask_id TEXT,
            warning_type TEXT NOT NULL,
            priority TEXT NOT NULL DEFAULT 'NORMAL' CHECK (priority IN ('CRITICAL', 'HIGH', 'NORMAL', 'LOW')),
            message TEXT NOT NULL,
            item_count INTEGER NOT NULL DEFAULT 1 CHECK (item_count >= 0),
            details TEXT CHECK (details IS NULL OR json_valid(details)),
            created_at TEXT NOT NULL,
            FOREIGN KEY (job_id) REFERENCES jobs(id)
    );
    """,
    "CREATE INDEX IF NOT EXISTS idx_warnings_job_id ON job_warnings(job_id, id);",
    "CREATE INDEX IF NOT EXISTS idx_warnings_aggregate ON job_warnings(job_id, subtask_id, warning_type, message);",
  }, EnsureColumns);

  private static void EnsureColumns(SqliteCommand command)
  {
    command.Parameters.Clear();
    command.CommandText = "PRAGMA table_info(jobs);";
    var hasItemsPruned = false;
    using (var reader = command.ExecuteReader())
    {
      while (reader.Read())
      {
        if (string.Equals(reader.GetString(1), "items_pruned", StringComparison.Ordinal))
        {
          hasItemsPruned = true;
          break;
        }
      }
    }

    if (!hasItemsPruned)
    {
      command.Parameters.Clear();
      command.CommandText = "ALTER TABLE jobs ADD COLUMN items_pruned INTEGER NOT NULL DEFAULT 0 CHECK (items_pruned IN (0, 1));";
      command.ExecuteNonQuery();
    }
  }
}
