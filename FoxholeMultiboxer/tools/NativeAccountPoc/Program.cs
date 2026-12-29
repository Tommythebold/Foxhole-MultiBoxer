using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;

namespace FoxholeMultiboxer.NativeAccountPoc;

internal static class Program
{
    private const uint LogonWithProfile = 0x00000001;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    private static int Main(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("This proof of concept only runs on Windows.");
            return 2;
        }
        if (args.Length is < 1 or > 3 || args[0] is "-h" or "--help")
        {
            Console.WriteLine("Usage: NativeAccountPoc.exe <path-to-steam.exe> [windows-user] [domain]");
            Console.WriteLine("For a local account, omit domain or use the computer name.");
            return args.Length == 0 || args[0] is "-h" or "--help" ? 0 : 2;
        }

        var steamPath = Path.GetFullPath(args[0]);
        if (!File.Exists(steamPath) || !Path.GetFileName(steamPath).Equals("steam.exe", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("The first argument must name an existing Steam executable named steam.exe.");
            return 2;
        }

        var username = args.Length >= 2 ? args[1] : ReadLineRequired("Windows account name: ");
        var domain = args.Length >= 3 ? args[2] : Environment.MachineName;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(domain))
        {
            Console.Error.WriteLine("Both the Windows account name and domain/computer name are required.");
            return 2;
        }

        Console.WriteLine("Native Steam launch proof of concept");
        Console.WriteLine($"Account: {domain}\\{username}");
        Console.WriteLine($"Steam: {steamPath}");
        Console.WriteLine("This does not create or modify Windows accounts. It will not save the password.");
        Console.WriteLine("Steam multi-client use is unofficial and this test does not establish Foxhole compatibility.");
        Console.Write("Windows password (input hidden): ");
        using var password = ReadHiddenPassword();
        if (password.Length == 0)
        {
            Console.Error.WriteLine("\nNo password entered.");
            return 2;
        }
        Console.WriteLine();

        var ipcName = $"FoxholeMultiboxerV2-{Guid.NewGuid():N}";
        var commandLine = new StringBuilder($"\"{steamPath}\" -silent -master_ipc_name_override={ipcName}");
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        ProcessInformation process = default;
        nint unmanagedPassword = 0;
        try
        {
            unmanagedPassword = Marshal.SecureStringToGlobalAllocUnicode(password);
            if (!CreateProcessWithLogonW(username, domain, unmanagedPassword, LogonWithProfile,
                    steamPath, commandLine, CreateUnicodeEnvironment, 0,
                    Path.GetDirectoryName(steamPath), ref startup, out process))
            {
                var error = Marshal.GetLastWin32Error();
                Console.Error.WriteLine($"Windows refused to start Steam (error {error}): {new Win32Exception(error).Message}");
                Console.Error.WriteLine("No account or desktop permissions were changed by this tool.");
                return 1;
            }

            Console.WriteLine($"Windows created the Steam process (PID {process.ProcessId}).");
            Console.WriteLine("This confirms process creation only. Check whether Steam opens, signs into the intended account, persists its profile, and coexists with another Steam client.");
            Console.WriteLine("Steam is left running when this proof-of-concept process exits.");
            return 0;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Native Steam launch failed: {ex.Message}");
            return 1;
        }
        finally
        {
            if (unmanagedPassword != 0) Marshal.ZeroFreeGlobalAllocUnicode(unmanagedPassword);
            if (process.ThreadHandle != 0) CloseHandle(process.ThreadHandle);
            if (process.ProcessHandle != 0) CloseHandle(process.ProcessHandle);
        }
    }

    private static string ReadLineRequired(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine()?.Trim() ?? "";
    }

    private static SecureString ReadHiddenPassword()
    {
        var value = new SecureString();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0) value.RemoveAt(value.Length - 1);
                continue;
            }
            if (!char.IsControl(key.KeyChar)) value.AppendChar(key.KeyChar);
        }
        value.MakeReadOnly();
        return value;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public ushort ShowWindow, Reserved2Length;
        public nint Reserved2;
        public nint StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint ProcessHandle;
        public nint ThreadHandle;
        public uint ProcessId;
        public uint ThreadId;
    }

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessWithLogonW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithLogonW(
        string username, string domain, nint password, uint logonFlags,
        string applicationName, StringBuilder commandLine, uint creationFlags,
        nint environment, string? currentDirectory, ref StartupInfo startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
