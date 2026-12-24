using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DubDeck.Service;

/// <summary>Keeps other people on the same PC away from a DubDeck that runs with more rights than they have.</summary>
public static class Guard
{
    /// <summary>Takes "--name", "--name=true" or "--name=false" out of the arguments. Anything else is an error, not a silent "no".</summary>
    public static bool TakeSwitch(ref string[] args, string name)
    {
        bool on = false; var rest = new List<string>();
        foreach (var a in args)
            if (a.Equals(name, StringComparison.OrdinalIgnoreCase)) on = true;
            else if (!a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) rest.Add(a);
            else on = bool.TryParse(a[(name.Length + 1)..], out var v) ? v : throw new ArgumentException($"{a}: use {name}, {name}=true or {name}=false.");
        args = rest.ToArray();
        return on;
    }

    [SupportedOSPlatform("windows")]
    private static HashSet<SecurityIdentifier> Trusted()
    {
        using var me = WindowsIdentity.GetCurrent();
        return new()
        {
            new(WellKnownSidType.BuiltinAdministratorsSid, null), new(WellKnownSidType.LocalSystemSid, null), me.User!,
            new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"), // TrustedInstaller, the owner of Program Files
        };
    }

    [SupportedOSPlatform("windows")]
    private static bool OwnedBy(FileSystemSecurity acl, HashSet<SecurityIdentifier> who) => acl.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier o && who.Contains(o);

    /// <summary>Whoever can change the program can do everything the service can.</summary>
    [SupportedOSPlatform("windows")]
    public static void CheckProgramFolder(string dir)
    {
        const FileSystemRights change = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | (FileSystemRights)0x50000000; // and the generic "write" and "all"
        var trusted = Trusted();
        var folder = new DirectoryInfo(dir);
        foreach (var acl in folder.EnumerateFiles().Select(f => (FileSystemSecurity)f.GetAccessControl()).Prepend(folder.GetAccessControl()))
            if (!OwnedBy(acl, trusted) || acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(r =>
                    r.AccessControlType == AccessControlType.Allow && !r.PropagationFlags.HasFlag(PropagationFlags.InheritOnly)
                    && (r.FileSystemRights & change) != 0 && !trusted.Contains((SecurityIdentifier)r.IdentityReference)))
                throw new InvalidOperationException($"Other people on this PC can change the program in {dir}, and so take over the service. Put it in a folder under Program Files.");
    }

    /// <summary>Only administrators, Windows itself and the account that runs the server. Must happen before the job list is read.
    /// True if others could get in before.</summary>
    [SupportedOSPlatform("windows")]
    public static bool LockFolder(string dir)
    {
        var trusted = Trusted();
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var who in trusted.Where(s => !s.Value.StartsWith("S-1-5-80-", StringComparison.Ordinal) || s == WindowsIdentity.GetCurrent().User))
            acl.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        var folder = new DirectoryInfo(dir);
        if (!folder.Exists)
        {
            if (folder.Parent is { Exists: false } up) up.Create();
            folder.Create(acl); // locked from its first moment
            folder.Refresh();
        }
        if (folder.LinkTarget != null || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException($"{dir} is a link to another folder. Set DubDeck:DataDir to the real folder instead.");
        var now = folder.GetAccessControl();
        if (!OwnedBy(now, trusted)) throw new InvalidOperationException($"{dir} belongs to another account. Check what is in it, remove it, and start again.");
        bool wasOpen = !now.AreAccessRulesProtected;
        folder.SetAccessControl(acl);
        if (wasOpen) // now nobody else can add anything; what they left before must not be read
            foreach (var x in folder.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false }))
                if (x.Attributes.HasFlag(FileAttributes.ReparsePoint) || !OwnedBy(x is DirectoryInfo d ? d.GetAccessControl() : ((FileInfo)x).GetAccessControl(), trusted))
                {
                    folder.SetAccessControl(Open(acl)); // not "done": check again at the next start
                    throw new InvalidOperationException($"{x.FullName} was put there by another account. Check it, remove it, and start again.");
                }
        return wasOpen;
    }

    [SupportedOSPlatform("windows")]
    private static DirectorySecurity Open(DirectorySecurity acl) { acl.SetAccessRuleProtection(false, false); return acl; }
}
