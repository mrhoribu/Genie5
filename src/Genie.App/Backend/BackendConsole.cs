using System.Runtime.InteropServices;

namespace Genie.App.Backend;

/// <summary>
/// Somewhere for <c>--backend</c> to say things when no frontend is attached.
/// Genie5.exe is a windowed program, so on Windows it has no console of its own;
/// started from a terminal it can use that one. A start that fails also shows a
/// message box there, because a shortcut has no terminal and would otherwise do
/// nothing at all.
/// </summary>
internal static class BackendConsole
{
    private const int AttachParentProcess = -1;

    public static void Attach()
    {
        if (!OperatingSystem.IsWindows() || !AttachConsole(AttachParentProcess)) return;
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
    }

    public static void Write(string line)
    {
        try { Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}"); }
        catch (IOException) { /* the terminal that started us was closed */ }
    }

    public static void Fail(string problem)
    {
        Write(problem);
        if (OperatingSystem.IsWindows())
            MessageBox(0, problem, "Genie 5 --backend", 0x10 /* error icon */);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "MessageBoxW")]
    private static extern int MessageBox(nint owner, string text, string caption, uint type);
}
