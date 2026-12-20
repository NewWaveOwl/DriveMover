using System.Text.Json;
using DriveMover.Domain;
using Microsoft.Data.Sqlite;

namespace DriveMover.Infrastructure;

public enum JobState { Queued, Running, Paused, Verified, Unverified, Failed, Blocked }

public sealed record StoredJob(Guid Id, MigrationPlan Plan, JobState State, MigrationProgress Progress,
    MigrationResult? Result = null, string? Error = null, int Attempt = 0);

public sealed class JobStore
{
    private readonly string _connectionString;
    public JobStore(string root)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "jobs.sqlite") }.ToString();
        using var db = Open();
        using var version = db.CreateCommand();
        version.CommandText = "PRAGMA user_version";
        var schema = Convert.ToInt32(version.ExecuteScalar());
        if (schema > 1) throw new IOException("Job database requires a newer DriveMover.");
        if (schema == 0)
        {
            using var transaction = db.BeginTransaction();
            using var command = db.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE jobs (id TEXT PRIMARY KEY, plan TEXT NOT NULL, state INTEGER NOT NULL,
                  progress TEXT NOT NULL, result TEXT, error TEXT, attempt INTEGER NOT NULL, updated TEXT NOT NULL);
                CREATE TABLE attempts (job_id TEXT NOT NULL REFERENCES jobs(id), attempt INTEGER NOT NULL,
                  state INTEGER NOT NULL, started TEXT NOT NULL, finished TEXT, error TEXT,
                  PRIMARY KEY(job_id, attempt));
                PRAGMA user_version=1;
                """;
            command.ExecuteNonQuery();
            transaction.Commit();
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    public IReadOnlyList<StoredJob> List()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id, plan, state, progress, result, error, attempt FROM jobs ORDER BY updated DESC";
        using var reader = command.ExecuteReader();
        var result = new List<StoredJob>();
        while (reader.Read())
            result.Add(new(Guid.Parse(reader.GetString(0)), JsonSerializer.Deserialize<MigrationPlan>(reader.GetString(1))!,
                (JobState)reader.GetInt32(2), JsonSerializer.Deserialize<MigrationProgress>(reader.GetString(3))!,
                reader.IsDBNull(4) ? null : JsonSerializer.Deserialize<MigrationResult>(reader.GetString(4)),
                reader.IsDBNull(5) ? null : reader.GetString(5), reader.GetInt32(6)));
        return result;
    }

    public void Save(StoredJob job)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO jobs VALUES ($id,$plan,$state,$progress,$result,$error,$attempt,$updated)
            ON CONFLICT(id) DO UPDATE SET state=$state,progress=$progress,result=$result,error=$error,
                attempt=$attempt,updated=$updated;
            """;
        command.Parameters.AddWithValue("$id", job.Id.ToString());
        command.Parameters.AddWithValue("$plan", JsonSerializer.Serialize(job.Plan));
        command.Parameters.AddWithValue("$state", (int)job.State);
        command.Parameters.AddWithValue("$progress", JsonSerializer.Serialize(job.Progress));
        command.Parameters.AddWithValue("$result", job.Result is null ? DBNull.Value : JsonSerializer.Serialize(job.Result));
        command.Parameters.AddWithValue("$error", (object?)job.Error ?? DBNull.Value);
        command.Parameters.AddWithValue("$attempt", job.Attempt);
        command.Parameters.AddWithValue("$updated", DateTime.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        if (job.Attempt > 0)
        {
            command.CommandText = """
                INSERT INTO attempts VALUES($id,$attempt,$state,$updated,
                    CASE WHEN $state=1 THEN NULL ELSE $updated END,$error)
                ON CONFLICT(job_id,attempt) DO UPDATE SET state=$state,
                    finished=CASE WHEN $state=1 THEN NULL ELSE $updated END,error=$error;
                """;
            command.ExecuteNonQuery();
        }
        transaction.Commit();
    }

    public void RecoverInterrupted()
    {
        foreach (var job in List().Where(job => job.State is JobState.Running or JobState.Queued))
            Save(job with { State = JobState.Paused, Progress = job.Progress with { Phase = MigrationPhase.Paused },
                Error = "Worker interrupted. Resume will revalidate the reviewed plan and existing files." });
    }
}
