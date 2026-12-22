using DriveMover.Domain;

namespace DriveMover.Infrastructure;

public sealed record AgentScope(string Path, bool Read, bool Write, string? AccountBinding = null, string? ConnectionRevision = null);
public sealed record AgentProfile(Guid Id, string Name, bool Enabled, int Revision, IReadOnlyList<AgentScope> Scopes);

public sealed class AgentAccessException(string code, string message) : IOException(message)
{
    public string Code { get; } = code;
}

public static class AgentPermissions
{
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (RemoteLocation.IsRemote(path)) return RemoteLocation.Parse(path).ToString();
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("Agent filesystem paths must be absolute.");
        if (OperatingSystem.IsWindows() && (path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            path.Split('/', '\\').Any(part => part is not ("." or "..") && (part.EndsWith(' ') || part.EndsWith('.')))))
            throw new ArgumentException("Unsupported or ambiguous Windows path.");
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        // Windows directories can opt into case-sensitive names. Match the exact
        // granted spelling of directory components, while canonicalizing drive letters.
        if (OperatingSystem.IsWindows() && full.Length >= 2 && full[1] == ':')
            full = char.ToUpperInvariant(full[0]) + full[1..];
        return full;
    }

    public static bool Contains(string scope, string candidate)
    {
        var root = Normalize(scope);
        var path = Normalize(candidate);
        if (RemoteLocation.IsRemote(root))
        {
            if (!RemoteLocation.IsRemote(path)) return false;
            var remote = RemoteLocation.Parse(root);
            var location = RemoteLocation.Parse(path);
            return remote.Name == location.Name &&
                (remote.Folder.Length == 0 || location.Folder == remote.Folder ||
                    location.Folder.StartsWith(remote.Folder + "/", StringComparison.Ordinal));
        }
        if (RemoteLocation.IsRemote(path)) return false;
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        return path.Equals(root, StringComparison.Ordinal) || path.StartsWith(prefix, StringComparison.Ordinal);
    }

    public static AgentScope RequireScope(AgentProfile profile, string path, bool write,
        string? expectedBinding = null, string? expectedRevision = null)
    {
        if (!profile.Enabled) throw new AgentAccessException("agent_disabled", "This agent profile is disabled.");
        var normalized = Normalize(path);
        // Check lexical containment before inspecting filesystem attributes.
        var scope = profile.Scopes.Where(item => (write ? item.Write : item.Read) && Contains(item.Path, normalized))
            .Where(item => expectedBinding is null || item.AccountBinding == expectedBinding)
            .Where(item => expectedRevision is null || item.ConnectionRevision == expectedRevision)
            .OrderByDescending(item => item.Path.Length).FirstOrDefault();
        if (scope is null) throw new AgentAccessException("scope_denied", "The requested path or access mode is outside the agent's current grants.");
        if (RemoteLocation.IsRemote(normalized))
        {
            if (string.IsNullOrWhiteSpace(scope.AccountBinding) || string.IsNullOrWhiteSpace(scope.ConnectionRevision))
                throw new AgentAccessException("scope_denied", "The cloud grant must be bound to a verified account. Grant the connection again.");
        }
        else CheckLocalAncestors(normalized);
        return scope;
    }

    public static void RequirePlan(AgentProfile profile, MigrationPlan plan)
    {
        if (plan.Request.Action != MigrationAction.Copy || plan.Request.ConflictPolicy != ConflictPolicy.VerifyOrFail)
            throw new AgentAccessException("policy_denied", "Agent plans support verified copy with source preservation and conflict protection.");
        RequireScope(profile, plan.Request.SourcePath, false, plan.SourceAccountBinding, plan.ConnectionRevision);
        RequireScope(profile, plan.Request.DestinationPath, true, plan.DestinationAccountBinding, plan.ConnectionRevision);
        if (RemoteLocation.IsRemote(plan.Request.SourcePath) &&
            (string.IsNullOrWhiteSpace(plan.SourceAccountBinding) || string.IsNullOrWhiteSpace(plan.DestinationAccountBinding) ||
                string.IsNullOrWhiteSpace(plan.ConnectionRevision)))
            throw new AgentAccessException("scope_denied", "Cloud plan is missing verified account bindings.");
    }

    public static void CheckLocalAncestors(string path)
    {
        for (string? current = Normalize(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (IsMacSystemRootAlias(current)) continue;
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if (HasUnsupportedFlags(attributes))
                throw new AgentAccessException("scope_denied", "Agent filesystem scopes cannot traverse links, devices or offline placeholders.");
        }
    }

    private static bool HasUnsupportedFlags(FileAttributes attributes)
    {
        var flags = FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Device;
        if (OperatingSystem.IsWindows()) flags |= (FileAttributes)0x00440000;
        return (attributes & flags) != 0;
    }

    private static bool IsMacSystemRootAlias(string path)
    {
        if (!OperatingSystem.IsMacOS() || path is not ("/var" or "/tmp" or "/etc")) return false;
        try { return !HasUnsupportedFlags(File.GetAttributes("/private" + path)) && !HasUnsupportedFlags(File.GetAttributes("/private")); }
        catch (IOException) { return false; }
    }
}
