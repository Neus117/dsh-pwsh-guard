using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

// dsh-pwsh-guard 1.x — DSH's PowerShell entry point.
//
// DSH runs every pwsh command through `@deepseek-ai/dsh-pwsh-sandbox`, whose
// `pwshPath` config points at this exe. DSH therefore always calls us with the
// exact argv it would have given PowerShell 7:
//
//   pwsh-guard.exe -NoLogo -NoProfile -NonInteractive -Command <preamble+command>
//
// This exe carries no policy. It dot-sources guard.shim.ps1 in front of that
// command and forwards the argv to the real PowerShell, so the shim decides
// inside the session where the delete targets are actually resolved.
// Log path, target limits and protected-root extras reach the shim through
// environment variables, so there is exactly one reader of guard.config.json.
//
// Language level: C# 5 (the .NET Framework csc.exe that ships with Windows).

internal sealed class GuardSettings
{
    public string ShimPath { get; set; }
    public string LogPath { get; set; }
    public int MaxTargets { get; set; }
    public bool DenyWildcard { get; set; }
    public List<string> ExtraRoots { get; set; }
    public List<string> PwshCandidates { get; set; }
    public string Source { get; set; }
    public string Error { get; set; }

    public GuardSettings()
    {
        MaxTargets = 20;
        DenyWildcard = true;
        ExtraRoots = new List<string>();
        PwshCandidates = new List<string>();
    }
}

internal static class Program
{
    internal const string Version = "1.0.2";
    private const string Tag = "[pwsh-guard]";
    private const int ExitNoPwsh = 4;
    private const int ExitInternal = 5;

    private static int Main(string[] args)
    {
        try
        {
            // Our own diagnostics must survive a pipe: DSH decodes stderr as UTF-8.
            // (.NET Framework would otherwise write the console/OEM code page and
            // every non-ASCII exception message arrived as mojibake.)
            try { Console.OutputEncoding = new UTF8Encoding(false); } catch { }

            GuardSettings settings = LoadSettings();

            if (args.Length >= 1 && (args[0] == "--guard-info" || args[0] == "--guard-selftest"))
            {
                return PrintInfo(settings);
            }

            string shim = ResolvePath(settings.ShimPath);
            if (!File.Exists(shim))
            {
                Console.Error.WriteLine(Tag + " shim script missing: " + shim);
                Console.Error.WriteLine(Tag + " refusing to run unguarded; fix the path or reinstall (see README)");
                return ExitNoPwsh;
            }

            string real = ResolvePwsh(settings);
            if (real == null)
            {
                Console.Error.WriteLine(Tag + " no PowerShell executable found (checked " + string.Join(", ", settings.PwshCandidates.ToArray()) + " and PATH)");
                return ExitNoPwsh;
            }

            string[] forwarded = InjectShim(args, shim, settings);
            return Run(real, forwarded, settings);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Tag + " internal error (" + ex.GetType().Name + "): " + ex.Message);
            return ExitInternal;
        }
    }

    /// <summary>
    /// <summary>
    /// Prefix the -Command payload with the guard settings and a dot-source of
    /// the shim. Everything else (including a command without -Command) is
    /// forwarded untouched.
    ///
    /// The settings travel as `$env:` assignments inside the script text on
    /// purpose: touching ProcessStartInfo.EnvironmentVariables in .NET Framework
    /// throws "Item has already been added" when the parent environment contains
    /// names that differ only by case (measured 2026-12-08: both NO_PROXY and
    /// no_proxy, which made every guarded command fail with exit code 5).
    /// </summary>
    internal static string[] InjectShim(string[] args, string shim, GuardSettings settings)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "-Command", StringComparison.OrdinalIgnoreCase)
                || string.Equals(args[i], "-c", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length) return args;
                string[] copy = new string[args.Length];
                Array.Copy(args, copy, args.Length);
                string quotedPath = shim.Replace("'", "''");
                copy[i + 1] = Prelude(settings) + ". '" + quotedPath + "'; " + args[i + 1];
                return copy;
            }
        }
        return args;
    }

    private static string Prelude(GuardSettings settings)
    {
        StringBuilder sb = new StringBuilder(256);
        sb.Append("$env:DSH_GUARD_LOG='").Append(Single(ResolvePath(settings.LogPath))).Append("'; ");
        sb.Append("$env:DSH_GUARD_MAX_TARGETS='").Append(settings.MaxTargets).Append("'; ");
        sb.Append("$env:DSH_GUARD_DENY_WILDCARD='").Append(settings.DenyWildcard ? "1" : "0").Append("'; ");
        sb.Append("$env:DSH_GUARD_EXTRA_ROOTS='").Append(Single(string.Join(";", settings.ExtraRoots.ToArray()))).Append("'; ");
        return sb.ToString();
    }

    /// <summary>Escape a value for a single-quoted PowerShell literal.</summary>
    private static string Single(string value)
    {
        return value == null ? string.Empty : value.Replace("'", "''");
    }

    private static int Run(string real, string[] args, GuardSettings settings)
    {
        ProcessStartInfo start = new ProcessStartInfo();
        start.FileName = real;
        start.UseShellExecute = false;
        // Deliberately false. Measured on this machine: pwsh 7 (Store alias)
        // allocates a headless conhost either way in DSH's console-less context,
        // and CreateNoWindow=true silently loses the child's stdout/stderr
        // because a headless console takes over the standard handles. Leave the
        // default so output keeps flowing to DSH's pipes.
        start.CreateNoWindow = false;

        StringBuilder arguments = new StringBuilder();
        foreach (string arg in args)
        {
            if (arguments.Length > 0) arguments.Append(' ');
            arguments.Append(Quote(arg));
        }
        start.Arguments = arguments.ToString();

        // A timeout kills THIS process only. Put the real PowerShell in a job that
        // dies with us, so a killed call never leaves the command running as an
        // orphan holding its pipes (measured before this fix: 5 orphans, one of
        // them a 5-minute media job whose tool result never arrived).
        JobTree job = JobTree.Create();
        try
        {
            using (Process child = Process.Start(start))
            {
                if (child == null)
                {
                    Console.Error.WriteLine(Tag + " failed to start " + real);
                    return ExitNoPwsh;
                }
                if (job != null && !job.Attach(child))
                {
                    Console.Error.WriteLine(Tag + " WARNING: could not attach the command to the kill-with-guard job; a timeout may leave it running");
                }
                child.WaitForExit();
                int exitCode = child.ExitCode;
                // Normal completion: disarm, so a deliberately detached background
                // process started by the command is not killed on our exit.
                if (job != null) job.Dispose(disarm: true);
                job = null;
                return exitCode;
            }
        }
        finally
        {
            if (job != null) job.Dispose(disarm: false);
        }
    }

    // ------------------------------------------------------------------ config

    private static GuardSettings LoadSettings()
    {
        GuardSettings settings = Defaults();
        string path = Path.Combine(BaseDirectory(), "guard.config.json");
        settings.Source = path;
        if (!File.Exists(path))
        {
            settings.Source = path + " (missing, using built-in defaults)";
            return settings;
        }
        try
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer();
            serializer.MaxJsonLength = 4 * 1024 * 1024;
            Dictionary<string, object> root = serializer.DeserializeObject(File.ReadAllText(path, new UTF8Encoding(false))) as Dictionary<string, object>;
            if (root == null) throw new FormatException("root must be a JSON object");

            if (root.ContainsKey("shimPath")) settings.ShimPath = Convert.ToString(root["shimPath"]);
            if (root.ContainsKey("logPath")) settings.LogPath = Convert.ToString(root["logPath"]);
            if (root.ContainsKey("maxTargets")) settings.MaxTargets = Convert.ToInt32(root["maxTargets"]);
            if (root.ContainsKey("denyWildcard")) settings.DenyWildcard = Convert.ToBoolean(root["denyWildcard"]);

            object[] extra = root.ContainsKey("extraProtectedRoots") ? root["extraProtectedRoots"] as object[] : null;
            if (extra != null)
            {
                settings.ExtraRoots = new List<string>();
                foreach (object item in extra)
                {
                    string text = Expand(Convert.ToString(item));
                    if (!string.IsNullOrEmpty(text)) settings.ExtraRoots.Add(text);
                }
            }

            object[] candidates = root.ContainsKey("pwshCandidates") ? root["pwshCandidates"] as object[] : null;
            if (candidates != null)
            {
                settings.PwshCandidates = new List<string>();
                foreach (object item in candidates)
                {
                    string text = Expand(Convert.ToString(item));
                    if (!string.IsNullOrEmpty(text)) settings.PwshCandidates.Add(text);
                }
            }
        }
        catch (Exception ex)
        {
            settings.Error = ex.Message;
        }
        return settings;
    }

    private static GuardSettings Defaults()
    {
        GuardSettings settings = new GuardSettings();
        settings.ShimPath = "guard.shim.ps1";
        settings.LogPath = Path.Combine("logs", "guard.jsonl");
        settings.PwshCandidates = new List<string>(new string[]
        {
            @"C:\Program Files\PowerShell\7\pwsh.exe",
            @"C:\Program Files\PowerShell\7-preview\pwsh.exe",
            Expand(@"%LOCALAPPDATA%\Microsoft\WindowsApps\Microsoft.PowerShell_8wekyb3d8bbwe\pwsh.exe"),
            Expand(@"%LOCALAPPDATA%\Microsoft\WindowsApps\pwsh.exe"),
        });
        return settings;
    }

    // ------------------------------------------------------------------ lookup

    private static string ResolvePwsh(GuardSettings settings)
    {
        foreach (string candidate in settings.PwshCandidates)
        {
            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate)) return candidate;
        }
        // Never lose the tool because a machine keeps PowerShell somewhere else.
        string onPath = FindOnPath("pwsh.exe");
        if (onPath != null) return onPath;
        return FindOnPath("powershell.exe");
    }

    private static string FindOnPath(string fileName)
    {
        string path = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) return null;
        foreach (string entry in path.Split(';'))
        {
            string dir = entry.Trim().Trim('"');
            if (dir.Length == 0) continue;
            try
            {
                string candidate = Path.Combine(dir, fileName);
                if (File.Exists(candidate)) return candidate;
            }
            catch
            {
                // Malformed PATH entries are not our problem.
            }
        }
        return null;
    }

    internal static string ResolvePath(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        string expanded = Expand(value);
        if (Path.IsPathRooted(expanded)) return expanded;
        return Path.Combine(BaseDirectory(), expanded);
    }

    internal static string Expand(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        return Environment.ExpandEnvironmentVariables(value);
    }

    internal static string BaseDirectory()
    {
        string path = ExecutablePath();
        if (string.IsNullOrEmpty(path)) return Environment.CurrentDirectory;
        string dir = Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(dir) ? Environment.CurrentDirectory : dir;
    }

    internal static string ExecutablePath()
    {
        try { return System.Reflection.Assembly.GetExecutingAssembly().Location; }
        catch { return Process.GetCurrentProcess().MainModule.FileName; }
    }

    /// <summary>Windows CreateProcess argument quoting (CommandLineToArgvW rules).</summary>
    internal static string Quote(string value)
    {
        if (value.Length == 0) return "\"\"";
        StringBuilder sb = new StringBuilder();
        sb.Append('"');
        int backslashes = 0;
        foreach (char ch in value)
        {
            if (ch == '\\') { backslashes++; continue; }
            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
                backslashes = 0;
                continue;
            }
            sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(ch);
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    // -------------------------------------------------------------------- info

    private static int PrintInfo(GuardSettings settings)
    {
        string shim = ResolvePath(settings.ShimPath);
        string log = ResolvePath(settings.LogPath);
        Console.WriteLine("dsh-pwsh-guard " + Version);
        Console.WriteLine("exe            = " + ExecutablePath());
        Console.WriteLine("config         = " + settings.Source + (settings.Error == null ? "" : " (ERROR: " + settings.Error + ")"));
        Console.WriteLine("shim           = " + shim + (File.Exists(shim) ? "  [found]" : "  [MISSING]"));
        Console.WriteLine("log            = " + log);
        Console.WriteLine("maxTargets     = " + settings.MaxTargets);
        Console.WriteLine("denyWildcard   = " + settings.DenyWildcard);
        Console.WriteLine("extraRoots     = " + (settings.ExtraRoots.Count == 0 ? "(none)" : string.Join("; ", settings.ExtraRoots.ToArray())));
        Console.WriteLine("protected roots evaluated inside the session:");
        Console.WriteLine("  %USERPROFILE%, %APPDATA%, %LOCALAPPDATA%, %DSH_HOME%, <session cwd>, drive roots");
        Console.WriteLine("kill with guard = job object (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE)");
        Console.WriteLine("child window    = inherited console (headless conhost, not a visible window)");
        Console.WriteLine("pwshCandidates:");
        foreach (string candidate in settings.PwshCandidates)
        {
            Console.WriteLine("  - " + candidate + (File.Exists(candidate) ? "  [found]" : "  [missing]"));
        }
        return 0;
    }
}

/// <summary>
/// A Windows job object that kills every process inside it when the last handle
/// closes — that is, when this guard process dies, including when DSH kills it
/// on a timeout. Disarm before a normal exit so a command that deliberately
/// detaches a background process keeps it alive.
/// </summary>
internal sealed class JobTree : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JobObjectLimitKillOnJobClose = 0x2000;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObject(IntPtr securityAttributes, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint infoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    private IntPtr handle;

    private JobTree(IntPtr handle)
    {
        this.handle = handle;
    }

    internal static JobTree Create()
    {
        IntPtr raw = CreateJobObject(IntPtr.Zero, null);
        if (raw == IntPtr.Zero) return null;

        ExtendedLimitInformation info = new ExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = JobObjectLimitKillOnJobClose;

        int size = Marshal.SizeOf(typeof(ExtendedLimitInformation));
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            if (!SetInformationJobObject(raw, JobObjectExtendedLimitInformation, buffer, (uint)size))
            {
                CloseHandle(raw);
                return null;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return new JobTree(raw);
    }

    internal bool Attach(Process child)
    {
        if (handle == IntPtr.Zero || child == null) return false;
        try { return AssignProcessToJobObject(handle, child.Handle); }
        catch { return false; }
    }

    public void Dispose()
    {
        Dispose(disarm: false);
    }

    internal void Dispose(bool disarm)
    {
        if (handle == IntPtr.Zero) return;
        if (disarm) SetLimitFlags(0);
        CloseHandle(handle);
        handle = IntPtr.Zero;
    }

    private void SetLimitFlags(uint flags)
    {
        ExtendedLimitInformation info = new ExtendedLimitInformation();
        info.BasicLimitInformation.LimitFlags = flags;
        int size = Marshal.SizeOf(typeof(ExtendedLimitInformation));
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, buffer, false);
            SetInformationJobObject(handle, JobObjectExtendedLimitInformation, buffer, (uint)size);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
