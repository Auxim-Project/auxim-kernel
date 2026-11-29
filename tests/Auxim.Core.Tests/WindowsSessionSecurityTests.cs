using System.Security.AccessControl;
using System.Security.Principal;
using System.Runtime.Versioning;
using Auxim.Core.State;
using Xunit;

namespace Auxim.Core.Tests;

[SupportedOSPlatform("windows")]
public sealed class WindowsSessionSecurityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"auxim-session-acl-{Guid.NewGuid():N}");

    [WindowsFact]
    public void AtomicReplacementPreservesRestrictedDacl()
    {
        var store = CreateStoreWithBroadInheritance();
        var session = store.NewSession(makeCurrent: false);
        var path = SessionPath(session);
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser(), FileSystemRights.FullControl, AccessControlType.Allow));
        new FileInfo(path).SetAccessControl(security);
        var originalDacl = AccessRules(new FileInfo(path).GetAccessControl(AccessControlSections.Access));

        store.AppendTurn(session, "prompt", "answer");

        var replacedSecurity = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        Assert.True(replacedSecurity.AreAccessRulesProtected);
        Assert.Equal(originalDacl, AccessRules(replacedSecurity));
        Assert.Equal(2, store.TryLoad(session.Id)!.Messages.Count);
    }

    [WindowsFact]
    public void NewSessionDoesNotInheritBroadReadAccess()
    {
        var store = CreateStoreWithBroadInheritance();
        var session = store.NewSession(makeCurrent: false);
        var security = new FileInfo(SessionPath(session)).GetAccessControl(AccessControlSections.Access);
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>();

        Assert.True(security.AreAccessRulesProtected);
        Assert.DoesNotContain(rules, rule => rule.IdentityReference.Equals(everyone)
            && rule.AccessControlType == AccessControlType.Allow
            && (rule.FileSystemRights & FileSystemRights.ReadData) != 0);
    }

    [WindowsFact]
    public void FailedReplacementPreservesFileAndRemovesTemporaryFile()
    {
        var store = CreateStoreWithBroadInheritance();
        var session = store.NewSession(makeCurrent: false);
        var path = SessionPath(session);
        var original = File.ReadAllText(path);
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var exception = Record.Exception(() => store.AppendTurn(session, "prompt", "answer"));
            Assert.True(exception is IOException or UnauthorizedAccessException, $"Unexpected exception: {exception}");
        }

        Assert.Equal(original, File.ReadAllText(path));
        Assert.Empty(session.Messages);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, "*.tmp"));
    }

    private SessionStore CreateStoreWithBroadInheritance()
    {
        var store = new SessionStore(_root);
        var directory = new DirectoryInfo(Path.Combine(_root, "sessions"));
        Assert.Equal("NTFS", new DriveInfo(Path.GetPathRoot(directory.FullName)!).DriveFormat);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        const InheritanceFlags inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        security.AddAccessRule(new FileSystemAccessRule(CurrentUser(), FileSystemRights.FullControl,
            inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.ReadAndExecute, inheritance, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
        return store;
    }

    private static string[] AccessRules(FileSecurity security) => security
        .GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
        .Select(rule => $"{rule.IdentityReference.Value}:{rule.AccessControlType}:{rule.FileSystemRights}")
        .OrderBy(rule => rule, StringComparer.Ordinal).ToArray();

    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new InvalidOperationException("The current Windows identity has no user SID.");
    }

    private string SessionPath(SessionDocument session) => Path.Combine(_root, "sessions", session.Id + ".json");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}

internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Requires Windows and an NTFS temporary directory.";
        }
    }
}
