using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Harness.Core.Tools.Shell;

/// <summary>Result of one sandboxed process: exit code (null when killed), bounded output and whether the job ended cleanly.</summary>
public sealed record SandboxResult(int? ExitCode, string Output, bool TimedOut, bool Cancelled, bool TreeStopped, bool OutputTruncated);

/// <summary>
/// Windows AppContainer as the OS boundary for ShellRunner (plan 24, candidate next to restricted token, separate
/// account and the Codex sandbox). The process gets an AppContainer token without capabilities: no network
/// (not even loopback), no access to the user's profile, other drives or the application data, only to objects
/// that grant the container SID or ALL APPLICATION PACKAGES (Windows, Program Files) and to the folders granted
/// for the run. It is created suspended and assigned to a kill-on-close job with process and memory limits
/// before its first instruction runs. Admin rights are not needed. The grant on a work folder is an ACE for
/// this container SID only and is removed after the run. Capabilities are the harness's own named capability
/// SIDs (no Windows capability such as internetClient): they open only what was granted to them, for example
/// read access to the NuGet package cache shared by all containers.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AppContainerSandbox(string containerName, IReadOnlyList<string>? capabilityNames = null)
{
    public const int MaxOutputChars = 200_000;

    public string ContainerName { get; } = containerName;

    /// <summary>SID ("S-1-15-3-...") of a named custom capability; the same name gives the same SID in every container.</summary>
    public static string CapabilitySid(string name)
    {
        if (!DeriveCapabilitySidsFromName(name, out var groups, out var groupCount, out var sids, out var sidCount) || sidCount == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось получить SID capability.");
        try
        {
            if (!ConvertSidToStringSidW(Marshal.ReadIntPtr(sids), out var text))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return Marshal.PtrToStringUni(text)!; }
            finally { LocalFree(text); }
        }
        finally
        {
            for (var i = 0; i < groupCount; i++)
                LocalFree(Marshal.ReadIntPtr(groups, i * IntPtr.Size));
            for (var i = 0; i < sidCount; i++)
                LocalFree(Marshal.ReadIntPtr(sids, i * IntPtr.Size));
            LocalFree(groups);
            LocalFree(sids);
        }
    }

    /// <summary>SID of the container ("S-1-15-2-..."), created on first use.</summary>
    public string Sid()
    {
        var hr = CreateAppContainerProfile(ContainerName, ContainerName, "HierarchyHarness ShellRunner", IntPtr.Zero, 0, out var sid);
        if (hr == unchecked((int)0x800700B7)) // already exists
            hr = DeriveAppContainerSidFromAppContainerName(ContainerName, out sid);
        if (hr != 0)
            throw new Win32Exception(hr, "Не удалось создать профиль AppContainer.");
        try
        {
            if (!ConvertSidToStringSidW(sid, out var text))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try { return Marshal.PtrToStringUni(text)!; }
            finally { LocalFree(text); }
        }
        finally
        {
            FreeSid(sid);
        }
    }

    /// <summary>The container's own writable folder (%LOCALAPPDATA%\Packages\name\AC); used for TEMP and tool caches.</summary>
    public string Folder()
    {
        var hr = GetAppContainerFolderPath(Sid(), out var path);
        if (hr != 0)
            throw new Win32Exception(hr, "Нет папки AppContainer.");
        try { return Marshal.PtrToStringUni(path)!; }
        finally { CoTaskMemFree(path); }
    }

    /// <summary>Grants the container SID access to a folder (inherited by its contents). Returns an undo action.</summary>
    public Action Grant(string folder, FileSystemRights rights)
    {
        var sid = new SecurityIdentifier(Sid());
        var dir = new DirectoryInfo(folder);
        var rule = new FileSystemAccessRule(sid, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow);
        var security = dir.GetAccessControl();
        security.AddAccessRule(rule);
        dir.SetAccessControl(security);
        return () =>
        {
            var current = dir.GetAccessControl();
            current.RemoveAccessRuleAll(new FileSystemAccessRule(sid, rights, AccessControlType.Allow));
            dir.SetAccessControl(current);
        };
    }

    public async Task<SandboxResult> RunAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory,
        IReadOnlyDictionary<string, string> environment, TimeSpan timeout, CancellationToken ct, int maxProcesses = 64, long maxMemoryBytes = 2L << 30)
    {
        var sidText = Sid();
        if (!ConvertStringSidToSidW(sidText, out var sid))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var job = CreateJobObjectW(IntPtr.Zero, null);
        if (job == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        IntPtr attributes = IntPtr.Zero, capabilities = IntPtr.Zero, handleList = IntPtr.Zero, capabilityList = IntPtr.Zero;
        var capabilitySids = new List<IntPtr>();
        SafeFileHandle? readPipe = null;
        IntPtr writePipe = IntPtr.Zero;
        var info = default(ProcessInformation);
        try
        {
            var limits = new JobExtendedLimit();
            limits.Basic.LimitFlags = 0x2000 /* KILL_ON_JOB_CLOSE */ | 0x8 /* ACTIVE_PROCESS */ | 0x200 /* JOB_MEMORY */ | 0x400 /* DIE_ON_UNHANDLED */;
            limits.Basic.ActiveProcessLimit = (uint)maxProcesses;
            limits.JobMemoryLimit = (nuint)maxMemoryBytes;
            if (!SetInformationJobObject(job, 9, ref limits, (uint)Marshal.SizeOf<JobExtendedLimit>()))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = true };
            if (!CreatePipe(out var read, out writePipe, ref security, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            readPipe = new SafeFileHandle(read, true);
            SetHandleInformation(read, 1, 0); // the read end stays in the host only

            // Only the output pipe is inherited (PROC_THREAD_ATTRIBUTE_HANDLE_LIST): no host handle leaks into the sandbox.
            var size = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 2, 0, ref size);
            attributes = Marshal.AllocHGlobal(size);
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            foreach (var name in capabilityNames ?? [])
            {
                if (!ConvertStringSidToSidW(CapabilitySid(name), out var capability))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                capabilitySids.Add(capability);
            }
            var entry = Marshal.SizeOf<SidAndAttributes>();
            if (capabilitySids.Count > 0)
            {
                capabilityList = Marshal.AllocHGlobal(entry * capabilitySids.Count);
                for (var i = 0; i < capabilitySids.Count; i++)
                    Marshal.StructureToPtr(new SidAndAttributes { Sid = capabilitySids[i], Attributes = 0x4 /* SE_GROUP_ENABLED */ },
                        capabilityList + i * entry, false);
            }
            var caps = new SecurityCapabilities { AppContainerSid = sid, Capabilities = capabilityList, CapabilityCount = (uint)capabilitySids.Count };
            capabilities = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
            Marshal.StructureToPtr(caps, capabilities, false);
            if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x00020009, capabilities, (IntPtr)Marshal.SizeOf<SecurityCapabilities>(), IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            handleList = Marshal.AllocHGlobal(IntPtr.Size);
            Marshal.WriteIntPtr(handleList, writePipe);
            if (!UpdateProcThreadAttribute(attributes, 0, (IntPtr)0x00020002, handleList, IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            var startup = new StartupInfoEx { StartupInfo = new StartupInfo
            {
                Cb = Marshal.SizeOf<StartupInfoEx>(), Flags = 0x100 /* USESTDHANDLES */, StdOutput = writePipe, StdError = writePipe,
            }, AttributeList = attributes };
            var commandLine = new StringBuilder(Quote(executable));
            foreach (var arg in arguments)
                commandLine.Append(' ').Append(Quote(arg));
            const uint flags = 0x4 /* CREATE_SUSPENDED */ | 0x80000 /* EXTENDED_STARTUPINFO_PRESENT */ | 0x400 /* UNICODE_ENVIRONMENT */ | 0x08000000 /* NO_WINDOW */;
            if (!CreateProcessW(executable, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, EnvironmentBlock(environment), workingDirectory,
                    ref startup, out info))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось запустить процесс в AppContainer.");
            // Into the job before the first instruction: no window in which a child could start outside it.
            if (!AssignProcessToJobObject(job, info.Process))
            {
                TerminateProcess(info.Process, 1);
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            CloseHandle(writePipe);
            writePipe = IntPtr.Zero;
            ResumeThread(info.Thread);

            var output = new StringBuilder();
            var truncated = false;
            var reader = Task.Run(() =>
            {
                using var stream = new FileStream(readPipe, FileAccess.Read, 4096, false);
                using var text = new StreamReader(stream, Encoding.UTF8);
                var buffer = new char[4096];
                int n;
                while ((n = text.Read(buffer, 0, buffer.Length)) > 0)
                    lock (output)
                    {
                        if (output.Length < MaxOutputChars)
                            output.Append(buffer, 0, Math.Min(n, MaxOutputChars - output.Length));
                        else
                            truncated = true;
                    }
            });
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(timeout);
            var timedOut = false;
            var cancelled = false;
            try
            {
                await Task.Run(() =>
                {
                    while (WaitForSingleObject(info.Process, 100) == 0x102 /* TIMEOUT */)
                        wait.Token.ThrowIfCancellationRequested();
                }, CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                timedOut = !ct.IsCancellationRequested;
                cancelled = ct.IsCancellationRequested;
            }
            TerminateJobObject(job, 1); // children left behind never outlive the run
            var stopped = await Stopped(job);
            await Task.WhenAny(reader, Task.Delay(2000));
            int? code = null;
            if (!timedOut && !cancelled && GetExitCodeProcess(info.Process, out var exit))
                code = (int)exit;
            lock (output)
                return new SandboxResult(code, output.ToString(), timedOut, cancelled, stopped, truncated);
        }
        finally
        {
            if (info.Process != IntPtr.Zero) CloseHandle(info.Process);
            if (info.Thread != IntPtr.Zero) CloseHandle(info.Thread);
            if (writePipe != IntPtr.Zero) CloseHandle(writePipe);
            if (attributes != IntPtr.Zero) { DeleteProcThreadAttributeList(attributes); Marshal.FreeHGlobal(attributes); }
            if (capabilities != IntPtr.Zero) Marshal.FreeHGlobal(capabilities);
            if (handleList != IntPtr.Zero) Marshal.FreeHGlobal(handleList);
            if (capabilityList != IntPtr.Zero) Marshal.FreeHGlobal(capabilityList);
            foreach (var capability in capabilitySids) LocalFree(capability);
            CloseHandle(job);
            LocalFree(sid);
        }
    }

    private static async Task<bool> Stopped(IntPtr job)
    {
        for (var i = 0; i < 100; i++)
        {
            if (QueryInformationJobObject(job, 1, out var accounting, (uint)Marshal.SizeOf<JobAccounting>(), out _) && accounting.ActiveProcesses == 0)
                return true;
            await Task.Delay(50);
        }
        return false;
    }

    /// <summary>Command-line quoting of the Microsoft C runtime rules (as ProcessStartInfo.ArgumentList does it).</summary>
    private static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny([' ', '\t', '"']) < 0)
            return arg;
        var sb = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            sb.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
            backslashes = 0;
        }
        return sb.Append('\\', backslashes * 2).Append('"').ToString();
    }

    private static string EnvironmentBlock(IReadOnlyDictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in environment.OrderBy(e => e.Key, StringComparer.OrdinalIgnoreCase))
            sb.Append(k).Append('=').Append(v).Append('\0');
        return sb.Append('\0').ToString();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityCapabilities
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public uint CapabilityCount;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public int Length;
        public IntPtr Descriptor;
        [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Cb;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags;
        public short ShowWindow, Reserved2;
        public IntPtr Reserved3, StdInput, StdOutput, StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process, Thread;
        public int ProcessId, ThreadId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobBasicLimit
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass, SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobExtendedLimit
    {
        public JobBasicLimit Basic;
        public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes;
        public nuint ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobAccounting
    {
        public long TotalUserTime, TotalKernelTime, ThisPeriodTotalUserTime, ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount, TotalProcesses, ActiveProcesses, TotalTerminatedProcesses;
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(string name, string display, string description, IntPtr capabilities, uint count, out IntPtr sid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string name, out IntPtr sid);

    [DllImport("kernelbase.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeriveCapabilitySidsFromName(string name, out IntPtr groupSids, out int groupCount, out IntPtr capabilitySids, out int capabilityCount);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int GetAppContainerFolderPath(string sid, out IntPtr path);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSidToSidW(string text, out IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr memory);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref JobExtendedLimit info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out JobAccounting info, uint length, out uint returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(IntPtr job, uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SecurityAttributes attributes, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessW(string application, StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, string environment, string currentDirectory,
        ref StartupInfoEx startup, out ProcessInformation info);

    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint code);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
