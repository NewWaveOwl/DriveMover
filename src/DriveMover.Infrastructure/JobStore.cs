using System.Text.Json;
using DriveMover.Domain;
using Microsoft.Data.Sqlite;

namespace DriveMover.Infrastructure;

public enum JobState { Queued, Running, Paused, Verified, Unverified, Failed, Blocked, Pausing, Stopping, Stopped }

public sealed record JobTelemetry(DateTimeOffset At, int Attempt, MigrationPhase Phase, long SentBytes,
    long VerifiedBytes, long DiscoveredBytes, double BytesPerSecond, double? EtaSeconds, int RetryCount,
    DateTimeOffset? RetryAt, long ThrottleWaits, int ErrorCount,
    double? InspectionEntriesPerSecond = null, double? InspectionEtaSeconds = null,
    double FilesPerSecond = 0, double ApiWaitSeconds = 0);

public sealed record StoredJob(Guid Id, MigrationPlan Plan, JobState State, MigrationProgress Progress,
    MigrationResult? Result = null, string? Error = null, int Attempt = 0, JobTelemetry? Telemetry = null, bool VerifyOnly = false,
    long? LastCopyBytes = null, Guid? AgentProfileId = null, int? AgentRevision = null, string? AgentName = null);

public sealed record VerificationSummary(int FilesVerified, long BytesVerified, long? BytesCopied,
    bool ProviderVerified, int? ReceiptCount, int IssueCount);

public sealed record JobSummary(Guid Id, MigrationRequest Request, JobState State, MigrationProgress Progress,
    VerificationSummary? Result, string? Error, int Attempt, JobTelemetry? Telemetry = null,
    DateTimeOffset? CreatedAt = null, DateTimeOffset? UpdatedAt = null, bool VerifyOnly = false, long? LastCopyBytes = null,
    Guid? AgentProfileId = null, int? AgentRevision = null, string? AgentName = null, string? RecoveryWarning = null);

public sealed record JobPage(IReadOnlyList<JobSummary> Jobs, long? NextCursor, Guid? ActiveJobId = null,
    IReadOnlyDictionary<JobState, int>? Counts = null, string? RecoveryWarning = null);
public sealed record VerificationPage(IReadOnlyList<VerifiedFile> Receipts, IReadOnlyList<PlanIssue> Issues);

public sealed class JobStore
{
    public const int PageSize = 100;
    private const int SchemaVersion = 5;
    public const int TelemetryLimit = 600;
    private readonly string _connectionString;

    public JobStore(string root)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "jobs.sqlite") }.ToString();
        using var db = Open();
        using var version = db.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        var schema = Convert.ToInt32(version.ExecuteScalar());
        if (schema > SchemaVersion) throw new IOException("Job database requires a newer DriveMover.");
        if (schema == SchemaVersion) return;
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        if (schema == 0)
        {
            command.CommandText = """
                CREATE TABLE jobs (id TEXT PRIMARY KEY, plan TEXT NOT NULL, state INTEGER NOT NULL,
                  progress TEXT NOT NULL, result TEXT, error TEXT, attempt INTEGER NOT NULL, updated TEXT NOT NULL);
                CREATE TABLE attempts (job_id TEXT NOT NULL REFERENCES jobs(id), attempt INTEGER NOT NULL,
                  state INTEGER NOT NULL, started TEXT NOT NULL, finished TEXT, error TEXT,
                  PRIMARY KEY(job_id, attempt));
                """;
            command.ExecuteNonQuery();
        }

        // Build small, independent projections once for existing v1 records. Polling never reads the large plan/result columns.
        if (schema < 2)
        {
            command.CommandText = """
            ALTER TABLE jobs ADD COLUMN request_summary TEXT;
            ALTER TABLE jobs ADD COLUMN result_summary TEXT;
            UPDATE jobs SET request_summary = json_remove(json_extract(plan,'$.Request'), '$.Filter', '$.SelectedRelativePaths'),
              result_summary = CASE WHEN result IS NULL THEN NULL ELSE json_object(
                'FilesVerified',json_extract(result,'$.FilesVerified'),
                'BytesVerified',json_extract(result,'$.BytesVerified'),
                'BytesCopied',json_extract(result,'$.BytesCopied'),
                'ProviderVerified',json(CASE WHEN json_extract(result,'$.ProviderVerified') THEN 'true' ELSE 'false' END),
                'ReceiptCount',CASE WHEN json_type(result,'$.VerifiedItems')='array' THEN json_array_length(result,'$.VerifiedItems') ELSE NULL END,
                'IssueCount',coalesce(json_array_length(result,'$.VerificationIssues'),0)) END;
            PRAGMA user_version=2;
            """;
            command.ExecuteNonQuery();
        }
        if (schema < 3)
        {
            command.CommandText = """
                ALTER TABLE jobs ADD COLUMN queued_at TEXT;
                ALTER TABLE jobs ADD COLUMN telemetry TEXT;
                ALTER TABLE jobs ADD COLUMN created TEXT;
                ALTER TABLE jobs ADD COLUMN verify_only INTEGER NOT NULL DEFAULT 0;
                UPDATE jobs SET queued_at=updated,created=updated;
                CREATE INDEX jobs_queue ON jobs(state,queued_at);
                CREATE TABLE telemetry (job_id TEXT NOT NULL REFERENCES jobs(id), sample_at TEXT NOT NULL,
                  attempt INTEGER NOT NULL, sample TEXT NOT NULL, PRIMARY KEY(job_id,attempt,sample_at));
                PRAGMA user_version=3;
                """;
            command.ExecuteNonQuery();
        }
        // Retain the last completed copy's byte count separately. Older verification jobs
        // could retain a prior result even when the new verification never completed.
        if (schema < 4)
        {
            command.CommandText = """
                ALTER TABLE jobs ADD COLUMN last_copy_bytes INTEGER;
                UPDATE jobs SET last_copy_bytes=json_extract(result_summary,'$.BytesCopied');
                UPDATE jobs SET result=NULL,result_summary=NULL
                  WHERE verify_only=1 AND state NOT IN (3,4);
                UPDATE jobs SET result=json_set(result,'$.BytesCopied',0),
                  result_summary=json_set(result_summary,'$.BytesCopied',0)
                  WHERE verify_only=1 AND result IS NOT NULL;
                UPDATE jobs SET progress=json_set(progress,'$.ActualBytesCopied',0,'$.SentBytes',0)
                  WHERE verify_only=1;
                UPDATE jobs SET telemetry=json_set(telemetry,'$.ErrorCount',1)
                  WHERE verify_only=1 AND state IN (5,6) AND telemetry IS NOT NULL;
                UPDATE telemetry SET sample=json_set(sample,'$.ErrorCount',1)
                  WHERE json_extract(sample,'$.Phase') IN (5,9) AND EXISTS
                    (SELECT 1 FROM jobs WHERE jobs.id=telemetry.job_id AND jobs.attempt=telemetry.attempt
                      AND jobs.verify_only=1 AND jobs.state IN (5,6));
                PRAGMA user_version=4;
                """;
            command.ExecuteNonQuery();
        }
        command.CommandText = """
            ALTER TABLE jobs ADD COLUMN agent_profile TEXT;
            ALTER TABLE jobs ADD COLUMN agent_revision INTEGER;
            ALTER TABLE jobs ADD COLUMN agent_name TEXT;
            CREATE INDEX jobs_agent ON jobs(agent_profile,agent_revision);
            PRAGMA user_version=5;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private const string SummaryColumns = "id,request_summary,state,progress,result_summary,error,attempt,telemetry,created,updated,verify_only,last_copy_bytes,agent_profile,agent_revision,agent_name";

    public JobPage ListSummaries(long? before = null, JobState? state = null, Guid? agentProfile = null, int? agentRevision = null)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT {SummaryColumns}, rowid FROM jobs WHERE ($before IS NULL OR rowid < $before) AND ($state IS NULL OR state=$state) AND ($agent IS NULL OR (agent_profile=$agent AND agent_revision=$revision)) ORDER BY rowid DESC LIMIT $limit";
        command.Parameters.AddWithValue("$before", (object?)before ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", (object?)(int?)state ?? DBNull.Value);
        command.Parameters.AddWithValue("$agent", (object?)agentProfile?.ToString() ?? DBNull.Value);
        command.Parameters.AddWithValue("$revision", (object?)agentRevision ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", PageSize + 1);
        using var reader = command.ExecuteReader();
        var jobs = new List<JobSummary>();
        long? cursor = null;
        while (reader.Read())
        {
            if (jobs.Count == PageSize) return new(jobs, cursor);
            jobs.Add(ReadSummary(reader));
            cursor = reader.GetInt64(15);
        }
        return new(jobs, null);
    }

    public JobSummary? GetSummary(Guid id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT {SummaryColumns} FROM jobs WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadSummary(reader) : null;
    }

    private static JobSummary ReadSummary(SqliteDataReader reader) => new(Guid.Parse(reader.GetString(0)),
        JsonSerializer.Deserialize<MigrationRequest>(reader.GetString(1))!, (JobState)reader.GetInt32(2),
        JsonSerializer.Deserialize<MigrationProgress>(reader.GetString(3))!,
        reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<VerificationSummary>(reader.GetString(4)),
        reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt32(6),
        reader.IsDBNull(7) ? null : JsonSerializer.Deserialize<JobTelemetry>(reader.GetString(7)),
        reader.IsDBNull(8) ? null : DateTimeOffset.Parse(reader.GetString(8), System.Globalization.CultureInfo.InvariantCulture),
        DateTimeOffset.Parse(reader.GetString(9), System.Globalization.CultureInfo.InvariantCulture), reader.GetInt32(10) != 0,
        reader.IsDBNull(11) ? null : reader.GetInt64(11),
        reader.IsDBNull(12) ? null : Guid.Parse(reader.GetString(12)),
        reader.IsDBNull(13) ? null : reader.GetInt32(13), reader.IsDBNull(14) ? null : reader.GetString(14));

    public IReadOnlyDictionary<JobState, int> Counts()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT state,count(*) FROM jobs GROUP BY state";
        using var reader = command.ExecuteReader();
        var result = new Dictionary<JobState, int>();
        while (reader.Read()) result[(JobState)reader.GetInt32(0)] = reader.GetInt32(1);
        return result;
    }

    public StoredJob? NextQueued()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id FROM jobs WHERE state=$state ORDER BY queued_at,rowid LIMIT 1";
        command.Parameters.AddWithValue("$state", (int)JobState.Queued);
        return command.ExecuteScalar() is string id ? Get(Guid.Parse(id)) : null;
    }

    public IReadOnlyList<JobTelemetry> GetTelemetry(Guid id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT sample FROM telemetry WHERE job_id=$id ORDER BY attempt,sample_at";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        var result = new List<JobTelemetry>();
        while (reader.Read()) result.Add(JsonSerializer.Deserialize<JobTelemetry>(reader.GetString(0))!);
        return result;
    }

    public StoredJob? Get(Guid id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT plan,state,progress,result,error,attempt,telemetry,verify_only,last_copy_bytes,agent_profile,agent_revision,agent_name FROM jobs WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(id, JsonSerializer.Deserialize<MigrationPlan>(reader.GetString(0))!,
            (JobState)reader.GetInt32(1), JsonSerializer.Deserialize<MigrationProgress>(reader.GetString(2))!,
            reader.IsDBNull(3) ? null : JsonSerializer.Deserialize<MigrationResult>(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5),
            reader.IsDBNull(6) ? null : JsonSerializer.Deserialize<JobTelemetry>(reader.GetString(6)), reader.GetInt32(7) != 0,
            reader.IsDBNull(8) ? null : reader.GetInt64(8),
            reader.IsDBNull(9) ? null : Guid.Parse(reader.GetString(9)),
            reader.IsDBNull(10) ? null : reader.GetInt32(10), reader.IsDBNull(11) ? null : reader.GetString(11)) : null;
    }

    public MigrationPlan? GetPlan(Guid id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT plan FROM jobs WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        return command.ExecuteScalar() is string plan ? JsonSerializer.Deserialize<MigrationPlan>(plan) : null;
    }

    public VerificationPage GetVerificationPage(Guid id, int offset)
    {
        if (offset < 0) throw new ArgumentException("Invalid verification page offset.");
        using var db = Open();
        IReadOnlyList<T> Read<T>(string key)
        {
            using var command = db.CreateCommand();
            command.CommandText = """
                SELECT item.value FROM jobs, json_each(jobs.result,$key) AS item
                WHERE jobs.id=$id AND item.key >= $offset ORDER BY item.key LIMIT $limit
                """;
            command.Parameters.AddWithValue("$id", id.ToString());
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$offset", offset);
            command.Parameters.AddWithValue("$limit", PageSize);
            using var reader = command.ExecuteReader();
            var items = new List<T>();
            while (reader.Read()) items.Add(JsonSerializer.Deserialize<T>(reader.GetString(0))!);
            return items;
        }
        return new(Read<VerifiedFile>("$.VerifiedItems"), Read<PlanIssue>("$.VerificationIssues"));
    }

    public void Save(StoredJob job, bool recordAttempt = true, bool replaceResourceSettings = false)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE jobs SET queued_at=CASE WHEN $state=0 AND state<>0 THEN $updated ELSE queued_at END,
              state=$state,progress=$progress,result=$result,result_summary=$resultSummary,error=$error,
              attempt=$attempt,updated=$updated,telemetry=$telemetry,verify_only=$verifyOnly,last_copy_bytes=$lastCopyBytes WHERE id=$id;
            """;
        command.Parameters.AddWithValue("$id", job.Id.ToString());
        command.Parameters.AddWithValue("$state", (int)job.State);
        command.Parameters.AddWithValue("$progress", JsonSerializer.Serialize(job.Progress));
        command.Parameters.AddWithValue("$result", job.Result is null ? DBNull.Value : JsonSerializer.Serialize(job.Result));
        command.Parameters.AddWithValue("$resultSummary", job.Result is not { } result ? DBNull.Value :
            JsonSerializer.Serialize(new VerificationSummary(result.FilesVerified, result.BytesVerified, result.BytesCopied,
                result.ProviderVerified, result.VerifiedItems?.Count, result.VerificationIssues?.Count ?? 0)));
        command.Parameters.AddWithValue("$error", (object?)job.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$attempt", job.Attempt);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$telemetry", job.Telemetry is null ? DBNull.Value : JsonSerializer.Serialize(job.Telemetry));
        command.Parameters.AddWithValue("$verifyOnly", job.VerifyOnly ? 1 : 0);
        command.Parameters.AddWithValue("$lastCopyBytes", (object?)job.LastCopyBytes ??
            (job.VerifyOnly ? null : (object?)job.Result?.BytesCopied) ?? DBNull.Value);
        if (command.ExecuteNonQuery() == 0)
        {
            command.CommandText = """
                INSERT INTO jobs(id,plan,state,progress,result,error,attempt,updated,request_summary,result_summary,queued_at,telemetry,created,verify_only,last_copy_bytes,agent_profile,agent_revision,agent_name)
                  VALUES($id,$plan,$state,$progress,$result,$error,$attempt,$updated,$requestSummary,$resultSummary,$updated,$telemetry,$updated,$verifyOnly,$lastCopyBytes,$agentProfile,$agentRevision,$agentName);
                """;
            command.Parameters.AddWithValue("$plan", JsonSerializer.Serialize(job.Plan));
            command.Parameters.AddWithValue("$requestSummary", JsonSerializer.Serialize(job.Plan.Request with { Filter = null, SelectedRelativePaths = null }));
            command.Parameters.AddWithValue("$agentProfile", (object?)job.AgentProfileId?.ToString() ?? DBNull.Value);
            command.Parameters.AddWithValue("$agentRevision", (object?)job.AgentRevision ?? DBNull.Value);
            command.Parameters.AddWithValue("$agentName", (object?)job.AgentName ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
        else if (replaceResourceSettings)
        {
            // Only the explicit local retry operation can tune the buffer. The
            // reviewed paths, account bindings, file snapshots and policy remain intact.
            command.CommandText = "UPDATE jobs SET plan=$plan, request_summary=$requestSummary WHERE id=$id;";
            command.Parameters.AddWithValue("$plan", JsonSerializer.Serialize(job.Plan));
            command.Parameters.AddWithValue("$requestSummary", JsonSerializer.Serialize(job.Plan.Request with { Filter = null, SelectedRelativePaths = null }));
            command.ExecuteNonQuery();
        }
        if (recordAttempt && job.State != JobState.Queued) SaveAttempt(command, job.Attempt);
        if (job.Telemetry is { } telemetry)
        {
            command.CommandText = """
                INSERT OR REPLACE INTO telemetry(job_id,sample_at,attempt,sample) VALUES($id,$sampleAt,$attempt,$telemetry);
                DELETE FROM telemetry WHERE job_id=$id AND rowid NOT IN
                  (SELECT rowid FROM telemetry WHERE job_id=$id ORDER BY attempt DESC,sample_at DESC LIMIT $retain);
                """;
            command.Parameters.AddWithValue("$sampleAt", telemetry.At.ToString("O"));
            command.Parameters.AddWithValue("$retain", TelemetryLimit);
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    private static void SaveAttempt(SqliteCommand command, int attempt)
    {
        if (attempt <= 0) return;
        command.CommandText = """
            INSERT INTO attempts VALUES($id,$attempt,$state,$updated,
                CASE WHEN $state IN (1,7,8) THEN NULL ELSE $updated END,$error)
            ON CONFLICT(job_id,attempt) DO UPDATE SET state=$state,
                finished=CASE WHEN $state IN (1,7,8) THEN NULL ELSE $updated END,error=$error;
            """;
        command.ExecuteNonQuery();
    }

    public void RecoverInterrupted()
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE attempts SET state=CASE WHEN state=$stopping THEN $stopped ELSE $paused END,finished=$updated,error=$error
              WHERE state IN ($running,$pausing,$stopping);
            UPDATE jobs SET state=CASE WHEN state=$stopping THEN $stopped ELSE $paused END,
              progress=json_set(progress,'$.Phase',CASE WHEN state=$stopping THEN $stoppedPhase ELSE $phase END),
              telemetry=NULL,error=$error,updated=$updated WHERE state IN ($running,$pausing,$stopping);
            """;
        command.Parameters.AddWithValue("$paused", (int)JobState.Paused);
        command.Parameters.AddWithValue("$running", (int)JobState.Running);
        command.Parameters.AddWithValue("$pausing", (int)JobState.Pausing);
        command.Parameters.AddWithValue("$stopping", (int)JobState.Stopping);
        command.Parameters.AddWithValue("$stopped", (int)JobState.Stopped);
        command.Parameters.AddWithValue("$stoppedPhase", (int)MigrationPhase.Stopped);
        command.Parameters.AddWithValue("$phase", (int)MigrationPhase.Paused);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$error", "Worker interrupted. Resume will revalidate the reviewed plan and existing files.");
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
