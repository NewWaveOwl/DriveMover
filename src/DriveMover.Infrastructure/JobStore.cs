using System.Text.Json;
using DriveMover.Domain;
using Microsoft.Data.Sqlite;

namespace DriveMover.Infrastructure;

public enum JobState { Queued, Running, Paused, Verified, Unverified, Failed, Blocked }

public sealed record StoredJob(Guid Id, MigrationPlan Plan, JobState State, MigrationProgress Progress,
    MigrationResult? Result = null, string? Error = null, int Attempt = 0);

public sealed record VerificationSummary(int FilesVerified, long BytesVerified, long? BytesCopied,
    bool ProviderVerified, int? ReceiptCount, int IssueCount);

public sealed record JobSummary(Guid Id, MigrationRequest Request, JobState State, MigrationProgress Progress,
    VerificationSummary? Result, string? Error, int Attempt);

public sealed record JobPage(IReadOnlyList<JobSummary> Jobs, long? NextCursor, Guid? ActiveJobId = null);
public sealed record VerificationPage(IReadOnlyList<VerifiedFile> Receipts, IReadOnlyList<PlanIssue> Issues);

public sealed class JobStore
{
    public const int PageSize = 100;
    private const int SchemaVersion = 2;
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
        transaction.Commit();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private const string SummaryColumns = "id,request_summary,state,progress,result_summary,error,attempt";

    public JobPage ListSummaries(long? before = null)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT {SummaryColumns}, rowid FROM jobs WHERE ($before IS NULL OR rowid < $before) ORDER BY rowid DESC LIMIT $limit";
        command.Parameters.AddWithValue("$before", (object?)before ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", PageSize + 1);
        using var reader = command.ExecuteReader();
        var jobs = new List<JobSummary>();
        long? cursor = null;
        while (reader.Read())
        {
            if (jobs.Count == PageSize) return new(jobs, cursor);
            jobs.Add(ReadSummary(reader));
            cursor = reader.GetInt64(7);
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
        reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt32(6));

    public StoredJob? Get(Guid id)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT plan,state,progress,result,error,attempt FROM jobs WHERE id=$id";
        command.Parameters.AddWithValue("$id", id.ToString());
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(id, JsonSerializer.Deserialize<MigrationPlan>(reader.GetString(0))!,
            (JobState)reader.GetInt32(1), JsonSerializer.Deserialize<MigrationProgress>(reader.GetString(2))!,
            reader.IsDBNull(3) ? null : JsonSerializer.Deserialize<MigrationResult>(reader.GetString(3)),
            reader.IsDBNull(4) ? null : reader.GetString(4), reader.GetInt32(5)) : null;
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

    public void Save(StoredJob job)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE jobs SET state=$state,progress=$progress,result=$result,result_summary=$resultSummary,error=$error,
              attempt=$attempt,updated=$updated WHERE id=$id;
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
        if (command.ExecuteNonQuery() == 0)
        {
            command.CommandText = """
                INSERT INTO jobs(id,plan,state,progress,result,error,attempt,updated,request_summary,result_summary)
                  VALUES($id,$plan,$state,$progress,$result,$error,$attempt,$updated,$requestSummary,$resultSummary);
                """;
            command.Parameters.AddWithValue("$plan", JsonSerializer.Serialize(job.Plan));
            command.Parameters.AddWithValue("$requestSummary", JsonSerializer.Serialize(job.Plan.Request with { Filter = null, SelectedRelativePaths = null }));
            command.ExecuteNonQuery();
        }
        SaveAttempt(command, job.Attempt);
        transaction.Commit();
    }

    private static void SaveAttempt(SqliteCommand command, int attempt)
    {
        if (attempt <= 0) return;
        command.CommandText = """
            INSERT INTO attempts VALUES($id,$attempt,$state,$updated,
                CASE WHEN $state=1 THEN NULL ELSE $updated END,$error)
            ON CONFLICT(job_id,attempt) DO UPDATE SET state=$state,
                finished=CASE WHEN $state=1 THEN NULL ELSE $updated END,error=$error;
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
            UPDATE attempts SET state=$paused,finished=$updated,error=$error
              WHERE state IN ($queued,$running) AND job_id IN (SELECT id FROM jobs WHERE state IN ($queued,$running));
            UPDATE jobs SET state=$paused,progress=json_set(progress,'$.Phase',$phase),error=$error,updated=$updated
              WHERE state IN ($queued,$running);
            """;
        command.Parameters.AddWithValue("$paused", (int)JobState.Paused);
        command.Parameters.AddWithValue("$queued", (int)JobState.Queued);
        command.Parameters.AddWithValue("$running", (int)JobState.Running);
        command.Parameters.AddWithValue("$phase", (int)MigrationPhase.Paused);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$error", "Worker interrupted. Resume will revalidate the reviewed plan and existing files.");
        command.ExecuteNonQuery();
        transaction.Commit();
    }
}
