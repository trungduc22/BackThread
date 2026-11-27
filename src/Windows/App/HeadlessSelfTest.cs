using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using BackThread.App.Services;
using NativeShellKit.DesignSystem.Controls;

namespace BackThread.App;

internal static partial class HeadlessSelfTest
{
    internal static int Run(bool requireAot)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            string[] clrModules = process.Modules.Cast<ProcessModule>().Select(module => module.ModuleName)
                .Where(name => name.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase) ||
                               name.Equals("clrjit.dll", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            bool native = !RuntimeFeature.IsDynamicCodeSupported && clrModules.Length == 0;
            int operations = AppIpcContract.Verify(requireReflectionDisabled: true);
            int qrSize = DashboardSelfTest.CheckQr();
            string? sdk = typeof(NskIcon).Assembly.GetName().Version?.ToString(3);
            int icons = NskIcon.Names.Count();
            string[] resources =
            [
                "BackThread.App.pri",
                "NativeShellKit.UI.pri",
                "App.xbf",
                "MainWindow.xbf",
                "Pages/AudioPage.xbf",
                "NativeShellKit.UI/Themes/DesignSystemThemeResources.xbf"
            ];
            string[] missing = resources.Where(path => !File.Exists(Path.Combine(AppContext.BaseDirectory, path))).ToArray();
            string[] windows = GetWindows(process);
            bool passed = (!requireAot || native) && windows.Length == 0 && sdk == "1.1.2" && icons == 58 && missing.Length == 0;
            Write(new(passed, native, clrModules, windows.Length, operations, qrSize, sdk, icons, missing, WindowClasses: windows));
            return passed ? 0 : 2;
        }
        catch (Exception ex)
        {
            Write(new(false, false, [], -1, 0, 0, null, 0, [], ex.ToString()));
            return 2;
        }
    }

    private static void Write(AppSelfTestResult result) =>
        Console.WriteLine(JsonSerializer.Serialize(result, AppJsonContext.Default.AppSelfTestResult));

    private static string[] GetWindows(Process process)
    {
        var windows = new Dictionary<nint, string>();
        EnumThreadCallback countWindow = (window, _) => { windows[window] = ReadClass(window); return true; };
        foreach (ProcessThread thread in process.Threads)
            EnumThreadWindows((uint)thread.Id, countWindow, 0);
        GC.KeepAlive(countWindow);

        // Message-only windows are outside the desktop window enumeration.
        const int messageOnly = -3;
        nint previous = 0;
        while ((previous = FindWindowEx(messageOnly, previous, 0, 0)) != 0)
        {
            GetWindowThreadProcessId(previous, out uint processId);
            if (processId == process.Id)
                windows[previous] = ReadClass(previous);
        }
        return windows.Values.ToArray();
    }

    private static unsafe string ReadClass(nint window)
    {
        const int size = 256;
        char* name = stackalloc char[size];
        int length = GetClassName(window, name, size);
        return length > 0 ? new string(name, 0, length) : "(unknown)";
    }

    [LibraryImport("user32.dll", EntryPoint = "GetClassNameW")]
    private static unsafe partial int GetClassName(nint window, char* name, int length);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumThreadCallback(nint window, nint data);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EnumThreadWindows(uint threadId, EnumThreadCallback callback, nint data);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW")]
    private static partial nint FindWindowEx(nint parent, nint after, nint className, nint windowName);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint processId);
}
