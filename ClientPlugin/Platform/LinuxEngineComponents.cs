using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using Keen.VRage.Core;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Platform;
using Keen.VRage.Core.Platform.CrashReporting;
using Keen.VRage.Core.Render;
using Keen.VRage.DCS.Annotations;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Localization;
using Keen.VRage.Library.Mathematics;
using Keen.VRage.Library.Utils;
using VrTask = Keen.VRage.Library.Threading.Task;

namespace ClientPlugin.Platform;

[DefaultTag("IPlatformMemory")]
internal sealed class LinuxMemoryEngineComponent : EngineComponent, IPlatformMemory
{
    public bool HasVirtualMemory => true;
    public ulong TotalPhysicalMemory =>
        (ulong)Math.Max(0, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
    public long ProcessMemory => Environment.WorkingSet;
    public bool IsAllocationProfilingReady => true;
    public IPlatformMemory.AvailableMemoryState MemoryState =>
        IPlatformMemory.AvailableMemoryState.Normal;

    public ulong GetThreadAllocationStamp() => (ulong)GC.GetAllocatedBytesForCurrentThread();

    public ulong GetGlobalAllocationsStamp() => (ulong)GC.GetTotalAllocatedBytes(precise: false);

    private static readonly string[] MemoryStatusKeys =
    {
        "MemTotal:",
        "MemAvailable:",
        "SwapFree:",
        "CommitLimit:",
        "Committed_AS:",
    };

    /// <summary>Memory figures from /proc/meminfo for the game's allocation-failure log (SE2 4.1.1.90+).</summary>
    public string GetMemoryStatus()
    {
        try
        {
            var parts = new List<string>();
            foreach (string line in File.ReadLines("/proc/meminfo"))
            foreach (string key in MemoryStatusKeys)
                if (line.StartsWith(key, StringComparison.Ordinal))
                    parts.Add($"{key.TrimEnd(':')} {ReadMeminfoBytes(line) / (1024 * 1024)} MiB");
            return parts.Count > 0 ? string.Join(", ", parts) : "Memory status unavailable.";
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            return "Memory status unavailable.";
        }
    }

    /// <summary>
    /// Estimate Linux memory headroom. The commit ledger is a hard constraint in strict
    /// overcommit mode only. MemAvailable accounts for reclaimable RAM without counting
    /// compressed swap as additional physical memory.
    /// </summary>
    public bool TryGetCommitInfo(out long availableCommitBytes, out long commitLimitBytes)
    {
        availableCommitBytes = 0;
        commitLimitBytes = 0;
        long memTotal = 0, memAvailable = -1, committedBytes = -1;
        try
        {
            bool strict = File.ReadAllText("/proc/sys/vm/overcommit_memory").Trim() == "2";
            foreach (string line in File.ReadLines("/proc/meminfo"))
            {
                if (line.StartsWith("MemTotal:", StringComparison.Ordinal))
                    memTotal = ReadMeminfoBytes(line);
                else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    memAvailable = ReadMeminfoBytes(line);
                else if (line.StartsWith("CommitLimit:", StringComparison.Ordinal))
                    commitLimitBytes = ReadMeminfoBytes(line);
                else if (line.StartsWith("Committed_AS:", StringComparison.Ordinal))
                    committedBytes = ReadMeminfoBytes(line);
            }

            if (strict)
            {
                if (commitLimitBytes <= 0 || committedBytes < 0) return false;
                availableCommitBytes = Math.Max(0, commitLimitBytes - committedBytes);
            }
            else
            {
                if (memTotal <= 0 || memAvailable < 0) return false;
                commitLimitBytes = memTotal;
                availableCommitBytes = memAvailable;
            }
            ApplyCgroupLimit(ref availableCommitBytes, ref commitLimitBytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ApplyCgroupLimit(ref long available, ref long limit)
    {
        const string root = "/sys/fs/cgroup";
        var entry = File.ReadLines("/proc/self/cgroup")
            .FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
        if (entry == null) return;

        string directory = Path.GetFullPath(Path.Combine(root, entry[4..]));
        while (directory == root || directory.StartsWith(root + "/", StringComparison.Ordinal))
        {
            try
            {
                if (long.TryParse(File.ReadAllText(Path.Combine(directory, "memory.max")).Trim(), out long max))
                {
                    long current = long.Parse(File.ReadAllText(Path.Combine(directory, "memory.current")).Trim(),
                        CultureInfo.InvariantCulture);
                    available = Math.Min(available, Math.Max(0, max - current));
                    limit = Math.Min(limit, max);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException)
            {
                // Controllers can be absent or inaccessible at individual levels.
            }
            if (directory == root) break;
            directory = Path.GetDirectoryName(directory)!;
        }
    }

    private static long ReadMeminfoBytes(string line)
    {
        ReadOnlySpan<char> value = line.AsSpan(line.IndexOf(':') + 1).Trim();
        int unit = value.IndexOf(' ');
        if (unit > 0)
            value = value[..unit];
        return long.TryParse(value, out long kilobytes) ? kilobytes * 1024L : 0L;
    }
}

[DefaultTag("IPlatformRender")]
internal sealed class LinuxRenderEngineComponent : EngineComponent, IPlatformRender
{
    public event Action? OnResuming
    {
        add { }
        remove { }
    }
    public event Action? OnSuspending
    {
        add { }
        remove { }
    }

    public void SuspendRenderContext() { }

    public void ResumeRenderContext() { }

    public Rational GetMonitorDefaultRefreshRate(nint hMonitor) => Rational.Zero;

    /// <summary>
    /// The game only records the work area in the adapter info. An empty box is what Windows
    /// returns when the monitor lookup fails.
    /// </summary>
    public BoundingBox2I GetMonitorWorkArea(nint hMonitor) => default;

    /// <summary>
    /// The window manager draws the SDL window's decorations outside the client area.
    /// </summary>
    public Vector2I GetWindowedFrameSize() => Vector2I.Zero;

    public bool IsDeveloperModeEnabled() => false;

    /// <summary>
    /// TDR is a Windows driver registry setting. Unknown makes the game use its default wait.
    /// </summary>
    public uint? TDRDelay() => null;
}

[DefaultTag("IPlatformSystem")]
internal sealed class LinuxSystemEngineComponent : EngineComponent, IPlatformSystem
{
    private static readonly IPlatformDiagnostics PlatformDiagnostics = new LinuxDiagnostics();

    public IPlatformSystem.SimulationQualityEnum SimulationQuality =>
        IPlatformSystem.SimulationQualityEnum.Normal;
    public bool IsSingleInstance => true;
    public bool IsDeprecatedOS => false;
    public string ThreeLetterISORegionName =>
        GetRegion(static region => region.ThreeLetterISORegionName);
    public string TwoLetterISORegionName =>
        GetRegion(static region => region.TwoLetterISORegionName);
    public string RegionLatitude => string.Empty;
    public string RegionLongitude => string.Empty;
    public IPlatformDiagnostics Diagnostics => PlatformDiagnostics;
    public float CPULoad => 0;
    public event Action<string>? OnSystemProtocolActivated
    {
        add { }
        remove { }
    }

    public void LogEnvironmentInformation()
    {
        Log?.WriteLine($"OS: {RuntimeInformation.OSDescription}");
        Log?.WriteLine($"Architecture: {RuntimeInformation.ProcessArchitecture}");
        Log?.WriteLine($"Processors: {Environment.ProcessorCount}");
    }

    public string GetInfoCPU() => GetInfoCPU(out _, out _);

    public string GetInfoCPU(out uint physicalCores, out uint logicalCores)
    {
        physicalCores = logicalCores = (uint)Math.Max(1, Environment.ProcessorCount);
        return RuntimeInformation.ProcessArchitecture.ToString();
    }

    public uint? GetMaxClockSpeedCpuMHz() => null;

    public bool? IsHardwareAcceleratedGpuSchedulingEnabled() => null;

    public Keen.VRage.Library.Filesystem.DriveType? GetProcessDriveType() =>
        Keen.VRage.Library.Filesystem.DriveType.Unspecified;

    public void OnSessionStarted(IPlatformSystem.SessionType sessionType) { }

    public void OnSessionUnloaded() { }

    public void ResetColdStartRegister() { }

    public bool OpenUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            if (uri.Scheme != Uri.UriSchemeHttps)
                return false;

            using var process = Process.Start(CreateStartInfo(uri));
            return process != null;
        }
        catch (Win32Exception ex)
        {
            Log?.WriteLine(
                $"Cannot start the default browser. Check that a desktop URL launcher and browser are installed: {ex}"
            );
            return false;
        }
        catch (Exception ex)
        {
            Log?.WriteLine($"Cannot open browser URL: {ex}");
            return false;
        }
    }

    internal static ProcessStartInfo CreateStartInfo(Uri uri)
    {
        var startInfo = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
        startInfo.ArgumentList.Add(uri.ToString());
        // Steam's runtime can crash external browsers. Change only the child's environment.
        startInfo.Environment["LD_PRELOAD"] = string.Empty;
        if (startInfo.Environment.TryGetValue("SYSTEM_LD_LIBRARY_PATH", out var systemLibraryPath))
            startInfo.Environment["LD_LIBRARY_PATH"] = systemLibraryPath;
        if (startInfo.Environment.TryGetValue("SYSTEM_PATH", out var systemPath))
            startInfo.Environment["PATH"] = systemPath;
        return startInfo;
    }

    public DateTime GetNetworkTimeUTC() => DateTime.UtcNow;

    public TimeSpan GetJitCompilationTime() => JitInfo.GetCompilationTime(currentThread: true);

    public void LogToExternalDebugger(string message) => Debug.WriteLine(message);

    /// <summary>
    /// The Windows implementation reads a per-thread hardware cache-miss counter. Linux exposes
    /// the same data only through <c>perf_event_open</c>, which needs elevated permissions, so
    /// the counter is reported as unavailable.
    /// </summary>
    public ulong GetThreadCacheMisses() => 0uL;

    private static string GetRegion(Func<RegionInfo, string> selector)
    {
        try
        {
            return selector(RegionInfo.CurrentRegion);
        }
        catch (CultureNotFoundException)
        {
            return string.Empty;
        }
    }

    private sealed class LinuxDiagnostics : IPlatformDiagnostics
    {
        public void ThrowExceptionInMessageLoop() { }

        public void CreateAccessViolation() { }
    }
}

[DefaultTag("IPlatformWindows")]
internal sealed class LinuxWindowsEngineComponent : EngineComponent, IPlatformWindows
{
    private bool _hidden;
    private bool _delayShowing;
    private bool _applicationReady;
    private bool _shutdownHandled;
    private readonly object _titleLock = new();
    private string? _windowTitle;

    public nint WindowHandle { get; set; }
    public IPlatformWindow Window { get; private set; } = null!;
    public TimeSpan DoubleClickTime => TimeSpan.FromMilliseconds(500);
    public Vector2I DoubleClickSize => new(4, 4);
    public bool IsWindowHung => false;
    public Vector2I? GetWindowSize() => Window?.ClientSize;
    public bool RequestWindowResize(Vector2I size)
    {
        if (Window is not SdlPlatformWindow sdl || size.X <= 0 || size.Y <= 0) return false;
        sdl.RequestResize(size);
        return true;
    }

    [Init]
    private void Init(PlatformObjectBuilder objectBuilder)
    {
        base.Init();
        _hidden = objectBuilder.HiddenWindow;
    }

    public Keen.VRage.Library.Threading.Task<string> GetClipboardTextAsync() =>
        System.Threading.Tasks.Task.Run(SdlThread.GetClipboardText);

    public VrTask SetClipboardTextAsync(string text) =>
        System.Threading.Tasks.Task.Run(() => SdlThread.SetClipboardText(text ?? string.Empty));

    public MessageBoxResult MessageBox(string text, string caption, MessageBoxOptions options) =>
        Singleton<VRageCore>.Instance.PlatformCore.CrashReporter.MessageBox(text, caption, options);

    public MessageBoxResult MessageBoxLocalized(
        LocKey text,
        LocKey caption,
        MessageBoxOptions options,
        Dictionary<string, object>? formatArguments = null
    ) =>
        Singleton<VRageCore>.Instance.PlatformCore.CrashReporter.MessageBoxLocalized(
            text,
            caption,
            options,
            formatArguments
        );

    public void SetRenderWindow(IPlatformWindow window)
    {
        lock (_titleLock)
        {
            Window = window;
            if (_windowTitle != null)
                (window as SdlPlatformWindow)?.SetTitle(_windowTitle);
        }
        WindowHandle = window.WindowHandle;
        if (window is SdlPlatformWindow sdlWindow)
            sdlWindow.SetShowAllowed(!_hidden && (!_delayShowing || _applicationReady));
        if (_hidden || (_delayShowing && !_applicationReady))
            window.Hide();
    }

    public void SetWindowTitle(string title)
    {
        lock (_titleLock)
        {
            _windowTitle = title;
            (Window as SdlPlatformWindow)?.SetTitle(title);
        }
    }

    public void DelayWindowShowingUntilApplicationIsReady()
    {
        _delayShowing = true;
        if (Window != null && !_applicationReady)
            Window.Hide();
    }

    public void OnApplicationReady()
    {
        _applicationReady = true;
        SdlPlatformWindow? sdlWindow = Window as SdlPlatformWindow;
        LinuxSplashScreen.Close();
        if (_hidden || Window == null)
            return;

        VRageCore core = Singleton<VRageCore>.Instance;
        core.NotifyApplicationReady();
        sdlWindow?.SetShowAllowed(true);
        Window.ShowAndFocus();
        core.NotifyApplicationShown();
    }

    /// <summary>
    /// Releases the cursor and hides the window before the game saves and tears down, like Windows.
    /// </summary>
    public void OnApplicationShutdownStarted()
    {
        if (_shutdownHandled || Window == null)
            return;
        _shutdownHandled = true;
        Window.ShowCursor = true;
        Window.CaptureCursor = false;
        Window.Hide();
    }
}
