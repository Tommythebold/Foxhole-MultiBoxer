using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class WindowsCredentialVault
{
    private const uint GenericCredential = 1;
    private const uint PersistLocalMachine = 2;
    private const uint ProtectUiForbidden = 1;
    private static readonly string FallbackDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FoxholeMultiboxerV2", "credentials");

    public static string TargetFor(GameAccount account) => $"FoxholeMultiboxerV2/{account.Id:N}";

    public bool Exists(GameAccount account)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (File.Exists(FallbackPath(account))) return true;
        var found = CredRead(TargetFor(account), GenericCredential, 0, out var credential);
        if (found) CredFree(credential);
        return found;
    }

    public void Store(GameAccount account, SecureString password)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Credential Manager is available only on Windows.");
        if (password.Length == 0) throw new ArgumentException("Enter a non-empty Windows account password.", nameof(password));
        var secret = Marshal.SecureStringToGlobalAllocUnicode(password);
        var credentialWritten = false;
        var credentialError = 0;
        try
        {
            var entry = new NativeCredential
            {
                Type = GenericCredential,
                TargetName = TargetFor(account),
                Comment = "Foxhole Multiboxer 2.0 native account",
                CredentialBlobSize = checked((uint)(password.Length * sizeof(char))),
                CredentialBlob = secret,
                Persist = PersistLocalMachine,
                UserName = $"{account.WindowsDomain}\\{account.WindowsUserName}"
            };
            credentialWritten = CredWrite(ref entry, 0);
            if (!credentialWritten) credentialError = Marshal.GetLastWin32Error();
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(secret); }

        if (credentialWritten)
        {
            DeleteFallback(account);
            return;
        }

        try
        {
            StoreFallback(account, password);

_ = CredDelete(TargetFor(account), GenericCredential, 0);
        }
        catch (Exception fallbackError)
        {
            var nativeError = new Win32Exception(credentialError);
            throw new InvalidOperationException(
                $"Windows Credential Manager could not save the native account credential (Windows error {credentialError}: {nativeError.Message}), and the encrypted Windows-profile fallback could not be saved: {fallbackError.Message}",
                fallbackError);
        }
    }

    public SecureString Read(GameAccount account)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows Credential Manager is available only on Windows.");
        var fallbackPath = FallbackPath(account);
        if (File.Exists(fallbackPath)) return ReadFallback(account, fallbackPath);
        if (!CredRead(TargetFor(account), GenericCredential, 0, out var pointer))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1168) throw new Win32Exception(error, $"Windows Credential Manager could not read the saved password for {account.WindowsDomain}\\{account.WindowsUserName}.");
            throw new InvalidOperationException($"No Windows password is saved for {account.WindowsDomain}\\{account.WindowsUserName}. Edit the account and save its password first.");
        }
        try
        {
            var credential = Marshal.PtrToStructure<NativeCredential>(pointer);
            if (credential.CredentialBlob == 0 || credential.CredentialBlobSize == 0)
                throw new InvalidOperationException("The saved Windows credential is empty. Edit the account and save its password again.");
            var secure = new SecureString();
            var charCount = checked((int)credential.CredentialBlobSize / sizeof(char));
            for (var index = 0; index < charCount; index++)
            {
                var value = (char)Marshal.ReadInt16(credential.CredentialBlob, index * sizeof(char));
                if (value == '\0') break;
                secure.AppendChar(value);
            }
            secure.MakeReadOnly();
            return secure;
        }
        finally { CredFree(pointer); }
    }

    public void Delete(GameAccount account)
    {
        if (!OperatingSystem.IsWindows()) return;
        DeleteFallback(account);
        if (!CredDelete(TargetFor(account), GenericCredential, 0))
        {
            var error = Marshal.GetLastWin32Error();
            if (error != 1168) throw new Win32Exception(error, "Windows Credential Manager could not remove the native account credential.");
        }
    }

    private static string FallbackPath(GameAccount account) => Path.Combine(FallbackDirectory, $"{account.Id:N}.dpapi");

    private static void StoreFallback(GameAccount account, SecureString password)
    {
        var securePointer = Marshal.SecureStringToGlobalAllocUnicode(password);
        var plain = new byte[checked(password.Length * sizeof(char))];
        try
        {
            Marshal.Copy(securePointer, plain, 0, plain.Length);
            var protectedValue = Protect(plain, account.Id.ToByteArray());
            Directory.CreateDirectory(FallbackDirectory);
            var destination = FallbackPath(account);
            var temporary = destination + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, protectedValue);
                File.Move(temporary, destination, overwrite: true);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(protectedValue);
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            Marshal.ZeroFreeGlobalAllocUnicode(securePointer);
        }
    }

    private static SecureString ReadFallback(GameAccount account, string path)
    {
        var encrypted = File.ReadAllBytes(path);
        byte[]? plain = null;
        try
        {
            plain = Unprotect(encrypted, account.Id.ToByteArray());
            if (plain.Length == 0 || plain.Length % sizeof(char) != 0)
                throw new InvalidDataException("The encrypted Windows account credential has an invalid length.");
            var secure = new SecureString();
            for (var index = 0; index < plain.Length; index += sizeof(char))
                secure.AppendChar((char)(plain[index] | (plain[index + 1] << 8)));
            secure.MakeReadOnly();
            return secure;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(encrypted);
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static void DeleteFallback(GameAccount account)
    {
        var path = FallbackPath(account);
        if (File.Exists(path)) File.Delete(path);
    }

    private static byte[] Protect(byte[] value, byte[] entropy) => TransformWithDpapi(value, entropy, protect: true);
    private static byte[] Unprotect(byte[] value, byte[] entropy) => TransformWithDpapi(value, entropy, protect: false);

    private static byte[] TransformWithDpapi(byte[] value, byte[] entropy, bool protect)
    {
        var input = CreateBlob(value);
        var optionalEntropy = CreateBlob(entropy);
        DataBlob output = default;
        nint description = 0;
        try
        {
            var succeeded = protect
                ? CryptProtectData(ref input, "Foxhole Multiboxer 2.0 account credential", ref optionalEntropy, 0, 0, ProtectUiForbidden, out output)
                : CryptUnprotectData(ref input, out description, ref optionalEntropy, 0, 0, ProtectUiForbidden, out output);
            if (!succeeded) throw new Win32Exception(Marshal.GetLastWin32Error(), protect ? "Windows could not encrypt the account credential for this user profile." : "Windows could not decrypt the account credential for this user profile.");
            try
            {
                var result = new byte[checked((int)output.Size)];
                Marshal.Copy(output.Data, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (!protect && output.Data != 0 && output.Size > 0) ZeroMemory(output.Data, output.Size);
                if (output.Data != 0) _ = LocalFree(output.Data);
            }
        }
        finally
        {
            if (input.Data != 0 && input.Size > 0) ZeroMemory(input.Data, input.Size);
            Marshal.FreeHGlobal(input.Data);
            Marshal.FreeHGlobal(optionalEntropy.Data);
            if (description != 0) _ = LocalFree(description);
        }
    }

    private static DataBlob CreateBlob(byte[] value)
    {
        var pointer = Marshal.AllocHGlobal(Math.Max(value.Length, 1));
        if (value.Length > 0) Marshal.Copy(value, 0, pointer, value.Length);
        return new DataBlob { Size = checked((uint)value.Length), Data = pointer };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public uint Size; public nint Data; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeCredential
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public nint Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredWrite(ref NativeCredential credential, uint flags);
    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredRead(string target, uint type, uint flags, out nint credential);
    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CredDelete(string target, uint type, uint flags);
    [DllImport("advapi32.dll")] private static extern void CredFree(nint buffer);

    [DllImport("crypt32.dll", EntryPoint = "CryptProtectData", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptProtectData(ref DataBlob input, string description, ref DataBlob entropy, nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", EntryPoint = "CryptUnprotectData", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CryptUnprotectData(ref DataBlob input, out nint description, ref DataBlob entropy, nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint memory);
    private static void ZeroMemory(nint memory, uint length)
    {
        for (var index = 0; index < checked((int)length); index++) Marshal.WriteByte(memory, index, 0);
    }
}
