using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DriveMover.Domain;
using Microsoft.Data.Sqlite;

namespace DriveMover.Infrastructure;

public sealed record AgentPlanHeader(Guid Id, Guid ProfileId, int Revision, string Digest, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, string Source, string Destination, int Files, long Bytes, int Conflicts, int BlockingIssues,
    bool ZeroLocalFileCopies, bool Approved);
public sealed record AgentReviewedPlan(AgentPlanHeader Header, MigrationPlan Plan);
public sealed record AgentAuditEntry(DateTimeOffset At, Guid ProfileId, Guid? ReferenceId, string Operation, string Outcome);

// Separate private metadata database. Immediate transactions serialize grants, approvals
// and agent dispatch across desktop, CLI, MCP sessions and the background worker.
public sealed class AgentStore
{
    private const int PlanLimit = 32 * 1024 * 1024;
    private readonly string _connectionString;
    private static readonly TimeSpan PlanLifetime = TimeSpan.FromMinutes(30);

    public AgentStore(string root)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(root, "agents.sqlite"), DefaultTimeout = 10 }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS profiles (id TEXT PRIMARY KEY, name TEXT NOT NULL, enabled INTEGER NOT NULL, revision INTEGER NOT NULL, scopes TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS plans (id TEXT PRIMARY KEY, profile_id TEXT NOT NULL, revision INTEGER NOT NULL,
                digest TEXT NOT NULL, header TEXT NOT NULL, plan TEXT NOT NULL, expires TEXT NOT NULL, approved INTEGER NOT NULL DEFAULT 0);
            CREATE INDEX IF NOT EXISTS agent_plans_profile ON plans(profile_id,expires);
            CREATE TABLE IF NOT EXISTS audit (at TEXT NOT NULL, profile_id TEXT NOT NULL, reference_id TEXT, operation TEXT NOT NULL, outcome TEXT NOT NULL);
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        return db;
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? transaction, string sql,
        params (string Name, object? Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> operation)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var result = operation(db, tx);
        tx.Commit();
        return result;
    }

    private static AgentProfile ReadProfile(SqliteDataReader reader) => new(Guid.Parse(reader.GetString(0)), reader.GetString(1),
        reader.GetBoolean(2), reader.GetInt32(3),
        JsonSerializer.Deserialize<AgentScope[]>(reader.GetString(4)) ?? throw new IOException("Agent grants are unreadable."));

    private static AgentProfile Profile(SqliteConnection db, SqliteTransaction? tx, Guid id)
    {
        using var command = Command(db, tx, "SELECT id,name,enabled,revision,scopes FROM profiles WHERE id=$id", ("$id", id.ToString()));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new AgentAccessException("profile_missing", "Agent profile was not found.");
        return ReadProfile(reader);
    }

    private static AgentProfile EnabledProfile(SqliteConnection db, SqliteTransaction? tx, Guid id)
    {
        var profile = Profile(db, tx, id);
        if (!profile.Enabled) throw new AgentAccessException("agent_disabled", "This agent profile is disabled. Enable it in DriveMover.");
        return profile;
    }

    public AgentProfile GetProfile(Guid id)
    {
        using var db = Open();
        return Profile(db, null, id);
    }

    public AgentProfile RequireEnabled(Guid id)
    {
        using var db = Open();
        return EnabledProfile(db, null, id);
    }

    public IReadOnlyList<AgentProfile> ListProfiles()
    {
        using var db = Open();
        using var command = Command(db, null, "SELECT id,name,enabled,revision,scopes FROM profiles ORDER BY name,id");
        using var reader = command.ExecuteReader();
        var results = new List<AgentProfile>();
        while (reader.Read()) results.Add(ReadProfile(reader));
        return results;
    }

    public AgentProfile CreateProfile(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Length > 64 || name.Any(char.IsControl)) throw new ArgumentException("Use an agent name of up to 64 characters.");
        return Write((db, tx) =>
        {
            var profile = new AgentProfile(Guid.NewGuid(), name.Trim(), false, 1, []);
            using var command = Command(db, tx, "INSERT INTO profiles VALUES($id,$name,0,1,'[]')",
                ("$id", profile.Id.ToString()), ("$name", profile.Name));
            command.ExecuteNonQuery();
            Audit(db, tx, profile.Id, null, "profile_created", "accepted");
            return profile;
        });
    }

    private static void UpdateProfile(SqliteConnection db, SqliteTransaction tx, AgentProfile profile)
    {
        using var command = Command(db, tx, "UPDATE profiles SET enabled=$enabled,revision=$revision,scopes=$scopes WHERE id=$id",
            ("$enabled", profile.Enabled ? 1 : 0), ("$revision", profile.Revision), ("$scopes", JsonSerializer.Serialize(profile.Scopes)),
            ("$id", profile.Id.ToString()));
        command.ExecuteNonQuery();
    }

    public AgentProfile SetEnabled(Guid id, bool enabled) => Write((db, tx) =>
    {
        var current = Profile(db, tx, id);
        if (current.Enabled == enabled) return current;
        var updated = current with { Enabled = enabled, Revision = checked(current.Revision + 1) };
        UpdateProfile(db, tx, updated);
        Audit(db, tx, id, null, enabled ? "enable" : "disable", "accepted");
        return updated;
    });

    public AgentProfile Grant(Guid id, AgentScope scope)
    {
        if (!scope.Read && !scope.Write) throw new ArgumentException("Choose read, write, or both.");
        var path = AgentPermissions.Normalize(scope.Path);
        scope = scope with { Path = path };
        if (RemoteLocation.IsRemote(path))
        {
            if (string.IsNullOrWhiteSpace(scope.AccountBinding) || string.IsNullOrWhiteSpace(scope.ConnectionRevision))
                throw new ArgumentException("Cloud grants require a verified account and connection revision.");
        }
        else
        {
            AgentPermissions.CheckLocalAncestors(path);
            if (!Directory.Exists(path)) throw new ArgumentException("Choose an existing filesystem directory.");
        }
        return Write((db, tx) =>
        {
            var current = Profile(db, tx, id);
            var scopes = current.Scopes.Where(item => !SameRoot(item.Path, path)).Append(scope).ToArray();
            if (scopes.Length > 50) throw new ArgumentException("An agent can have at most 50 approved roots.");
            var updated = current with { Revision = checked(current.Revision + 1), Scopes = scopes };
            UpdateProfile(db, tx, updated);
            Audit(db, tx, id, null, "grant", "accepted");
            return updated;
        });
    }

    public AgentProfile Revoke(Guid id, string path) => Write((db, tx) =>
    {
        var current = Profile(db, tx, id);
        var scopes = current.Scopes.Where(item => !SameRoot(item.Path, path)).ToArray();
        if (scopes.Length == current.Scopes.Count) throw new ArgumentException("The grant was not found.");
        var updated = current with { Revision = checked(current.Revision + 1), Scopes = scopes };
        UpdateProfile(db, tx, updated);
        Audit(db, tx, id, null, "revoke", "accepted");
        return updated;
    });

    private static bool SameRoot(string left, string right) => AgentPermissions.Contains(left, right) && AgentPermissions.Contains(right, left);
    private static string Digest(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    public AgentPlanHeader SavePlan(AgentProfile reviewedProfile, MigrationPlan plan)
    {
        var json = JsonSerializer.Serialize(plan);
        if (Encoding.UTF8.GetByteCount(json) > PlanLimit)
            throw new AgentAccessException("plan_too_large", "The reviewed selection is too large. Choose a smaller source scope.");
        return Write((db, tx) =>
        {
            var current = EnabledProfile(db, tx, reviewedProfile.Id);
            if (current.Revision != reviewedProfile.Revision) throw new AgentAccessException("grant_changed", "Agent grants changed during review.");
            AgentPermissions.RequirePlan(current, plan);
            var now = DateTimeOffset.UtcNow;
            using (var prune = Command(db, tx, "DELETE FROM plans WHERE expires <= $now", ("$now", now.ToString("O"))))
                prune.ExecuteNonQuery();
            using (var count = Command(db, tx, "SELECT count(*) FROM plans WHERE profile_id=$profile",
                ("$profile", current.Id.ToString())))
                if (Convert.ToInt64(count.ExecuteScalar()) >= 40)
                    throw new AgentAccessException("plan_limit", "Too many pending plans. Wait for expired plans before reviewing again.");
            var header = new AgentPlanHeader(Guid.NewGuid(), current.Id, current.Revision, Digest(json), now, now + PlanLifetime,
                plan.Request.SourcePath, plan.Request.DestinationPath, plan.Files.Count, plan.TotalBytes, plan.Conflicts,
                plan.Issues.Count(issue => issue.IsBlocking), plan.Request.ZeroLocalFileCopies, false);
            using var command = Command(db, tx,
                "INSERT INTO plans VALUES($id,$profile,$revision,$digest,$header,$plan,$expires,0)",
                ("$id", header.Id.ToString()), ("$profile", current.Id.ToString()), ("$revision", current.Revision),
                ("$digest", header.Digest), ("$header", JsonSerializer.Serialize(header)), ("$plan", json),
                ("$expires", header.ExpiresAt.ToString("O")));
            command.ExecuteNonQuery();
            Audit(db, tx, current.Id, header.Id, "plan", "created");
            return header;
        });
    }

    private static AgentReviewedPlan ReadPlan(SqliteConnection db, SqliteTransaction? tx, Guid id)
    {
        using var command = Command(db, tx, "SELECT header,plan,digest,approved,profile_id,revision,expires FROM plans WHERE id=$id", ("$id", id.ToString()));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new AgentAccessException("plan_missing", "Reviewed agent plan was not found.");
        var header = JsonSerializer.Deserialize<AgentPlanHeader>(reader.GetString(0)) ?? throw new IOException("Reviewed plan is unreadable.");
        var json = reader.GetString(1);
        if (header.Id != id || header.Digest != reader.GetString(2) || header.Digest != Digest(json) ||
            header.ProfileId.ToString() != reader.GetString(4) || header.Revision != reader.GetInt32(5) || header.ExpiresAt.ToString("O") != reader.GetString(6))
            throw new AgentAccessException("plan_changed", "The reviewed plan has changed.");
        var plan = JsonSerializer.Deserialize<MigrationPlan>(json) ?? throw new IOException("Reviewed plan is unreadable.");
        if (header.Source != plan.Request.SourcePath || header.Destination != plan.Request.DestinationPath ||
            header.Files != plan.Files.Count || header.Bytes != plan.TotalBytes || header.Conflicts != plan.Conflicts ||
            header.BlockingIssues != plan.Issues.Count(issue => issue.IsBlocking) || header.ZeroLocalFileCopies != plan.Request.ZeroLocalFileCopies)
            throw new AgentAccessException("plan_changed", "The reviewed plan has changed.");
        return new(header with { Approved = reader.GetBoolean(3) }, plan);
    }

    public AgentReviewedPlan GetPlan(Guid id)
    {
        using var db = Open();
        return ReadPlan(db, null, id);
    }

    public IReadOnlyList<AgentPlanHeader> ListPlans(Guid profileId)
    {
        using var db = Open();
        using var command = Command(db, null, "SELECT header,approved FROM plans WHERE profile_id=$id AND expires>$now ORDER BY expires DESC LIMIT 40",
            ("$id", profileId.ToString()), ("$now", DateTimeOffset.UtcNow.ToString("O")));
        using var reader = command.ExecuteReader();
        var results = new List<AgentPlanHeader>();
        while (reader.Read()) results.Add(JsonSerializer.Deserialize<AgentPlanHeader>(reader.GetString(0))! with { Approved = reader.GetBoolean(1) });
        return results;
    }

    private static void ValidatePlan(AgentProfile profile, AgentReviewedPlan reviewed)
    {
        if (profile.Id != reviewed.Header.ProfileId) throw new AgentAccessException("plan_denied", "Plan does not belong to this agent profile.");
        if (profile.Revision != reviewed.Header.Revision || reviewed.Header.ExpiresAt <= DateTimeOffset.UtcNow)
            throw new AgentAccessException("plan_stale", "Agent grants or plan expiry changed. Review a new plan.");
        if (!reviewed.Plan.CanStart) throw new AgentAccessException("plan_blocked", "Resolve plan conflicts and blocking issues before approval.");
        AgentPermissions.RequirePlan(profile, reviewed.Plan);
    }

    // Trusted user-side entry point only. There is deliberately no MCP approval tool.
    public AgentPlanHeader Approve(Guid id, string digest) => Write((db, tx) =>
    {
        var reviewed = ReadPlan(db, tx, id);
        var profile = EnabledProfile(db, tx, reviewed.Header.ProfileId);
        ValidatePlan(profile, reviewed);
        if (!string.Equals(reviewed.Header.Digest, digest, StringComparison.OrdinalIgnoreCase))
            throw new AgentAccessException("plan_changed", "Approval digest does not match the reviewed plan.");
        using var command = Command(db, tx, "UPDATE plans SET approved=1 WHERE id=$id", ("$id", id.ToString()));
        command.ExecuteNonQuery();
        Audit(db, tx, profile.Id, id, "approve", "accepted");
        return reviewed.Header with { Approved = true };
    });

    internal T WithProfile<T>(Guid profileId, string operation, Guid? reference, Func<AgentProfile, T> action)
    {
        try
        {
            return Write((db, tx) =>
            {
                var profile = EnabledProfile(db, tx, profileId);
                var result = action(profile);
                Audit(db, tx, profileId, reference, operation, "accepted");
                return result;
            });
        }
        catch (AgentAccessException)
        {
            RecordAudit(profileId, reference, operation, "denied");
            throw;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            RecordAudit(profileId, reference, operation, "failed");
            throw;
        }
    }

    internal T WithApprovedPlan<T>(Guid profileId, Guid planId, Func<AgentProfile, AgentReviewedPlan, T> action)
    {
        try
        {
            return Write((db, tx) =>
            {
                var profile = EnabledProfile(db, tx, profileId);
                var reviewed = ReadPlan(db, tx, planId);
                ValidatePlan(profile, reviewed);
                if (!reviewed.Header.Approved)
                    throw new AgentAccessException("approval_required", "Approve the immutable plan in DriveMover before starting.");
                var result = action(profile, reviewed);
                Audit(db, tx, profileId, planId, "submit", "accepted");
                return result;
            });
        }
        catch (AgentAccessException)
        {
            RecordAudit(profileId, planId, "submit", "denied");
            throw;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            RecordAudit(profileId, planId, "submit", "failed");
            throw;
        }
    }

    public void RecordAudit(Guid profile, Guid? reference, string operation, string outcome) =>
        Write((db, tx) => { Audit(db, tx, profile, reference, operation, outcome); return true; });

    private static void Audit(SqliteConnection db, SqliteTransaction tx, Guid profile, Guid? reference, string operation, string outcome)
    {
        using var command = Command(db, tx,
            """
            INSERT INTO audit VALUES($at,$profile,$reference,$operation,$outcome);
            DELETE FROM audit WHERE rowid NOT IN (SELECT rowid FROM audit ORDER BY rowid DESC LIMIT 1000);
            """, ("$at", DateTimeOffset.UtcNow.ToString("O")), ("$profile", profile.ToString()),
            ("$reference", reference?.ToString()), ("$operation", operation), ("$outcome", outcome));
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<AgentAuditEntry> ListAudit(Guid profile)
    {
        using var db = Open();
        using var command = Command(db, null, "SELECT at,profile_id,reference_id,operation,outcome FROM audit WHERE profile_id=$id ORDER BY rowid DESC LIMIT 100",
            ("$id", profile.ToString()));
        using var reader = command.ExecuteReader();
        var results = new List<AgentAuditEntry>();
        while (reader.Read()) results.Add(new(DateTimeOffset.Parse(reader.GetString(0)), Guid.Parse(reader.GetString(1)),
            reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)), reader.GetString(3), reader.GetString(4)));
        return results;
    }
}
