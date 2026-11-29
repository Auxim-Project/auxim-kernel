using System.Text.Json;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Auxim.Core.Config;
using Auxim.Core.Runtime;

namespace Auxim.Core.State;

public sealed class SessionStore
{
    private readonly string _sessionsDir;
    private readonly string _currentSessionPath;

    public SessionStore(string? home = null)
    {
        home ??= ConfigLoader.GetAuximHome();
        _sessionsDir = Path.Combine(home, "sessions");
        _currentSessionPath = Path.Combine(home, "current_session");
        Directory.CreateDirectory(_sessionsDir);
    }

    public SessionDocument GetOrCreateCurrent()
    {
        var currentId = GetCurrentSessionId();
        if (!string.IsNullOrWhiteSpace(currentId))
        {
            var existing = TryLoad(currentId);
            if (existing is not null)
            {
                return existing;
            }
        }

        return NewSession();
    }

    public SessionDocument NewSession(string? title = null, bool makeCurrent = true)
    {
        var now = DateTimeOffset.UtcNow;
        var session = new SessionDocument
        {
            Id = $"session-{now:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..33],
            Title = string.IsNullOrWhiteSpace(title) ? "Untitled session" : title,
            CreatedAt = now,
            UpdatedAt = now,
            Messages = [],
        };

        Save(session);
        if (makeCurrent)
        {
            SetCurrent(session.Id);
        }

        return session;
    }

    public IReadOnlyList<SessionRecord> List()
    {
        return Directory.GetFiles(_sessionsDir, "*.json")
            .Select(path => TryLoad(Path.GetFileNameWithoutExtension(path)))
            .Where(session => session is not null)
            .Select(session => new SessionRecord(
                session!.Id,
                session.CreatedAt,
                session.UpdatedAt,
                session.Title))
            .OrderByDescending(record => record.UpdatedAt)
            .ToArray();
    }

    public SessionDocument? TryLoad(string id)
    {
        var path = SessionPath(id);
        if (!File.Exists(path))
        {
            return null;
        }

        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<SessionDocument>(json, JsonOptions());
    }

    public void Save(SessionDocument session) => Save(session, CancellationToken.None);

    private void Save(SessionDocument session, CancellationToken cancellationToken)
    {
        var updatedAt = DateTimeOffset.UtcNow;
        var previousUpdatedAt = session.UpdatedAt;
        session.UpdatedAt = updatedAt;
        try
        {
            var json = JsonSerializer.Serialize(session, JsonOptions());
            var path = SessionPath(session.Id);
            var temporaryPath = Path.Combine(_sessionsDir, $".session-{Guid.NewGuid():N}.tmp");
            var temporaryCreated = false;
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }
                using (var stream = OperatingSystem.IsWindows()
                    ? CreateWindowsTemporaryFile(temporaryPath)
                    : new FileStream(temporaryPath, options))
                {
                    temporaryCreated = true;
                    using var writer = new StreamWriter(stream);
                    writer.Write(json + Environment.NewLine);
                }
                if (!OperatingSystem.IsWindows())
                {
                    UnixFileMode? existingMode;
                    try
                    {
                        existingMode = File.GetUnixFileMode(path);
                    }
                    catch (FileNotFoundException)
                    {
                        existingMode = null;
                    }
                    File.SetUnixFileMode(temporaryPath,
                        existingMode ?? (UnixFileMode.UserRead | UnixFileMode.UserWrite));
                }
                cancellationToken.ThrowIfCancellationRequested();
                if (OperatingSystem.IsWindows())
                {
                    if (File.Exists(path))
                    {
                        File.Replace(temporaryPath, path, destinationBackupFileName: null, ignoreMetadataErrors: false);
                    }
                    else
                    {
                        File.Move(temporaryPath, path);
                    }
                }
                else
                {
                    File.Move(temporaryPath, path, overwrite: true);
                }
            }
            finally
            {
                try
                {
                    if (temporaryCreated)
                    {
                        File.Delete(temporaryPath);
                    }
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Auxim.Core.Logging.AuximLog.Warning($"Session temporary file cleanup failed: {exception.Message}",
                        Path.GetDirectoryName(_sessionsDir));
                }
            }
        }
        catch
        {
            session.UpdatedAt = previousUpdatedAt;
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsTemporaryFile(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new InvalidOperationException("The current Windows identity has no user SID.");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None,
            4096, FileOptions.None, security);
    }

    public void AppendTurn(SessionDocument session, string userMessage, string assistantMessage)
        => AppendTurn(session, userMessage, assistantMessage, CancellationToken.None);

    internal void AppendTurn(
        SessionDocument session, string userMessage, string assistantMessage, CancellationToken cancellationToken)
    {
        var pending = new SessionDocument
        {
            Id = session.Id,
            Title = session.Title,
            CreatedAt = session.CreatedAt,
            Messages = [.. session.Messages, new AgentMessage("user", userMessage), new AgentMessage("assistant", assistantMessage)],
        };
        if (session.Messages.Count == 0 && pending.Title == "Untitled session")
        {
            pending.Title = userMessage.Length <= 60 ? userMessage : userMessage[..60];
        }

        Save(pending, cancellationToken);
        session.Title = pending.Title;
        session.UpdatedAt = pending.UpdatedAt;
        session.Messages.Add(pending.Messages[^2]);
        session.Messages.Add(pending.Messages[^1]);
    }

    public void SetCurrent(string id)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_currentSessionPath) ?? ".");
        File.WriteAllText(_currentSessionPath, id + Environment.NewLine);
    }

    public string GetCurrentSessionId()
    {
        return File.Exists(_currentSessionPath)
            ? File.ReadAllText(_currentSessionPath).Trim()
            : "";
    }

    public void ClearCurrent()
    {
        if (File.Exists(_currentSessionPath))
        {
            File.Delete(_currentSessionPath);
        }
    }

    private string SessionPath(string id)
    {
        var safeId = string.Concat(id.Where(character =>
            char.IsLetterOrDigit(character) || character is '-' or '_'));
        return Path.Combine(_sessionsDir, safeId + ".json");
    }

    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
}

public sealed class SessionDocument
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "Untitled session";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<AgentMessage> Messages { get; set; } = [];
}
