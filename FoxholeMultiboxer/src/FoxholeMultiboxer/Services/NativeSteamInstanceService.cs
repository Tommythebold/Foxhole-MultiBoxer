using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using FoxholeMultiboxer.Models;
using Microsoft.Win32.SafeHandles;

namespace FoxholeMultiboxer.Services;
public static class NativeSteamInstanceService
{
    public static string InstanceDirectory(Guid accountId) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "FoxholeMultiboxerV2", "SteamInstances", accountId.ToString("N"));

    internal static bool HasCurrentRtssProfileStamp(Guid accountId, string profileStamp)
    {
        var path = Path.Combine(InstanceDirectory(accountId), ".rtss-profile-stamp");
        try { return File.Exists(path) && string.Equals(File.ReadAllText(path), profileStamp, StringComparison.Ordinal); }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static void SaveRtssProfileStamp(Guid accountId, string profileStamp)
    {
        var root = InstanceDirectory(accountId);
        RejectReparseAncestors(root);
        var path = Path.Combine(root, ".rtss-profile-stamp");
        var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporaryPath, profileStamp, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    internal static string? FindSteamApps(string gamePath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(gamePath))!);
        for (var current = directory; current is not null; current = current.Parent)
            if (current.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase)) return current.FullName;
        return null;
    }

    public static string EnsureInstance(AppConfiguration config, GameAccount account, SecurityIdentifier sid)
    {
        var library = FindSteamApps(config.FoxholePath)
            ?? throw new InvalidOperationException("Foxhole must be inside a Steam library's steamapps folder.");
        if (!File.Exists(config.SteamPath) || !Directory.Exists(library))
            throw new DirectoryNotFoundException("The configured Steam client or Foxhole library is missing.");

        var root = InstanceDirectory(account.Id);
        var parent = Path.GetDirectoryName(root)!;
        Directory.CreateDirectory(parent);
        RejectReparseAncestors(parent);
        if (!Directory.Exists(root))
        {

            Directory.CreateDirectory(root);

File.Copy(config.SteamPath, Path.Combine(root, "steam.exe"));
            GrantInstanceAccess(root, sid);
            CreateJunction(Path.Combine(root, "steamapps"), library);
        }
        else
        {
            RejectReparseAncestors(root);
            var link = new DirectoryInfo(Path.Combine(root, "steamapps"));
            if (link.LinkTarget is null || !string.Equals(
                    Path.GetFullPath(link.ResolveLinkTarget(true)?.FullName ?? ""),
                    Path.GetFullPath(library), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The Steam instance's steamapps link does not point to the configured library. Review the instance folder before continuing: " + root);
        }
        var executable = Path.Combine(root, "steam.exe");
        if (!File.Exists(executable))
            throw new IOException("The Steam instance is incomplete. Review the instance folder before retrying: " + root);
        return executable;
    }

    private static void RejectReparseAncestors(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Steam instance directories cannot be reparse points: " + directory.FullName);
    }

    private static void GrantInstanceAccess(string root, SecurityIdentifier sid)
    {
        var directory = new DirectoryInfo(root);
        var security = directory.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var inheritance = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var principal in new[]
        {
            WindowsIdentity.GetCurrent().User!,
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
        })
            security.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl,
                inheritance, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Modify,
            inheritance,
            PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

private static void CreateJunction(string path, string target)
    {
        Directory.CreateDirectory(path);
        using var handle = CreateFile(path, 0x40000000, 0, 0, 3, 0x02200000, 0);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var substitute = Encoding.Unicode.GetBytes(@"\??\" + Path.GetFullPath(target));
        var print = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        var buffer = new byte[checked(16 + substitute.Length + 2 + print.Length + 2)];
        if (buffer.Length > 16384) throw new IOException("Junction target is too long.");
        BitConverter.GetBytes(0xA0000003u).CopyTo(buffer, 0);
        BitConverter.GetBytes(checked((ushort)(buffer.Length - 8))).CopyTo(buffer, 4);
        BitConverter.GetBytes((ushort)0).CopyTo(buffer, 8);
        BitConverter.GetBytes(checked((ushort)substitute.Length)).CopyTo(buffer, 10);
        BitConverter.GetBytes(checked((ushort)(substitute.Length + 2))).CopyTo(buffer, 12);
        BitConverter.GetBytes(checked((ushort)print.Length)).CopyTo(buffer, 14);
        substitute.CopyTo(buffer, 16);
        print.CopyTo(buffer, 16 + substitute.Length + 2);
        if (!DeviceIoControl(handle, 0x000900A4, buffer, buffer.Length, 0, 0, out _, 0))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security,
        uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize,
        nint output, int outputSize, out int returned, nint overlapped);
}
