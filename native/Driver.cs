
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

// ---------------------------------------------------------------------------
// Platform driver contract. Windows is the only implementation today; the
// interface exists so macOS (AX + CGEvent) and Linux (AT-SPI) drivers can be
// added without touching the DSH plugin layer or the stdio protocol.
// ---------------------------------------------------------------------------
public interface IPlatformDriver : IDisposable
{
    string PlatformName { get; }
    Dictionary<string, object> Ping(Dictionary<string, object> p);
    Dictionary<string, object> Hello(Dictionary<string, object> p);
    Dictionary<string, object> RestoreCursor(Dictionary<string, object> p);
    Dictionary<string, object> GetSystemStatus(Dictionary<string, object> p);
    Dictionary<string, object> GetAppIcons(Dictionary<string, object> p);
    Dictionary<string, object> RevokeApp(Dictionary<string, object> p);
    Dictionary<string, object> MouseMove(Dictionary<string, object> p);
    Dictionary<string, object> ShowWindowWithoutActivation(Dictionary<string, object> p);
    void Maintenance();
    Dictionary<string, object> Close(Dictionary<string, object> p);
    Dictionary<string, object> ListWindows(Dictionary<string, object> p);
    Dictionary<string, object> ListApps(Dictionary<string, object> p);
    Dictionary<string, object> GetWindow(Dictionary<string, object> p);
    Dictionary<string, object> LaunchApp(Dictionary<string, object> p);
    Dictionary<string, object> GetWindowState(Dictionary<string, object> p);
    Dictionary<string, object> Click(Dictionary<string, object> p);
    Dictionary<string, object> PressKey(Dictionary<string, object> p);
    Dictionary<string, object> TypeText(Dictionary<string, object> p);
    Dictionary<string, object> Scroll(Dictionary<string, object> p);
    Dictionary<string, object> Drag(Dictionary<string, object> p);
    Dictionary<string, object> SetValue(Dictionary<string, object> p);
    Dictionary<string, object> PerformSecondaryAction(Dictionary<string, object> p);
    Dictionary<string, object> ActivateWindow(Dictionary<string, object> p);
    Dictionary<string, object> OverlayShow(Dictionary<string, object> p);
    Dictionary<string, object> OverlayHide(Dictionary<string, object> p);
    Dictionary<string, object> Configure(Dictionary<string, object> p);
    Dictionary<string, object> ApproveApp(Dictionary<string, object> p);
    Dictionary<string, object> EndTurn(Dictionary<string, object> p);
    Dictionary<string, object> InvalidateState(Dictionary<string, object> p);
    Dictionary<string, object> StartAudioRecording(Dictionary<string, object> p);
    Dictionary<string, object> StopAudioRecording(Dictionary<string, object> p);
    Dictionary<string, object> HitTest(Dictionary<string, object> p);
    Dictionary<string, object> FocusedElement(Dictionary<string, object> p);
    Dictionary<string, object> FindElement(Dictionary<string, object> p);
    Dictionary<string, object> ListActions(Dictionary<string, object> p);
    Dictionary<string, object> PerformAction(Dictionary<string, object> p);
    Dictionary<string, object> InvokeElement(Dictionary<string, object> p);
}

/// Per-request time budget. Codex sends x-oai-cua-request-budget-ms with every call
/// and the helper honours it; here the budget bounds capture waits and is reported
/// back when a request overruns so the client and the helper agree on the deadline.
public static class Budget
{
    static long _deadlineTicks;
    static string _cancelFile;

    public static void Begin(long ms, string cancelFile)
    {
        _deadlineTicks = ms > 0 ? DateTime.UtcNow.Ticks + ms * TimeSpan.TicksPerMillisecond : 0;
        _cancelFile = cancelFile;
    }

    public static void Check()
    {
        if (_cancelFile != null && File.Exists(_cancelFile))
        {
            string reason = "cancelled";
            try { reason = File.ReadAllText(_cancelFile).Trim(); } catch { }
            if (reason != "turn_ended" && reason != "timeout") reason = "cancelled";
            throw new ToolError(reason, "the native request was stopped; take a fresh observation before continuing");
        }
        if (Expired()) throw new ToolError("timeout", "the native request exceeded its time budget");
    }

    public static long RemainingMs()
    {
        if (_deadlineTicks == 0) return long.MaxValue / 4;
        return (_deadlineTicks - DateTime.UtcNow.Ticks) / TimeSpan.TicksPerMillisecond;
    }

    public static bool Expired()
    {
        return _deadlineTicks != 0 && RemainingMs() <= 0;
    }
}

public class ToolError : Exception
{
    public readonly string Code;
    public ToolError(string code, string message) : base(message) { Code = code; }
}

// ---------------------------------------------------------------------------
// Windows driver: Win32 + UI Automation + PrintWindow.
// ---------------------------------------------------------------------------
public class WindowsDriver : IPlatformDriver
{
    public string PlatformName { get { return "windows"; } }

    // ---- win32 ----
    delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, IntPtr pid);
    [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr hWnd);
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, IntPtr pv, uint winIni);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")] static extern bool SystemParametersInfoRef(uint action, uint param, ref uint pv, uint winIni);
    [DllImport("user32.dll")] static extern bool SwitchToThisWindow(IntPtr hWnd, bool fAltTab);
    [DllImport("user32.dll")] static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT r, int size);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hWnd, int index);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] static extern int GetApplicationUserModelId(IntPtr process, ref uint size, StringBuilder id);
    [DllImport("advapi32.dll")] static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] static extern bool GetTokenInformation(IntPtr token, int type, out int value, int size, out int returned);
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformationW(IntPtr handle, int index, StringBuilder value, uint size, out uint needed);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(POINT point);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPhysicalPoint(POINT point);
    [DllImport("user32.dll")] static extern bool SetPhysicalCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern bool GetPhysicalCursorPos(out POINT point);
    [DllImport("user32.dll")] static extern IntPtr GetAncestor(IntPtr handle, uint flags);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetWindowDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint op);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] static extern int DwmGetWindowAttributeInt(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")] static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("user32.dll")] static extern IntPtr GetLastActivePopup(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "VkKeyScanExW")] static extern short VkKeyScanEx(char ch, IntPtr layout);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint thread);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, out IPropertyStore store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PROPVARIANT value);

    [StructLayout(LayoutKind.Sequential)] struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize; public uint flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)] struct PROPERTYKEY { public Guid fmtid; public uint pid; }

    // PROPVARIANT: vt plus three reserved words, then a pointer-sized union (24 bytes on x64, 16 on x86).
    [StructLayout(LayoutKind.Sequential)]
    struct PROPVARIANT { public ushort vt; public ushort r1, r2, r3; public IntPtr p1; public IntPtr p2; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT { public uint type; public INPUTUNION u; }

    const int INPUT_MOUSE = 0;
    const int INPUT_KEYBOARD = 1;
    const uint KEYEVENTF_KEYUP = 0x0002;
    const uint KEYEVENTF_UNICODE = 0x0004;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    const uint MOUSEEVENTF_WHEEL = 0x0800;
    const uint MOUSEEVENTF_HWHEEL = 0x1000;
    const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;

    // ---- state ----
    readonly object _sync = new object();
    sealed class Snapshot
    {
        public long WindowId;
        public DateTime At;
        public Dictionary<long, AutomationElement> Elements = new Dictionary<long, AutomationElement>();
        public Dictionary<long, ElementFacts> Facts = new Dictionary<long, ElementFacts>();
        public Dictionary<string, long> IndexByRuntime = new Dictionary<string, long>();
        public Dictionary<long, string> FallbackLabels = new Dictionary<long, string>();
        public List<object> Summary = new List<object>();
        public HashSet<string> RuntimeIds = new HashSet<string>();
        public bool IncludeMenus, Details, HasUnreadableElements, Truncated;
        public int MaxDepth;
    }

    sealed class Geometry
    {
        public RECT Frame, Client;
        public uint Dpi, Pid;
        public DateTime At;
    }

    readonly Dictionary<long, Snapshot> _snapshots = new Dictionary<long, Snapshot>();
    readonly Dictionary<long, Geometry> _geometry = new Dictionary<long, Geometry>();
    int _snapshotTtlMs = 120000;
    int _maxClickHoldMs = 5000;

    /// A screenshot region the model was handed, so a later coordinate action can
    /// be interpreted in that exact screenshot space (Codex: screenshotId).
    sealed class ShotRegion
    {
        public long WindowId;
        public IntPtr Surface;
        public Geometry Geometry;
        public int OriginX;
        public int OriginY;
        public int Width;
        public int Height;
        /// Physical pixels per screenshot pixel. 1.0 for DPI-aware targets; >1 when
        /// the target is DPI-virtualized and PrintWindow returns an unscaled render.
        public double ScaleX = 1.0;
        public double ScaleY = 1.0;
        public DateTime At;
    }

    // In-use indicator ("DSH 正在使用您的电脑" + whale-girl). Codex draws an animated
    // border and a virtual cursor; this is the DSH equivalent, and Esc is the kill
    // switch: the overlay drops a cancel file that every input path checks first.
    Process _overlay;
    System.Threading.Timer _cursorWatchdog;
    DateTime _overlayUntil = DateTime.MinValue;
    string _overlayCancelFile;
    string _overlayText = "DSH 正在使用您的电脑";
    string _overlayHint = "Esc 取消";
    string _overlayAccent = "#3f7fd8";
    string _cursorFile;      // the overlay polls this to draw the virtual cursor
    /// Turn token that the user interrupted with Esc. Codex persists the same
    /// fact as a marker file per conversation+turn; here the token travels with
    /// every input call, so the block ends exactly when the turn does.
    string _interruptedTurn = null;
    /// Apps the plugin approved through the DSH approval seam. Codex passes the same
    /// fact per request as x-oai-cua-approved-app; here the helper is the enforcer.
    readonly HashSet<string> _approvedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    bool _requireAppApproval = false;
    Process _audioProcess;
    string _audioPath;
    string _audioStopFile;

    readonly Dictionary<string, ShotRegion> _shots = new Dictionary<string, ShotRegion>();
    int _shotTtlMs = 120000;
    int _shotSeq = 0;
    readonly string _shotGeneration = Guid.NewGuid().ToString("N");

    const uint GW_OWNER = 4;
    const int GWL_STYLE = -16;
    const int WS_POPUP = unchecked((int)0x80000000);

    public WindowsDriver()
    {
        Maintenance(); // startup repair: a previous session may have died with cursors hidden
        try { SetProcessDPIAware(); } catch { }
        try { SetThreadDpiAwarenessContext(new IntPtr(-4)); } catch { }
    }

    public void Dispose()
    {
        if (_cursorWatchdog != null) { _cursorWatchdog.Dispose(); _cursorWatchdog = null; }
        if (_overlay != null) StopOverlay();
        if (_cursorFile != null) { try { File.Delete(_cursorFile); } catch { } }
        if (_audioProcess != null)
        {
            try { if (!_audioProcess.HasExited) _audioProcess.Kill(); } catch { }
            _audioProcess.Dispose();
            try { if (_audioStopFile != null) File.Delete(_audioStopFile); } catch { }
            try { if (_audioPath != null) File.Delete(_audioPath); } catch { }
        }
    }

    // ---- approval plumbing ----
    public Dictionary<string, object> Configure(Dictionary<string, object> p)
    {
        _requireAppApproval = Json.GetBool(p, "requireAppApproval", _requireAppApproval);
        _maxClickHoldMs = (int)Math.Max(0, Math.Min(5000, Json.GetLong(p, "maxClickHoldMs", _maxClickHoldMs)));
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["requireAppApproval"] = _requireAppApproval;
        return r;
    }

    public Dictionary<string, object> ApproveApp(Dictionary<string, object> p)
    {
        string app = Json.GetString(p, "app");
        if (string.IsNullOrEmpty(app)) throw new ToolError("bad_request", "approve_app requires 'app'");
        lock (_sync) { _approvedApps.Add(app); }
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["approved"] = app;
        r["count"] = (long)_approvedApps.Count;
        return r;
    }

    public Dictionary<string, object> RevokeApp(Dictionary<string, object> p)
    {
        string id = Json.GetString(p, "app");
        if (string.IsNullOrEmpty(id)) throw new ToolError("bad_request", "revoke_app requires an app id");
        lock (_sync) { _approvedApps.Remove(id); }
        InvalidateState(p);
        return new Dictionary<string, object> { { "revoked", true } };
    }

    /// Turn boundary: drop per-turn state (element snapshots, screenshot regions, the
    /// Esc block, the indicator) but keep session-scoped app approvals.
    public Dictionary<string, object> EndTurn(Dictionary<string, object> p)
    {
        string ending = Json.GetString(p, "endingTurn") ?? Json.GetString(p, "turnToken");
        if (ending != null) ClearInterrupt(ending);
        lock (_sync) { _snapshots.Clear(); _shots.Clear(); _geometry.Clear(); }
        _interruptedTurn = null;
        StopOverlay();
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["ended"] = true;
        r["approvedApps"] = (long)_approvedApps.Count;
        return r;
    }

    public Dictionary<string, object> InvalidateState(Dictionary<string, object> p)
    {
        lock (_sync) { _snapshots.Clear(); _shots.Clear(); _geometry.Clear(); }
        StopOverlay();
        return new Dictionary<string, object> { { "invalidated", true } };
    }

    void AssertAppApproved(IntPtr h)
    {
        if (!_requireAppApproval) return;
        string id = AppIdOfWindow(h);
        if (id == null) throw new ToolError("app_identity_unavailable", "the helper could not identify the window owner");
        lock (_sync) { if (_approvedApps.Contains(id)) return; }
        throw new ToolError("app_not_approved", "the Computer Use policy has not approved '" + id + "' yet. Approve the app through the DSH approval prompt before acting on its windows.");
    }

    // ---- audio recording (WASAPI loopback) ----
    public Dictionary<string, object> StartAudioRecording(Dictionary<string, object> p)
    {
        bool envEnabled = Environment.GetEnvironmentVariable("DSH_CU_AUDIO") == "1";
        bool force = Json.GetBool(p, "force", false);
        // Codex treats computer audio as its own app ("computer-audio") and asks for a
        // separate approval before recording; the plugin passes that here.
        bool audioApproved = Json.GetString(p, "approvedApp") == "computer-audio";
        if (!envEnabled && !force && !audioApproved)
            throw new ToolError("audio_not_enabled", "computer audio recording is not enabled. Approve it (app \"computer-audio\") or set DSH_CU_AUDIO=1.");
        if (_audioProcess != null && !_audioProcess.HasExited)
            throw new ToolError("audio_running", "an audio recording is already running; stop it first");

        string exe = ComponentPath("audio", "dsh-cu-audio.exe");
        if (!File.Exists(exe)) throw new ToolError("audio_missing", "audio recorder not found at " + exe);

        long maxMs = Json.GetLong(p, "maxDurationMs", 60000);
        if (maxMs < 500) maxMs = 500;
        if (maxMs > 300000) maxMs = 300000;   // Codex caps a single recording at 5 minutes
        _audioPath = Path.Combine(Path.GetTempPath(), "dsh-cu-audio-" + Guid.NewGuid().ToString("N") + ".wav");
        _audioStopFile = Path.Combine(Path.GetTempPath(), "dsh-cu-audio-stop-" + Guid.NewGuid().ToString("N") + ".flag");
        try { if (File.Exists(_audioStopFile)) File.Delete(_audioStopFile); } catch { }

        ProcessStartInfo psi = new ProcessStartInfo(exe, "--out \"" + _audioPath + "\" --max-ms " + maxMs + " --stop-file \"" + _audioStopFile + "\"");
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        _audioProcess = Process.Start(psi);
        System.Threading.Thread.Sleep(400);
        if (_audioProcess.HasExited)
            throw new ToolError("audio_not_started", "computer audio recording did not start in time (the recorder exited immediately)");

        Dictionary<string, object> r = new Dictionary<string, object>();
        r["started"] = true;
        r["filepath"] = _audioPath;
        r["maxDurationMs"] = maxMs;
        return r;
    }

    public Dictionary<string, object> StopAudioRecording(Dictionary<string, object> p)
    {
        if (_audioProcess == null) throw new ToolError("audio_not_started", "no audio recording is running");
        try { if (_audioStopFile != null) File.WriteAllText(_audioStopFile, "stop"); } catch { }
        try { _audioProcess.WaitForExit(8000); } catch { }
        try { if (_audioProcess != null && !_audioProcess.HasExited) _audioProcess.Kill(); } catch { }

        string path = _audioPath;
        _audioProcess = null;
        _audioStopFile = null;
        _audioPath = null;

        byte[] audio = new byte[0];
        try { if (path != null && File.Exists(path)) audio = File.ReadAllBytes(path); } catch { }

        Dictionary<string, object> r = new Dictionary<string, object>();
        r["filepath"] = path;
        // Codex returns the raw WAV bytes plus a data URL; base64 is the JSON-safe form.
        r["bytes"] = Convert.ToBase64String(audio);
        r["byteLength"] = (long)audio.Length;
        r["data_url"] = audio.Length > 44 ? "data:audio/wav;base64," + Convert.ToBase64String(audio) : "";
        r["ok"] = audio.Length > 44;
        if (audio.Length <= 44) throw new ToolError("audio_not_recorded", "computer audio recording produced no samples");
        return r;
    }

    // ---- in-use indicator ----
    static string ComponentPath(string name, string file)
    {
        string directory = Path.GetDirectoryName(typeof(WindowsDriver).Assembly.Location) ?? ".";
        string adjacent = Path.Combine(directory, name, file);
        string configured = Environment.GetEnvironmentVariable("DSH_CU_COMPONENT_DIR");
        return File.Exists(adjacent) || string.IsNullOrEmpty(configured) ? adjacent : Path.Combine(configured, name, file);
    }

    static string OverlayExePath()
    {
        string dir = Path.GetDirectoryName(typeof(WindowsDriver).Assembly.Location);
        return Path.Combine(dir ?? ".", "dsh-cu-overlay.exe");
    }

    public Dictionary<string, object> OverlayShow(Dictionary<string, object> p)
    {
        string text = Json.GetString(p, "text");
        if (!string.IsNullOrEmpty(text)) _overlayText = text;
        string hint = Json.GetString(p, "hint");
        if (!string.IsNullOrEmpty(hint)) _overlayHint = hint;
        string accent = Json.GetString(p, "accent");
        if (!string.IsNullOrEmpty(accent)) _overlayAccent = accent;
        EnsureOverlay(Json.GetLong(p, "ttlMs", 20000));
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["visible"] = true;
        r["cancelFile"] = _overlayCancelFile;
        return r;
    }

    public Dictionary<string, object> OverlayHide(Dictionary<string, object> p)
    {
        StopOverlay();
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["visible"] = false;
        return r;
    }

    void EnsureOverlay(long ttlMs)
    {
        string exe = OverlayExePath();
        if (!File.Exists(exe)) return;
        string mode = Environment.GetEnvironmentVariable("DSH_CU_INDICATOR");
        if (mode != null && mode.Equals("off", StringComparison.OrdinalIgnoreCase)) { StopOverlay(); return; }
        string ttlEnv = Environment.GetEnvironmentVariable("DSH_CU_INDICATOR_TTL_MS");
        long parsed;
        if (ttlEnv != null && long.TryParse(ttlEnv, out parsed) && parsed >= 1000) ttlMs = parsed;
        if (_overlay != null && !_overlay.HasExited && DateTime.UtcNow < _overlayUntil)
        {
            _overlayUntil = DateTime.UtcNow.AddMilliseconds(ttlMs);
            return;
        }
        StopOverlay();
        _overlayCancelFile = Path.Combine(Path.GetTempPath(), "dsh-cu-cancel-" + Guid.NewGuid().ToString("N") + ".flag");
        if (_cursorFile == null) _cursorFile = Path.Combine(Path.GetTempPath(), "dsh-cu-cursor-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".flag");
        try { if (File.Exists(_overlayCancelFile)) File.Delete(_overlayCancelFile); } catch { }
        StringBuilder args = new StringBuilder();
        args.Append("--ttl-ms ").Append(ttlMs);
        args.Append(" --cancel-file \"").Append(_overlayCancelFile).Append('"');
        args.Append(" --text \"").Append(_overlayText).Append('"');
        args.Append(" --hint \"").Append(_overlayHint).Append('"');
        args.Append(" --owner-pid ").Append(Process.GetCurrentProcess().Id);
        args.Append(" --accent \"").Append(_overlayAccent).Append('"');
        if (_cursorFile != null) args.Append(" --cursor-file \"").Append(_cursorFile).Append('"');
        // Suppression is the default (the virtual cursor stands in for the real one);
        // DSH_CU_KEEP_CURSOR=1 keeps the real pointer visible instead.
        if (Environment.GetEnvironmentVariable("DSH_CU_KEEP_CURSOR") == "1") args.Append(" --no-suppress-cursor");
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args.ToString());
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            _overlay = Process.Start(psi);
            _overlayUntil = DateTime.UtcNow.AddMilliseconds(ttlMs);
            // Codex runs a dedicated system-cursor-manager process that restores the
            // pointer the moment its parent dies. This timer gives the same guarantee
            // without a second exe: if the overlay vanishes with cursors hidden, the
            // pointer comes back within half a second, with no request needed.
            if (_cursorWatchdog == null)
                _cursorWatchdog = new System.Threading.Timer(delegate { try { Maintenance(); } catch { } }, null, 500, 500);
        }
        catch { _overlay = null; }
    }

    void StopOverlay()
    {
        if (_overlay == null) return;
        try { if (!_overlay.HasExited) { _overlay.Kill(); _overlay.WaitForExit(250); } } catch { }
        _overlay.Dispose();
        // Kill() skips the overlay's exit handlers, which is where it would restore the
        // system cursors. Restore them from here so a terminated overlay can never leave
        // the user without a pointer.
        RestoreCursors();
        try { File.Delete(OverlayCursorFlagPath()); } catch { }
        try { if (_overlayCancelFile != null && File.Exists(_overlayCancelFile)) File.Delete(_overlayCancelFile); } catch { }
        _overlay = null;
        _overlayUntil = DateTime.MinValue;
    }

    /// Esc on the overlay drops a cancel file; honour it before any other input.
    const string EscMessage = "Computer Use was stopped by the user with the physical Escape key. Stop your work, do not call further Computer Use tools in this turn, and send a final message noting that the user stopped Computer Use.";

    void CheckCancel(Dictionary<string, object> p)
    {
        Budget.Check();
        string token = p == null ? null : Json.GetString(p, "turnToken");
        if (token != null && (token == _interruptedTurn || InterruptMarkerExists(token)))
            throw new ToolError("turn_stopped", EscMessage);
        bool overlayExited = _overlay != null && _overlay.HasExited && _overlay.ExitCode == 130;
        bool cancelFile = _overlayCancelFile != null && File.Exists(_overlayCancelFile);
        if (!overlayExited && !cancelFile) return;
        if (cancelFile) { try { File.Delete(_overlayCancelFile); } catch { } }
        _interruptedTurn = token;
        PersistInterrupt(token);
        StopOverlay();
        Program.RequestedExitCode = 130;   // Codex exits 130 when the user hits Esc
        throw new ToolError("cancelled_by_user", EscMessage);
    }

    const int ProtocolVersion = 4;

    static string InterruptMarkerPath(string token)
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-computer-use", "interrupts");
        StringBuilder safe = new StringBuilder();
        if (token != null)
        {
            for (int i = 0; i < token.Length && safe.Length < 64; i++)
            {
                char ch = token[i];
                if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_' || ch == '.') safe.Append(ch);
                else if (ch == ':') safe.Append('-');
            }
        }
        if (safe.Length == 0) safe.Append("turn");
        return Path.Combine(root, safe.ToString() + ".flag");
    }

    static void PersistInterrupt(string token)
    {
        try
        {
            string path = InterruptMarkerPath(token);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, DateTime.UtcNow.ToString("o"));
        }
        catch { }
    }

    static bool InterruptMarkerExists(string token)
    {
        try { return File.Exists(InterruptMarkerPath(token)); } catch { return false; }
    }

    static void ClearInterrupt(string token)
    {
        try { File.Delete(InterruptMarkerPath(token)); } catch { }
    }

    /// Publish the pointer target for the virtual cursor. The overlay reads this
    /// file; a missing file simply means "no cursor to draw".
    void MarkCursor(int x, int y)
    {
        if (_cursorFile == null) return;
        try { File.WriteAllText(_cursorFile, x.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + y.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)); } catch { }
    }

    static bool DesktopLocked()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero) return true;
        try
        {
            StringBuilder name = new StringBuilder(128);
            uint needed;
            if (!GetUserObjectInformationW(desktop, 2, name, (uint)name.Capacity * 2, out needed)
                || !name.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase)) return true;
        }
        finally { CloseDesktop(desktop); }
        // The lock screen curtain (LockApp) is shown on the Default desktop before the
        // credential prompt takes over the input desktop, so its foreground window counts too.
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        uint pid;
        GetWindowThreadProcessId(fg, out pid);
        return string.Equals(ProcessNameOf(pid), "LockApp", StringComparison.OrdinalIgnoreCase);
    }

    static void AssertUnlocked()
    {
        if (DesktopLocked()) throw new ToolError("screen_locked", "the interactive Windows desktop is locked or unavailable");
    }

    public Dictionary<string, object> GetSystemStatus(Dictionary<string, object> p)
    {
        int elevation = 0, returned;
        IntPtr token;
        using (Process process = Process.GetCurrentProcess())
        {
            if (OpenProcessToken(process.Handle, 8, out token))
            {
                try { GetTokenInformation(token, 20, out elevation, sizeof(int), out returned); }
                finally { CloseHandle(token); }
            }
        }
        return new Dictionary<string, object> {
            { "platform", "windows" }, { "helperName", "dsh-computer-use-helper.exe" },
            { "helperPath", typeof(WindowsDriver).Assembly.Location }, { "protocolVersion", ProtocolVersion },
            { "sessionLocked", DesktopLocked() }, { "isElevated", elevation != 0 },
            { "captureAvailable", File.Exists(ComponentPath("capture", "dsh-cu-capture.exe")) },
            { "audioAvailable", File.Exists(ComponentPath("audio", "dsh-cu-audio.exe")) },
            { "cursorSuppressed", File.Exists(OverlayCursorFlagPath()) }
        };
    }

    public Dictionary<string, object> GetAppIcons(Dictionary<string, object> p)
    {
        List<object> paths = Json.Get(p, "paths") as List<object>;
        if (paths == null || paths.Count > 32) throw new ToolError("bad_request", "get_app_icons accepts up to 32 executable paths");
        Dictionary<string, object> icons = new Dictionary<string, object>();
        foreach (object value in paths)
        {
            Budget.Check();
            string path = value as string;
            if (path == null || path.Length < 4 || !char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\') continue;
            try
            {
                if (new DriveInfo(Path.GetPathRoot(path)).DriveType != DriveType.Fixed || !File.Exists(path)) continue;
                using (Icon icon = Icon.ExtractAssociatedIcon(path))
                using (Bitmap bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
                using (Graphics graphics = Graphics.FromImage(bmp))
                using (MemoryStream output = new MemoryStream())
                {
                    if (icon == null) continue;
                    graphics.DrawIcon(icon, new Rectangle(0, 0, 64, 64));
                    bmp.Save(output, ImageFormat.Png);
                    icons[path] = "data:image/png;base64," + Convert.ToBase64String(output.ToArray());
                }
            }
            catch (Exception) { /* Surfaces can disappear before icon extraction. */ }
        }
        return icons;
    }

    // ---- helpers ----
    static string TitleOf(IntPtr h)
    {
        StringBuilder sb = new StringBuilder(1024);
        GetWindowTextW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static string ClassOf(IntPtr h)
    {
        StringBuilder sb = new StringBuilder(256);
        GetClassNameW(h, sb, sb.Capacity);
        return sb.ToString();
    }

    static RECT BoundsOf(IntPtr h)
    {
        RECT r;
        try
        {
            if (DwmGetWindowAttribute(h, DWMWA_EXTENDED_FRAME_BOUNDS, out r, Marshal.SizeOf(typeof(RECT))) == 0 && r.Right > r.Left)
                return r;
        }
        catch { }
        GetWindowRect(h, out r);
        return r;
    }

    static Dictionary<string, object> RectDict(int x, int y, int w, int h)
    {
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["x"] = x; d["y"] = y; d["width"] = w; d["height"] = h;
        return d;
    }

    /// What the helper can learn about a process through PROCESS_QUERY_LIMITED_INFORMATION.
    /// Process.GetProcessById + MainModule enumerated every module and failed for elevated
    /// processes; this path costs a few system calls and works across integrity levels.
    sealed class ProcessFacts
    {
        public uint Pid;
        public string Path;      // rooted image path, or null when the process cannot be opened
        public string Name;      // image name without extension, or "unknown"
        public string Aumid;     // package application id, or null
        public DateTime? Started;
        public bool Elevated;    // runs at a higher integrity than this helper (input would be dropped by UIPI)
    }

    static readonly bool _helperElevated = CurrentProcessElevated();

    static bool CurrentProcessElevated()
    {
        try { using (Process self = Process.GetCurrentProcess()) return TokenElevated(self.Handle) == true; }
        catch { return false; }
    }

    /// True/false when the token can be read; null when access is denied.
    static bool? TokenElevated(IntPtr process)
    {
        IntPtr token;
        if (!OpenProcessToken(process, 8, out token)) return null; // TOKEN_QUERY
        try
        {
            int elevation = 0, returned;
            if (!GetTokenInformation(token, 20, out elevation, sizeof(int), out returned)) return null; // TokenElevation
            return elevation != 0;
        }
        finally { CloseHandle(token); }
    }

    static ProcessFacts FactsOf(uint pid)
    {
        ProcessFacts facts = new ProcessFacts { Pid = pid, Name = "unknown" };
        IntPtr process = OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == IntPtr.Zero) { facts.Elevated = !_helperElevated; return facts; }
        try
        {
            StringBuilder image = new StringBuilder(1024);
            uint size = (uint)image.Capacity;
            if (QueryFullProcessImageName(process, 0, image, ref size) && size > 0)
            {
                facts.Path = image.ToString(0, (int)size);
                facts.Name = System.IO.Path.GetFileNameWithoutExtension(facts.Path);
            }
            long creation, exit, kernel, user;
            if (GetProcessTimes(process, out creation, out exit, out kernel, out user) && creation > 0)
                facts.Started = DateTime.FromFileTimeUtc(creation);
            facts.Aumid = ProcessAumid(process);
            // A token we cannot read belongs to an elevated or foreign-user process.
            if (!_helperElevated) facts.Elevated = TokenElevated(process) != false;
        }
        finally { CloseHandle(process); }
        return facts;
    }

    static string ProcessAumid(IntPtr process)
    {
        uint length = 0;
        if (GetApplicationUserModelId(process, ref length, null) != 122 || length == 0 || length > 2048) return null;
        StringBuilder id = new StringBuilder((int)length);
        return GetApplicationUserModelId(process, ref length, id) == 0 ? id.ToString() : null;
    }

    static string ProcessNameOf(uint pid) { return FactsOf(pid).Name; }

    // ---- application identity ----
    // UWP apps draw inside ApplicationFrameHost.exe frames, so the frame's process says
    // nothing about the app. The frame carries the hosted app's AUMID as a window
    // property, and its CoreWindow child belongs to the app's own process.
    static readonly PROPERTYKEY PKEY_AppUserModel_ID = new PROPERTYKEY { fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), pid = 5 };

    static bool IsFrameHost(IntPtr h)
    {
        return ClassOf(h) == "ApplicationFrameWindow";
    }

    static string WindowAumid(IntPtr h)
    {
        IPropertyStore store = null;
        try
        {
            Guid iid = typeof(IPropertyStore).GUID;
            if (SHGetPropertyStoreForWindow(h, ref iid, out store) != 0 || store == null) return null;
            PROPERTYKEY key = PKEY_AppUserModel_ID;
            PROPVARIANT value;
            if (store.GetValue(ref key, out value) != 0) return null;
            try { return value.vt == 31 && value.p1 != IntPtr.Zero ? Marshal.PtrToStringUni(value.p1) : null; } // VT_LPWSTR
            finally { PropVariantClear(ref value); }
        }
        catch (Exception) { return null; } // the shell property store is optional; identity falls back to the process
        finally { if (store != null) Marshal.ReleaseComObject(store); }
    }

    static uint HostedPid(IntPtr frame)
    {
        uint framePid = PidOf(frame), hosted = 0;
        EnumChildWindows(frame, delegate(IntPtr child, IntPtr lp)
        {
            if (ClassOf(child) != "Windows.UI.Core.CoreWindow") return true;
            uint pid = PidOf(child);
            if (pid != 0 && pid != framePid) { hosted = pid; return false; }
            return true;
        }, IntPtr.Zero);
        return hosted;
    }

    sealed class WindowApp
    {
        public string Id;
        public ProcessFacts Owner;   // the process that owns the HWND
        public ProcessFacts Hosted;  // UWP: the app process behind the frame, when it is attached
        public string Aumid;
        public string DisplayName;
    }

    static readonly Dictionary<string, string> _descriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    static string DescriptionOf(string path)
    {
        lock (_descriptions)
        {
            string cached;
            if (_descriptions.TryGetValue(path, out cached)) return cached;
        }
        string description = null;
        try { description = FileVersionInfo.GetVersionInfo(path).FileDescription; }
        catch (Exception) { description = null; } // version resources are optional
        if (description != null) description = description.Trim();
        if (string.IsNullOrEmpty(description)) description = null;
        lock (_descriptions)
        {
            if (_descriptions.Count > 512) _descriptions.Clear();
            _descriptions[path] = description;
        }
        return description;
    }

    static WindowApp AppOfWindow(IntPtr h)
    {
        WindowApp app = new WindowApp { Owner = FactsOf(PidOf(h)) };
        if (IsFrameHost(h))
        {
            uint hosted = HostedPid(h);
            if (hosted != 0) app.Hosted = FactsOf(hosted);
            app.Aumid = WindowAumid(h) ?? (app.Hosted != null ? app.Hosted.Aumid : null);
            string title = TitleOf(h);
            app.DisplayName = title.Length > 0 ? title : (app.Hosted != null ? app.Hosted.Name : app.Owner.Name);
        }
        else
        {
            app.Aumid = app.Owner.Aumid;
            app.DisplayName = (app.Owner.Path != null ? DescriptionOf(app.Owner.Path) : null) ?? app.Owner.Name;
        }
        // An unidentified frame must not fall back to ApplicationFrameHost.exe: that
        // identity would make one grant cover every UWP app.
        app.Id = app.Aumid ?? (IsFrameHost(h) ? null : app.Owner.Path);
        return app;
    }

    static string AppIdOfWindow(IntPtr h) { return AppOfWindow(h).Id; }

    static Dictionary<string, object> AppDict(WindowApp app, uint pid)
    {
        ProcessFacts code = app.Hosted ?? app.Owner;
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["id"] = app.Id;
        d["executablePath"] = code.Path;
        d["aumid"] = app.Aumid;
        d["name"] = code.Name;
        d["displayName"] = app.DisplayName;
        d["pid"] = (long)pid;
        if (app.Hosted != null) d["hostedPid"] = (long)app.Hosted.Pid;
        if (code.Started.HasValue) d["lastUsedDate"] = code.Started.Value.ToString("o");
        if (app.Owner.Elevated || (app.Hosted != null && app.Hosted.Elevated)) d["elevated"] = true;
        return d;
    }

    Dictionary<string, object> WindowDict(IntPtr h, uint pid, int z)
    {
        RECT r = BoundsOf(h);
        Dictionary<string, object> w = new Dictionary<string, object>();
        w["id"] = (long)h.ToInt64();
        w["title"] = TitleOf(h);
        w["app"] = AppDict(AppOfWindow(h), pid);
        w["bounds"] = RectDict(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        w["zIndex"] = z;
        w["className"] = ClassOf(h);
        if (IsCloaked(h)) w["cloaked"] = true;
        return w;
    }

    const int DWMWA_CLOAKED = 14;

    /// Cloaked windows are composed away by DWM: other virtual desktops, suspended or
    /// closed UWP frames the shell keeps alive, and windows mid-animation.
    static bool IsCloaked(IntPtr h)
    {
        int cloaked = 0;
        try { return DwmGetWindowAttributeInt(h, DWMWA_CLOAKED, out cloaked, sizeof(int)) == 0 && cloaked != 0; }
        catch (EntryPointNotFoundException) { return false; }
    }

    static void AssertNotCloaked(IntPtr h)
    {
        if (IsCloaked(h))
            throw new ToolError("window_cloaked", "window " + h.ToInt64() + " is hidden by the Windows shell (another virtual desktop, or a suspended app frame), so it cannot be observed or operated. Switch to its desktop or call list_windows again.");
    }

    /// Titled application windows the user can see: what list_windows and list_apps show.
    List<IntPtr> EnumerateWindows(bool visibleOnly)
    {
        List<IntPtr> list = new List<IntPtr>();
        EnumWindows(delegate(IntPtr h, IntPtr lp)
        {
            if (!IsWindow(h)) return true;
            if (visibleOnly && !IsWindowVisible(h)) return true;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return true;
            RECT r;
            GetWindowRect(h, out r);
            if (r.Right - r.Left < 80 || r.Bottom - r.Top < 60) return true;
            string title = TitleOf(h);
            if (title.Length == 0) return true;
            if (IsCloaked(h)) return true;
            list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// Every visible, uncloaked top-level window in z-order (topmost first), titled or not.
    /// Menus, tooltips and drop-downs are untitled, so z-order and transient-UI capture use this.
    static List<IntPtr> ZOrder()
    {
        List<IntPtr> list = new List<IntPtr>();
        EnumWindows(delegate(IntPtr h, IntPtr lp)
        {
            if (!IsWindowVisible(h) || IsIconic(h)) return true;
            RECT r;
            if (!GetWindowRect(h, out r) || r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) return true;
            if (IsCloaked(h)) return true;
            list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    // ---- methods ----
    public Dictionary<string, object> Ping(Dictionary<string, object> p)
    {
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["platform"] = PlatformName;
        d["pid"] = (long)Process.GetCurrentProcess().Id;
        d["overlayPid"] = _overlay != null && !_overlay.HasExited ? (object)(long)_overlay.Id : null;
        d["ok"] = true;
        d["uia"] = true;
        return d;
    }

    /// Run cheaply before every request: if a previous overlay died while it was hiding
    /// the system cursors, put them back. A blank desktop cursor is worse than a stray
    /// visible one, so this never assumes the overlay cleaned up after itself.
    public void Maintenance()
    {
        try
        {
            string flag = OverlayCursorFlagPath();
            if (!File.Exists(flag)) return;
            int pid;
            if (!int.TryParse(File.ReadAllText(flag).Trim(), out pid)) { RestoreCursors(); return; }
            bool alive;
            try { Process.GetProcessById(pid); alive = true; } catch { alive = false; }
            if (!alive) { RestoreCursors(); try { File.Delete(flag); } catch { } }
        }
        catch { }
    }

    static string OverlayCursorFlagPath()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "dsh-computer-use", "cursor-hidden.flag");
    }

    static void RestoreCursors()
    {
        try { SystemParametersInfo(0x0057, 0, IntPtr.Zero, 0); } catch { }
    }

    public Dictionary<string, object> RestoreCursor(Dictionary<string, object> p)
    {
        if (_overlay != null) StopOverlay();
        else if (!Json.GetBool(p, "ownedOnly", false))
        {
            RestoreCursors();
            try { File.Delete(OverlayCursorFlagPath()); } catch { }
        }
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["restored"] = true;
        return r;
    }

    public Dictionary<string, object> Hello(Dictionary<string, object> p)
    {
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["ok"] = true;
        d["name"] = "dsh-computer-use";
        d["protocolVersion"] = ProtocolVersion;
        d["platform"] = PlatformName;
        List<object> caps = new List<object>();
        foreach (string c in new string[] {
            "window2", "accessibility_tree", "multi_screenshot", "wgc_capture",
            "virtual_cursor", "audio_recording", "turn_interrupt", "app_approval",
            "screenshot_ids", "budgeted_capture", "uia", "wgc", "wasapi", "relative_coords", "hold_ms",
            "app_icons", "window_geometry_guard", "bounded_screenshot",
            "hit_test", "focused_element", "find_element", "uia_cache", "tree_truncation", "window_identity",
            "cloak_filter", "elevation_guard", "layout_keys", "launch_policy",
            "pattern_actions", "line_scroll", "frame_relative", "foreground_changed", "partial_tree_markers" }) caps.Add(c);
        d["capabilities"] = caps;
        return d;
    }

    public Dictionary<string, object> Close(Dictionary<string, object> p)
    {
        Program.RequestedExitCode = 0;
        Program.CloseRequested = true;
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["closed"] = true;
        return d;
    }

    public Dictionary<string, object> ListWindows(Dictionary<string, object> p)
    {
        List<object> outList = new List<object>();
        List<IntPtr> hs = EnumerateWindows(true);
        for (int i = 0; i < hs.Count; i++)
        {
            uint pid;
            GetWindowThreadProcessId(hs[i], out pid);
            outList.Add(WindowDict(hs[i], pid, i));
        }
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["windows"] = outList;
        d["count"] = outList.Count;
        return d;
    }

    public Dictionary<string, object> ListApps(Dictionary<string, object> p)
    {
        Dictionary<string, Dictionary<string, object>> grouped = new Dictionary<string, Dictionary<string, object>>(StringComparer.OrdinalIgnoreCase);
        List<object> apps = new List<object>();
        List<IntPtr> windows = EnumerateWindows(true);
        for (int i = 0; i < windows.Count; i++)
        {
            Budget.Check();
            IntPtr hwnd = windows[i];
            Dictionary<string, object> window = WindowDict(hwnd, PidOf(hwnd), i);
            Dictionary<string, object> app = Json.AsObject(window["app"]);
            string id = Json.GetString(app, "id");
            if (string.IsNullOrEmpty(id)) continue;
            Dictionary<string, object> entry;
            if (!grouped.TryGetValue(id, out entry))
            {
                entry = new Dictionary<string, object>(app);
                entry["isRunning"] = true;
                entry["windows"] = new List<object>();
                grouped[id] = entry;
                apps.Add(entry);
            }
            List<object> owned = (List<object>)entry["windows"];
            owned.Add(window);
            entry["windowCount"] = owned.Count;
        }
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["apps"] = apps;
        d["count"] = apps.Count;
        return d;
    }

    public Dictionary<string, object> GetWindow(Dictionary<string, object> p)
    {
        IntPtr h = ResolveWindow(p);
        uint pid;
        GetWindowThreadProcessId(h, out pid);
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["window"] = WindowDict(h, pid, 0);
        return d;
    }

    public Dictionary<string, object> ActivateWindow(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        AssertNotCloaked(h);
        bool changed = Activate(h);
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["foregroundChanged"] = changed;
        // Nothing is dispatched for a window that was already in front.
        d["dispatched"] = changed;
        d["activated"] = true;
        d["window"] = WindowDict(h, PidOf(h), 0);
        return d;
    }

    public Dictionary<string, object> ShowWindowWithoutActivation(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        AssertNotCloaked(h);
        bool minimized = IsIconic(h);
        if (minimized) ShowWindow(h, 4); // SW_SHOWNOACTIVATE
        // Nothing is dispatched for a window that was already restored.
        return new Dictionary<string, object> { { "dispatched", minimized && !IsIconic(h) }, { "foregroundChanged", false },
            { "visible", !IsIconic(h) } };
    }

    static uint PidOf(IntPtr h) { uint pid; GetWindowThreadProcessId(h, out pid); return pid; }

    /// Bring a window to the foreground and PROVE it got there. Input is never
    /// injected into a window that is not foreground: SendInput targets whatever
    /// holds focus, so an unproven activation would type into the user's window.
    /// Returns whether the foreground had to change.
    static bool Activate(IntPtr h)
    {
        bool changed = GetForegroundWindow() != h;
        if (!EnsureForeground(h))
            throw new ToolError("focus_failed", "could not bring window " + h.ToInt64() + " to the foreground, so the input was refused instead of landing in another window. " + DescribeForeground());
        return changed;
    }

    /// Fields every input result carries, in the shape the DSH CUA contract uses.
    static Dictionary<string, object> Dispatched(Dictionary<string, object> r, bool dispatched, bool foregroundChanged)
    {
        r["dispatched"] = dispatched;
        r["foregroundChanged"] = foregroundChanged;
        return r;
    }

    /// The owned popup (usually a modal dialog) that keeps a disabled window from taking input.
    static IntPtr BlockerOf(IntPtr h)
    {
        if (IsWindowEnabled(h)) return IntPtr.Zero;
        IntPtr popup = GetLastActivePopup(h);
        return popup != IntPtr.Zero && popup != h && IsWindowVisible(popup) ? popup : IntPtr.Zero;
    }

    static string DescribeBlocker(IntPtr h)
    {
        IntPtr popup = BlockerOf(h);
        if (popup == IntPtr.Zero) return "a modal dialog may be blocking it";
        string title = TitleOf(popup);
        return "it is blocked by window " + popup.ToInt64() + " (class " + ClassOf(popup) + (title.Length > 0 ? ", title \"" + Trim(title, 60) + "\"" : "")
            + "); operate that window instead";
    }

    /// Input into a process running above this helper's integrity level is silently
    /// dropped by Windows (UIPI), so refuse it instead of reporting a phantom success.
    static void AssertInputTarget(IntPtr h)
    {
        AssertNotCloaked(h);
        WindowApp app = AppOfWindow(h);
        if (app.Owner.Elevated || (app.Hosted != null && app.Hosted.Elevated))
            throw new ToolError("target_elevated", "window " + h.ToInt64() + " belongs to " + app.Owner.Name + ", which runs as administrator or another user. Windows drops input sent from the non-elevated helper, so the action was refused. Ask the user to do this step.");
    }

    static bool EnsureForeground(IntPtr h)
    {
        if (!IsWindow(h)) throw new ToolError("window_gone", "window " + h.ToInt64() + " no longer exists; call list_windows again");
        if (!IsWindowEnabled(h)) throw new ToolError("window_disabled", "window " + h.ToInt64() + " is disabled: " + DescribeBlocker(h));
        if (IsIconic(h)) { ShowWindow(h, 9); System.Threading.Thread.Sleep(180); }
        if (GetForegroundWindow() == h) return true;

        uint fgThread = GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero);
        uint thisThread = GetCurrentThreadId();
        bool attached = false;
        try
        {
            if (fgThread != 0 && fgThread != thisThread) attached = AttachThreadInput(thisThread, fgThread, true);
            ShowWindow(h, 5); // SW_SHOW
            BringWindowToTop(h);
            SetForegroundWindow(h);
            SetFocus(h);
        }
        finally { if (attached) AttachThreadInput(thisThread, fgThread, false); }

        if (WaitForeground(h, 10)) return true;

        // Windows refuses foreground changes from a background process. The
        // documented-looking escape hatches, in order of intrusiveness:
        //   1. SwitchToThisWindow (alt-tab semantics, no key injection)
        //   2. a bare Alt press, which lifts the foreground lock for this call
        try { SwitchToThisWindow(h, true); } catch { }
        if (WaitForeground(h, 10)) return true;

        keybd_event(0x12, 0, 0, UIntPtr.Zero);        // VK_MENU down
        keybd_event(0x12, 0, 0x0002, UIntPtr.Zero);   // VK_MENU up
        SetForegroundWindow(h);
        if (WaitForeground(h, 12)) return true;
        return false;
    }

    /// Name the process that currently owns focus: the usual reason a
    /// background host cannot steal it is an always-on-top utility or an
    /// elevated window.
    static string DescribeForeground()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return "No window currently holds the foreground.";
        uint pid;
        GetWindowThreadProcessId(fg, out pid);
        string proc = ProcessNameOf(pid);
        string title = TitleOf(fg);
        string cls = ClassOf(fg);
        return "Foreground is held by " + proc + " (pid " + pid + ", class " + cls + (title.Length > 0 ? ", title \"" + Trim(title, 60) + "\"" : "") + "). Bring the target window forward yourself, or close/pause the utility that keeps stealing focus.";
    }

    static bool WaitForeground(IntPtr h, int attempts)
    {
        for (int i = 0; i < attempts; i++)
        {
            if (GetForegroundWindow() == h) { System.Threading.Thread.Sleep(70); return true; }
            System.Threading.Thread.Sleep(40);
        }
        return GetForegroundWindow() == h;
    }

    static void Slow() { System.Threading.Thread.Sleep(120); }

    public Dictionary<string, object> LaunchApp(Dictionary<string, object> p)
    {
        string app = Json.GetString(p, "app");
        if (string.IsNullOrEmpty(app) || app.Trim().Length == 0) throw new ToolError("bad_request", "launch_app requires 'app'");
        List<string> args = new List<string>();
        List<object> rawArgs = Json.Get(p, "args") as List<object>;
        if (rawArgs != null) foreach (object a in rawArgs) args.Add(Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture) ?? "");
        LaunchPlan plan = PlanLaunch(app, args);
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["app"] = app;
        d["route"] = plan.Route;
        d["target"] = plan.Target;
        if (plan.Arguments.Length > 0) d["arguments"] = plan.Arguments;
        // check_only lets the plugin refuse early and show the resolved target in the approval prompt.
        if (Json.GetBool(p, "check_only", false)) { d["launched"] = false; return d; }
        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = plan.FileName;
        psi.Arguments = plan.Arguments;
        psi.UseShellExecute = true;
        Process proc;
        try { proc = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new ToolError("launch_failed", "Windows could not start \"" + Trim(app, 160) + "\" (" + ex.Message + "). Pass the full .exe path or an app id from list_apps.");
        }
        System.Threading.Thread.Sleep(900);
        d["launched"] = true;
        try { if (proc != null) d["pid"] = (long)proc.Id; } catch { }
        return d;
    }

    // ---- launch policy ----
    // lib/safety.js (assertLaunchAllowed) mirrors these rules. The helper applies them
    // again so a raw cua request cannot start a shell, a script host or a console program.
    sealed class LaunchPlan
    {
        public string FileName, Arguments = "", Route, Target;
    }

    static readonly HashSet<string> LaunchDeniedExe = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        // shells and terminals
        "cmd", "powershell", "pwsh", "powershell_ise", "conhost", "openconsole", "windowsterminal", "wt", "wsl", "wslg", "bash",
        "mintty", "git-bash", "git-cmd", "alacritty", "wezterm", "wezterm-gui", "conemu", "conemu64", "cmder", "putty", "kitty",
        "mobaxterm", "xshell", "tabby", "hyper", "termius", "securecrt",
        // hosts that run the script or file passed to them
        "mshta", "wscript", "cscript", "python", "pythonw", "pyw", "javaw", "rubyw", "wish", "electron",
        // loaders for DLLs, installers, control panel items and help scripts
        "rundll32", "regsvr32", "msiexec", "control", "mmc", "hh", "msdt", "cmstp", "presentationhost", "infdefaultinstall", "dfsvc",
        // administration tools and launchers of other programs
        "regedit", "regedt32", "taskmgr", "msconfig", "eventvwr", "compmgmtlauncher", "fodhelper", "computerdefaults", "sdclt", "slui", "runas",
    };
    static readonly string[] LaunchDeniedPrefixes = { "autohotkey", "autoit3" };
    /// Tokens of an AppUserModelID that name a shell, terminal, Linux distribution, script host or system tool.
    static readonly HashSet<string> LaunchDeniedAppTokens = new HashSet<string>(StringComparer.Ordinal) {
        "windowsterminal", "powershell", "windowspowershell", "pwsh", "cmd", "conhost", "openconsole", "wsl", "ubuntu", "debian",
        "kali", "kali-linux", "opensuse", "suse", "fedora", "alpine", "archlinux", "oraclelinux", "python", "pythonw", "rundialog",
        "controlpanel", "administrativetools", "regedit", "taskmgr", "taskmanager", "mmc", "msconfig", "mshta", "wscript", "cscript",
        "autohotkey", "autoit3", "git-bash", "mintty", "putty", "mobaxterm", "xshell", "tabby", "alacritty", "wezterm", "conemu",
        "cmder", "autogenerated",
    };
    static readonly HashSet<string> LaunchSchemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "http", "https", "mailto", "ms-settings" };

    static ToolError LaunchDenied(string app, string why)
    {
        return new ToolError("launch_denied", "Computer Use will not launch \"" + Trim(app, 160) + "\": " + why);
    }

    static bool IsDeniedExe(string stem)
    {
        if (LaunchDeniedExe.Contains(stem) || stem.IndexOf("terminal", StringComparison.OrdinalIgnoreCase) >= 0) return true;
        foreach (string prefix in LaunchDeniedPrefixes)
            if (stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static string DeniedAppToken(string aumid)
    {
        foreach (string token in System.Text.RegularExpressions.Regex.Split(aumid.ToLowerInvariant(), "[^a-z0-9-]+"))
            if (token.Length > 0 && (LaunchDeniedAppTokens.Contains(token) || token.IndexOf("terminal", StringComparison.Ordinal) >= 0)) return token;
        return null;
    }

    static bool IsAbsoluteLocal(string path)
    {
        return System.Text.RegularExpressions.Regex.IsMatch(path, "^[A-Za-z]:[\\\\/]");
    }

    /// IMAGE_OPTIONAL_HEADER.Subsystem: 2 is a windowed program, 3 a console program.
    static int PeSubsystem(string path)
    {
        try
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (BinaryReader br = new BinaryReader(fs))
            {
                if (fs.Length < 0x40 || br.ReadUInt16() != 0x5A4D) return -1; // MZ
                fs.Position = 0x3C;
                int peOffset = br.ReadInt32();
                if (peOffset <= 0 || peOffset + 24 + 70 > fs.Length) return -1;
                fs.Position = peOffset;
                if (br.ReadUInt32() != 0x00004550) return -1; // PE\0\0
                fs.Position = peOffset + 24 + 68; // the same offset in PE32 and PE32+
                return br.ReadUInt16();
            }
        }
        catch (Exception) { return -1; } // unreadable, for example an app execution alias
    }

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    static string KnownFolder(Guid id)
    {
        IntPtr buffer;
        if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out buffer) != 0) return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { Marshal.FreeCoTaskMem(buffer); }
    }

    /// A program name through App Paths, then the system folders, then absolute PATH entries.
    /// The helper's working directory is never searched.
    static string ResolveProgram(string name)
    {
        string file = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
        // Both registry views: 32-bit installers such as Edge register under WOW6432Node.
        KeyValuePair<Microsoft.Win32.RegistryHive, Microsoft.Win32.RegistryView>[] hives = {
            new KeyValuePair<Microsoft.Win32.RegistryHive, Microsoft.Win32.RegistryView>(Microsoft.Win32.RegistryHive.CurrentUser, Microsoft.Win32.RegistryView.Default),
            new KeyValuePair<Microsoft.Win32.RegistryHive, Microsoft.Win32.RegistryView>(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64),
            new KeyValuePair<Microsoft.Win32.RegistryHive, Microsoft.Win32.RegistryView>(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry32),
        };
        foreach (KeyValuePair<Microsoft.Win32.RegistryHive, Microsoft.Win32.RegistryView> hive in hives)
        {
            try
            {
                using (Microsoft.Win32.RegistryKey root = Microsoft.Win32.RegistryKey.OpenBaseKey(hive.Key, hive.Value))
                using (Microsoft.Win32.RegistryKey key = root.OpenSubKey("SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\App Paths\\" + file))
                {
                    string value = key == null ? null : key.GetValue(null) as string;
                    if (string.IsNullOrEmpty(value)) continue;
                    string path = Environment.ExpandEnvironmentVariables(value.Trim().Trim('"'));
                    if (IsAbsoluteLocal(path) && File.Exists(path)) return path;
                }
            }
            catch (Exception) { } // an unreadable App Paths entry: keep searching
        }
        List<string> dirs = new List<string> { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) };
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            string dir = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (IsAbsoluteLocal(dir)) dirs.Add(dir);
        }
        foreach (string dir in dirs)
        {
            try
            {
                string candidate = Path.Combine(dir, file);
                if (File.Exists(candidate)) return candidate;
            }
            catch (Exception) { } // a malformed PATH entry
        }
        return null;
    }

    static string ArgLine(List<string> args)
    {
        StringBuilder line = new StringBuilder();
        for (int i = 0; i < args.Count; i++)
        {
            string a = args[i];
            // A quote or line break would let a caller smuggle extra arguments past the
            // quoting rule below, so refuse instead of guessing.
            foreach (char c in a)
                if (c == '"' || char.IsControl(c))
                    throw new ToolError("bad_request", "launch_app argument " + i + " contains a quote or control character; pass a single plain argument");
            if (i > 0) line.Append(' ');
            if (a.Length > 0 && a.IndexOfAny(new char[] { ' ', '\t', ',', ';' }) < 0) { line.Append(a); continue; }
            // Backslashes before the closing quote must be doubled or they escape it.
            int trailing = 0;
            while (trailing < a.Length && a[a.Length - 1 - trailing] == '\\') trailing++;
            line.Append('"').Append(a).Append('\\', trailing).Append('"');
        }
        return line.ToString();
    }

    static LaunchPlan PlanLaunch(string app, List<string> args)
    {
        string raw = app.Trim();
        foreach (char c in raw)
            if (c == '"' || char.IsControl(c)) throw new ToolError("bad_request", "launch_app 'app' contains a quote or control character");
        string expanded = Environment.ExpandEnvironmentVariables(raw);
        System.Text.RegularExpressions.Match scheme = System.Text.RegularExpressions.Regex.Match(expanded, "^([A-Za-z][A-Za-z0-9+.-]+):");
        if (scheme.Success)
        {
            if (!LaunchSchemes.Contains(scheme.Groups[1].Value))
                throw LaunchDenied(raw, "only http, https, mailto and ms-settings links can be opened. Launch apps by .exe path, program name or an app id from list_apps.");
            if (args.Count > 0) throw new ToolError("bad_request", "a link takes no args");
            return new LaunchPlan { FileName = expanded, Route = "uri", Target = expanded };
        }
        System.Text.RegularExpressions.Match known = System.Text.RegularExpressions.Regex.Match(expanded, "^\\{([0-9A-Fa-f-]{36})\\}\\\\(.+)$");
        if (known.Success)
        {
            // A Start menu id of the form {KNOWNFOLDERID}\relative\path: check the file it names.
            Guid folderId;
            try { folderId = new Guid(known.Groups[1].Value); }
            catch (FormatException) { throw new ToolError("bad_request", "\"" + raw + "\" is not a valid app id"); }
            string folder = KnownFolder(folderId);
            if (folder == null) throw new ToolError("launch_target_not_found", "\"" + raw + "\" names an unknown folder");
            expanded = Path.Combine(folder, known.Groups[2].Value);
        }
        if (expanded.IndexOf('\\') >= 0 || expanded.IndexOf('/') >= 0)
        {
            if (expanded.StartsWith("\\\\") || expanded.StartsWith("//")) throw LaunchDenied(raw, "network and device paths cannot be launched");
            if (!IsAbsoluteLocal(expanded)) throw new ToolError("bad_request", "pass an absolute path such as C:\\Program Files\\App\\app.exe");
            string full;
            try { full = Path.GetFullPath(expanded); }
            catch (Exception) { throw new ToolError("bad_request", "\"" + raw + "\" is not a valid path"); }
            if (Directory.Exists(full))
            {
                if (args.Count > 0) throw new ToolError("bad_request", "a folder takes no args");
                return new LaunchPlan {
                    FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    Arguments = ArgLine(new List<string> { full }), Route = "folder", Target = full
                };
            }
            if (!File.Exists(full)) throw new ToolError("launch_target_not_found", "\"" + raw + "\" does not exist");
            return ExePlan(raw, full, args);
        }
        if (expanded.IndexOf('!') > 0) return AumidPlan(raw, expanded, args);
        string program = ResolveProgram(expanded);
        if (program != null) return ExePlan(raw, program, args);
        if (expanded.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ToolError("launch_target_not_found", "cannot find " + expanded + " in App Paths or PATH; pass its full path or an app id from list_apps");
        return AumidPlan(raw, expanded, args);
    }

    static LaunchPlan ExePlan(string raw, string full, List<string> args)
    {
        if (!full.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw LaunchDenied(raw, "only .exe programs can be launched. To open a document, launch its program with the document path in args.");
        string stem = Path.GetFileNameWithoutExtension(full);
        if (IsDeniedExe(stem)) throw LaunchDenied(raw, stem + ".exe runs commands, scripts or system administration tools");
        int subsystem = PeSubsystem(full);
        if (subsystem == 3) throw LaunchDenied(raw, "it is a console program; Computer Use only starts windowed apps");
        if (subsystem != 2) throw LaunchDenied(raw, "it is not a readable Windows GUI program (launch packaged apps by their app id from list_apps)");
        if (string.Equals(stem, "explorer", StringComparison.OrdinalIgnoreCase)
            && (args.Count > 1 || (args.Count == 1 && !(IsAbsoluteLocal(args[0]) && Directory.Exists(args[0])))))
            throw LaunchDenied(raw, "explorer.exe can only open an existing folder here");
        return new LaunchPlan { FileName = full, Arguments = ArgLine(args), Route = "exe", Target = full };
    }

    static LaunchPlan AumidPlan(string raw, string aumid, List<string> args)
    {
        if (args.Count > 0) throw new ToolError("bad_request", "an app id launch takes no args; launch the .exe path to pass arguments");
        string token = DeniedAppToken(aumid);
        if (token != null) throw LaunchDenied(raw, "\"" + token + "\" names a shell, terminal, script host or system tool (launch an app by its .exe path instead)");
        return new LaunchPlan { FileName = "shell:AppsFolder\\" + aumid, Route = "aumid", Target = aumid };
    }

    IntPtr ResolveWindow(Dictionary<string, object> p)
    {
        Dictionary<string, object> w = Json.AsObject(Json.Get(p, "window"));
        long id = Json.GetLong(w, "id", 0);
        if (id == 0) id = Json.GetLong(p, "windowId", 0);
        if (id == 0) throw new ToolError("bad_request", "a 'window' object with a numeric 'id' is required (use list_windows / list_apps)");
        IntPtr h = new IntPtr(id);
        if (!IsWindow(h)) throw new ToolError("window_gone", "window " + id + " no longer exists; call list_windows again");
        long expectedPid = Json.GetLong(p, "expectedPid", 0);
        string expectedApp = Json.GetString(p, "expectedAppId");
        if ((expectedPid > 0 && PidOf(h) != expectedPid) || (expectedApp != null && !string.Equals(expectedApp, AppIdOfWindow(h), StringComparison.OrdinalIgnoreCase)))
            throw new ToolError("WINDOW_CHANGED", "the window owner changed; choose the window again");
        return h;
    }

    // ---- observation ----
    static Geometry ReadGeometry(IntPtr h)
    {
        RECT client;
        POINT origin = new POINT();
        if (!GetClientRect(h, out client) || !ClientToScreen(h, ref origin))
            throw new ToolError("window_gone", "cannot read the target window geometry");
        uint dpi = 96;
        try { dpi = GetDpiForWindow(h); } catch (EntryPointNotFoundException) { }
        return new Geometry {
            Frame = BoundsOf(h), Dpi = dpi, Pid = PidOf(h), At = DateTime.UtcNow,
            Client = new RECT { Left = origin.X, Top = origin.Y, Right = origin.X + client.Right, Bottom = origin.Y + client.Bottom }
        };
    }

    static void AssertGeometry(Geometry before, Geometry now)
    {
        if (before.Pid != now.Pid || before.Dpi != now.Dpi
            || Math.Abs((before.Client.Right - before.Client.Left) - (now.Client.Right - now.Client.Left)) > 2
            || Math.Abs((before.Client.Bottom - before.Client.Top) - (now.Client.Bottom - now.Client.Top)) > 2
            || Math.Abs((before.Frame.Right - before.Frame.Left) - (now.Frame.Right - now.Frame.Left)) > 2
            || Math.Abs((before.Frame.Bottom - before.Frame.Top) - (now.Frame.Bottom - now.Frame.Top)) > 2)
            throw new ToolError("WINDOW_CHANGED", "Target window was resized or changed DPI or owner since the last observation. Call get_window_state to capture a fresh state before retrying");
    }

    public Dictionary<string, object> GetWindowState(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        AssertNotCloaked(h);
        bool includeText = Json.GetBool(p, "include_text", false);
        bool includeShot = Json.GetBool(p, "include_screenshot", false);
        long maxElements = Json.GetLong(p, "maxElements", 260);
        int ttl = (int)Math.Max(1000, Math.Min(3600000, Json.GetLong(p, "ttlMs", _snapshotTtlMs)));
        _snapshotTtlMs = _shotTtlMs = ttl;

        Geometry geometry = ReadGeometry(h);
        Dictionary<string, object> result = new Dictionary<string, object>();
        result["window"] = WindowDict(h, geometry.Pid, 0);
        RECT client = geometry.Client;
        result["clientBounds"] = RectDict(client.Left, client.Top, client.Right - client.Left, client.Bottom - client.Top);
        result["dpiScale"] = geometry.Dpi / 96.0;
        IntPtr blocker = BlockerOf(h);
        if (blocker != IntPtr.Zero) result["blockedBy"] = WindowDict(blocker, PidOf(blocker), 0);

        // Codex parity: accessibility is null unless include_text was asked for.
        result["accessibility"] = includeText ? (object)BuildAccessibility(h, maxElements, ttl, p) : null;
        result["screenshots"] = includeShot ? CaptureScreenshots(h, Json.AsObject(Json.Get(p, "region")), Json.GetLong(p, "__requestId", 0)) : new List<object>();
        if (includeText || includeShot)
        {
            Geometry now = ReadGeometry(h);
            AssertGeometry(geometry, now);
            if (now.Frame.Left != geometry.Frame.Left || now.Frame.Top != geometry.Frame.Top)
                throw new ToolError("WINDOW_CHANGED", "the window moved during observation; take a fresh state");
            _geometry[h.ToInt64()] = now;
        }
        return result;
    }

    Dictionary<string, object> BuildAccessibility(IntPtr h, long maxElements, int ttlMs, Dictionary<string, object> p)
    {
        Snapshot snap = new Snapshot();
        snap.WindowId = h.ToInt64();
        snap.At = DateTime.UtcNow;
        snap.MaxDepth = (int)Math.Max(1, Math.Min(64, Json.GetLong(p, "max_depth", 25)));
        snap.IncludeMenus = Json.GetBool(p, "include_menus", false);
        snap.Details = Json.GetBool(p, "details", false);

        StringBuilder tree = new StringBuilder();
        int index = 0;
        AutomationElement root = null;
        try { root = AutomationElement.FromHandle(h); }
        catch (Exception ex) { throw new ToolError("uia_unavailable", "UI Automation cannot read this window: " + ex.Message); }

        WalkState walk = new WalkState { MaxElements = maxElements };
        Walk(root, 0, snap, tree, ref index, walk);

        if (index == 0)
        {
            // Electron/Canvas apps may not expose a tree until accessibility is requested;
            // retry once after a short delay.
            System.Threading.Thread.Sleep(180);
            try { root = AutomationElement.FromHandle(h); }
            catch (Exception) { root = null; } // the window may close between reads; an empty tree is the answer then
            snap.RuntimeIds.Clear();
            walk = new WalkState { MaxElements = maxElements };
            Walk(root, 0, snap, tree, ref index, walk);
        }
        snap.Truncated = walk.ElementLimitHit || walk.DepthLimitHit;
        if (walk.ElementLimitHit)
            tree.Append("[Tree truncated: the ").Append(maxElements).Append("-element limit was reached. Read again with a larger maxElements, or use find_element to search the whole window.]\n");
        else if (walk.DepthLimitHit)
            tree.Append("[Tree truncated: deeper elements exist beyond max_depth ").Append(snap.MaxDepth).Append(". Read again with a larger max_depth, or use find_element.]\n");

        lock (_sync) { _snapshots[snap.WindowId] = snap; }

        Dictionary<string, object> state = new Dictionary<string, object>();
        state["tree"] = tree.ToString();
        state["elementCount"] = (long)index;
        state["elements"] = snap.Summary;
        state["hasUnreadableElements"] = snap.HasUnreadableElements;
        state["truncated"] = snap.Truncated;

        // Structured context Codex exposes beside the tree, from the facts the walk
        // already cached. Only the text reads below cross into the target process.
        try
        {
            List<object> selectedLines = new List<object>();
            foreach (KeyValuePair<long, ElementFacts> entry in snap.Facts)
            {
                ElementFacts facts = entry.Value;
                if (facts.Password) continue;
                if (selectedLines.Count < 20 && facts.Selected == true)
                    selectedLines.Add(facts.Name + " (" + facts.Role + ")");
                bool document = facts.Role == "Document" && !state.ContainsKey("document_text");
                if (!facts.Text || !(facts.Focused || document)) continue;
                try
                {
                    Budget.Check();
                    object tp;
                    if (!snap.Elements[entry.Key].TryGetCurrentPattern(TextPattern.Pattern, out tp)) continue;
                    TextPattern text = (TextPattern)tp;
                    if (document) state["document_text"] = text.DocumentRange.GetText(8000);
                    if (facts.Focused)
                    {
                        System.Windows.Automation.Text.TextPatternRange[] ranges = text.GetSelection();
                        if (ranges != null && ranges.Length > 0) state["selected_text"] = ranges[0].GetText(4000);
                    }
                }
                catch (ToolError) { throw; }
                catch (Exception) { } // the element vanished or refused the text read; the optional field is omitted
            }
            if (selectedLines.Count > 0) state["selected_elements"] = selectedLines;
        }
        catch (ToolError) { throw; }
        state["snapshotAt"] = snap.At.ToString("o");
        state["ttlMs"] = (long)ttlMs;
        if (walk.Focused != null) state["focused_element"] = walk.Focused;
        return state;
    }

    /// Properties fetched with every child list, so one FindAll round trip replaces
    /// the dozen per-element property and pattern queries of a live walk.
    static readonly AutomationProperty[] WalkProperties = {
        AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.BoundingRectangleProperty,
        AutomationElement.IsOffscreenProperty, AutomationElement.HasKeyboardFocusProperty, AutomationElement.IsPasswordProperty,
        AutomationElement.AutomationIdProperty, AutomationElement.RuntimeIdProperty, AutomationElement.ProcessIdProperty,
        AutomationElement.IsEnabledProperty, ValuePattern.ValueProperty, ValuePattern.IsReadOnlyProperty,
        SelectionItemPattern.IsSelectedProperty, AutomationElement.NativeWindowHandleProperty,
    };

    /// Pattern availability in the order the tree lists actions, then the rest for details.
    static readonly KeyValuePair<AutomationProperty, AutomationPattern>[] PatternAvailability = {
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsInvokePatternAvailableProperty, InvokePattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsTogglePatternAvailableProperty, TogglePattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsSelectionItemPatternAvailableProperty, SelectionItemPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsExpandCollapsePatternAvailableProperty, ExpandCollapsePattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsScrollPatternAvailableProperty, ScrollPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsValuePatternAvailableProperty, ValuePattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsTextPatternAvailableProperty, TextPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsRangeValuePatternAvailableProperty, RangeValuePattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsSelectionPatternAvailableProperty, SelectionPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsScrollItemPatternAvailableProperty, ScrollItemPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsGridPatternAvailableProperty, GridPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsGridItemPatternAvailableProperty, GridItemPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsTablePatternAvailableProperty, TablePattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsTableItemPatternAvailableProperty, TableItemPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsWindowPatternAvailableProperty, WindowPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsTransformPatternAvailableProperty, TransformPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsDockPatternAvailableProperty, DockPattern.Pattern),
        new KeyValuePair<AutomationProperty, AutomationPattern>(AutomationElement.IsMultipleViewPatternAvailableProperty, MultipleViewPattern.Pattern),
    };

    static CacheRequest _walkCache;

    /// The default TreeFilter (control view) matches what an uncached FindAll returns.
    static CacheRequest WalkCache()
    {
        if (_walkCache != null) return _walkCache;
        CacheRequest request = new CacheRequest();
        request.AutomationElementMode = AutomationElementMode.Full; // keep live references for later actions
        foreach (AutomationProperty property in WalkProperties) request.Add(property);
        foreach (KeyValuePair<AutomationProperty, AutomationPattern> pair in PatternAvailability) request.Add(pair.Key);
        _walkCache = request;
        return request;
    }

    /// What one observation learned about an element, read from the UIA cache.
    sealed class ElementFacts
    {
        public string Name = "", Role = "Unknown", AutomationId = "", Value;
        public bool Focused, Password, Enabled = true, ValueReadOnly, Text;
        public bool? Selected;
        public System.Windows.Rect Bounds = System.Windows.Rect.Empty;
        public int ProcessId;
        public List<string> Actions = new List<string>();
        public List<string> Patterns = new List<string>();
    }

    sealed class WalkState
    {
        public long MaxElements;
        public bool ElementLimitHit, DepthLimitHit;
        public int DepthProbes;
        public int TextReads;
        public string Focused;
    }

    static object Cached(AutomationElement element, AutomationProperty property)
    {
        object value = element.GetCachedPropertyValue(property);
        return value == AutomationElement.NotSupported ? null : value;
    }

    static ElementFacts FactsFromCache(AutomationElement element)
    {
        ElementFacts facts = new ElementFacts();
        ControlType type = Cached(element, AutomationElement.ControlTypeProperty) as ControlType;
        if (type != null) facts.Role = type.ProgrammaticName.Replace("ControlType.", "");
        facts.Name = SafeString(Cached(element, AutomationElement.NameProperty) as string);
        facts.AutomationId = SafeString(Cached(element, AutomationElement.AutomationIdProperty) as string);
        facts.Focused = Cached(element, AutomationElement.HasKeyboardFocusProperty) as bool? == true;
        facts.Password = Cached(element, AutomationElement.IsPasswordProperty) as bool? == true;
        facts.Enabled = Cached(element, AutomationElement.IsEnabledProperty) as bool? != false;
        object bounds = Cached(element, AutomationElement.BoundingRectangleProperty);
        if (bounds is System.Windows.Rect) facts.Bounds = (System.Windows.Rect)bounds;
        object pid = Cached(element, AutomationElement.ProcessIdProperty);
        if (pid is int) facts.ProcessId = (int)pid;
        bool[] available = new bool[PatternAvailability.Length];
        for (int i = 0; i < PatternAvailability.Length; i++)
        {
            available[i] = Cached(element, PatternAvailability[i].Key) as bool? == true;
            if (available[i]) facts.Patterns.Add(PatternAvailability[i].Value.ProgrammaticName);
        }
        string[] actionNames = { "Invoke", "Toggle", "Select", "ExpandCollapse", "Scroll", "SetValue" };
        for (int i = 0; i < actionNames.Length; i++) if (available[i]) facts.Actions.Add(actionNames[i]);
        facts.Text = available[6];
        if (available[2]) facts.Selected = Cached(element, SelectionItemPattern.IsSelectedProperty) as bool? == true;
        if (available[5])
        {
            facts.ValueReadOnly = Cached(element, ValuePattern.IsReadOnlyProperty) as bool? == true;
            facts.Value = facts.Password ? null : Cached(element, ValuePattern.ValueProperty) as string;
        }
        return facts;
    }

    void Walk(AutomationElement el, int depth, Snapshot snap, StringBuilder sb, ref int index, WalkState walk)
    {
        if (el == null) return;
        AutomationElementCollection kids;
        try { using (WalkCache().Activate()) kids = el.FindAll(TreeScope.Children, Condition.TrueCondition); }
        catch (Exception)
        {
            // The DSH CUA markers: rows without an element index that say what is missing.
            snap.HasUnreadableElements = true;
            sb.Append("[Child list incomplete.]\n");
            return;
        }

        for (int i = 0; i < kids.Count; i++)
        {
            Budget.Check();
            if (index >= walk.MaxElements) { walk.ElementLimitHit = true; return; }
            AutomationElement k;
            ElementFacts facts;
            try
            {
                k = kids[i];
                if (Cached(k, AutomationElement.IsOffscreenProperty) as bool? == true) continue;
                facts = FactsFromCache(k);
            }
            catch (Exception) // the element vanished during the read
            {
                snap.HasUnreadableElements = true;
                sb.Append("[One child could not be read.]\n");
                continue;
            }
            int[] runtime = Cached(k, AutomationElement.RuntimeIdProperty) as int[];
            if (runtime != null && !snap.RuntimeIds.Add(string.Join(".", runtime))) continue;
            long idx = index++;
            snap.Elements[idx] = k;
            snap.Facts[idx] = facts;
            if (runtime != null) snap.IndexByRuntime[string.Join(".", runtime)] = idx;

            System.Windows.Rect rect = facts.Bounds;
            bool hasRect = !rect.IsEmpty && rect.Width > 0 && rect.Height > 0;

            Dictionary<string, object> summary = new Dictionary<string, object>();
            summary["index"] = idx;
            summary["role"] = facts.Role;
            summary["name"] = facts.Name;
            summary["depth"] = depth;
            summary["focused"] = facts.Focused;
            if (snap.Details) summary["automationId"] = facts.AutomationId;
            if (hasRect)
            {
                summary["x"] = (int)rect.X;
                summary["y"] = (int)rect.Y;
                summary["width"] = (int)rect.Width;
                summary["height"] = (int)rect.Height;
            }
            snap.Summary.Add(summary);

            sb.Append('[').Append(idx).Append("] ").Append(facts.Role);
            if (facts.Name.Length > 0) sb.Append(" \"").Append(Trim(facts.Name, 120)).Append('"');
            if (hasRect) sb.Append(" @").Append((int)rect.X).Append(',').Append((int)rect.Y).Append(' ').Append((int)rect.Width).Append('x').Append((int)rect.Height);

            summary["actions"] = facts.Actions;
            if (snap.Details) summary["patterns"] = facts.Patterns;
            if (facts.Actions.Count > 0) sb.Append(" [").Append(string.Join(",", facts.Actions.ToArray())).Append(']');
            if (facts.Selected.HasValue) summary["selected"] = facts.Selected.Value;
            if (!facts.Password && facts.Actions.Contains("SetValue"))
            {
                summary["valueWritable"] = !facts.ValueReadOnly;
                if (!string.IsNullOrEmpty(facts.Value)) sb.Append(" value=\"").Append(Trim(SafeString(facts.Value), 90)).Append('"');
            }
            else if (!facts.Password && facts.Text && walk.TextReads < 64)
            {
                walk.TextReads++;
                try
                {
                    object tp;
                    if (k.TryGetCurrentPattern(TextPattern.Pattern, out tp))
                    {
                        string t = ((TextPattern)tp).DocumentRange.GetText(120);
                        if (!string.IsNullOrEmpty(t)) sb.Append(" text=\"").Append(Trim(SafeString(t), 90)).Append('"');
                    }
                }
                catch (Exception) { } // the text provider refused the read; the row keeps its other facts
            }
            if (facts.Focused && walk.Focused == null) walk.Focused = "[" + idx + "] " + facts.Role + " \"" + facts.Name + "\"";

            sb.Append('\n');
            bool descend = snap.IncludeMenus || (facts.Role != "Menu" && facts.Role != "MenuBar");
            if (!descend) continue;
            if (depth + 1 < snap.MaxDepth) Walk(k, depth + 1, snap, sb, ref index, walk);
            else if (!walk.DepthLimitHit && walk.DepthProbes < 16)
            {
                walk.DepthProbes++;
                try { walk.DepthLimitHit = k.FindFirst(TreeScope.Children, Condition.TrueCondition) != null; }
                catch (Exception) { walk.DepthProbes = 16; } // stop probing an unreadable subtree
            }
        }
    }

    static long ToLong(object v) { try { return Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return 0L; } }
    static double ToDouble(object v) { try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return 1.0; } }

    static string SafeString(string s) { return s == null ? "" : s.Replace("\r", " ").Replace("\n", " ").Trim(); }

    static string Trim(string s, int max) { return s.Length <= max ? s : s.Substring(0, max) + "…"; }

    /// Every top-level window that belongs to the same "visual state" as the
    /// target: the window itself plus owned/transient popups (menus, tooltips,
    /// combo drop-downs) that a screenshot of the window alone would hide.
    List<IntPtr> RelatedWindows(IntPtr target)
    {
        RECT main = BoundsOf(target);
        uint targetPid;
        GetWindowThreadProcessId(target, out targetPid);
        List<IntPtr> result = new List<IntPtr>();
        // Context menus (#32768), tooltips and drop-downs have no title, so walk the full
        // z-order instead of the titled application windows.
        foreach (IntPtr h in ZOrder())
        {
            if (h == target) continue;
            uint pid;
            GetWindowThreadProcessId(h, out pid);
            if (pid != targetPid) continue;
            bool owned = GetWindow(h, GW_OWNER) == target;
            bool popup = (GetWindowLong(h, GWL_STYLE) & WS_POPUP) != 0;
            if (!owned && !popup) continue;
            RECT r = BoundsOf(h);
            if (r.Right - r.Left < 4 || r.Bottom - r.Top < 4) continue;
            bool intersects = r.Left < main.Right && r.Right > main.Left && r.Top < main.Bottom && r.Bottom > main.Top;
            if (!intersects) continue;
            result.Add(h);
            if (result.Count >= 8) break; // bound the capture cost of popup-heavy apps
        }
        return result;
    }

    List<object> CaptureScreenshots(IntPtr h, Dictionary<string, object> crop, long requestId)
    {
        if (IsIconic(h))
            throw new ToolError("window_minimized", "window " + h.ToInt64() + " is minimized, so there is nothing to observe: call activate_window (or restore it) and observe again. A minimized window must never be captured, because the image would not be the window.");
        if (!IsWindowVisible(h))
            throw new ToolError("window_not_visible", "window " + h.ToInt64() + " is not visible; activate it before observing.");

        List<IntPtr> order = ZOrder(); // topmost first, including untitled popups
        List<object> shots = new List<object>();
        List<IntPtr> targets = new List<IntPtr>();
        targets.Add(h);
        if (crop == null) targets.AddRange(RelatedWindows(h));

        int total = Math.Max(1, order.Count);
        for (int i = 0; i < targets.Count; i++)
        {
            IntPtr w = targets[i];
            int zIndex = order.IndexOf(w);
            if (zIndex < 0) zIndex = total - 1;
            Dictionary<string, object> shot = CaptureWindow(w, crop, requestId);
            shot["zIndex"] = (long)(total - zIndex); // larger = visually above
            string id = "shot-" + _shotGeneration + "-" + (++_shotSeq).ToString() + "-" + w.ToInt64().ToString();
            shot["id"] = id;
            Geometry geometry = ReadGeometry(w);
            lock (_sync)
            {
                PruneShots();
                _shots[id] = new ShotRegion
                {
                    WindowId = h.ToInt64(), Surface = w, Geometry = geometry,
                    OriginX = (int)ToLong(shot["originX"]), OriginY = (int)ToLong(shot["originY"]),
                    Width = (int)ToLong(shot["width"]), Height = (int)ToLong(shot["height"]),
                    ScaleX = ToDouble(shot["scaleX"]), ScaleY = ToDouble(shot["scaleY"]),
                    At = DateTime.UtcNow,
                };
            }
            shots.Add(shot);
        }
        return shots;
    }

    void PruneShots()
    {
        if (_shots.Count <= 48) return;
        List<string> stale = new List<string>();
        DateTime cutoff = DateTime.UtcNow.AddMilliseconds(-_shotTtlMs);
        foreach (KeyValuePair<string, ShotRegion> kv in _shots)
            if (kv.Value.At < cutoff) stale.Add(kv.Key);
        for (int i = 0; i < stale.Count; i++) _shots.Remove(stale[i]);
    }

    ShotRegion ResolveShot(IntPtr h, string screenshotId)
    {
        if (string.IsNullOrEmpty(screenshotId))
            throw new ToolError("bad_request", "screenshotId is empty");
        ShotRegion region;
        lock (_sync)
        {
            if (!_shots.TryGetValue(screenshotId, out region))
                throw new ToolError("stale_screenshot", "screenshot '" + screenshotId + "' is no longer cached: it must come from the latest get_window_state for this window. Take a fresh screenshot before retrying.");
        }
        if (region.WindowId != h.ToInt64())
            throw new ToolError("screenshot_mismatch", "screenshot '" + screenshotId + "' belongs to another window; take a fresh observation for this window.");
        if ((DateTime.UtcNow - region.At).TotalMilliseconds > _shotTtlMs)
            throw new ToolError("stale_screenshot", "screenshot '" + screenshotId + "' is older than the screenshot TTL. Take a fresh screenshot before retrying.");
        return region;
    }

    /// Codex rejects a point that falls outside the screenshot the caller referenced
    /// ("is outside screenshot bounds"), because that usually means a stale observation.
    static void AssertPointInsideShot(double x, double y, ShotRegion region, string screenshotId, string what)
    {
        if (double.IsNaN(x) || double.IsNaN(y)) return;
        if (x >= 0 && y >= 0 && x < region.Width && y < region.Height) return;
        throw new ToolError("point_outside_screenshot",
            what + " (" + x.ToString("0.##") + ", " + y.ToString("0.##") + ") is outside screenshot bounds (0,0)-(" +
            region.Width + "," + region.Height + ") for '" + screenshotId + "'. Take a fresh screenshot with get_window_state before retrying.");
    }

    /// Windows.Graphics.Capture via the optional .NET Framework helper.
    static Bitmap TryCaptureWithWgc(IntPtr hwnd)
    {
        try
        {
            string exe = ComponentPath("capture", "dsh-cu-capture.exe");
            if (!File.Exists(exe)) return null;
            string tmp = Path.Combine(Path.GetTempPath(), "dsh-cu-wgc-" + Guid.NewGuid().ToString("N") + ".png");
            try
            {
                long budget = Budget.RemainingMs();
                int waitMs = (int)Math.Max(150, Math.Min(1200, budget - 150));
                ProcessStartInfo psi = new ProcessStartInfo(exe, "--hwnd " + hwnd.ToInt64().ToString() + " --out \"" + tmp + "\" --timeout " + waitMs);
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                using (Process p = Process.Start(psi))
                {
                    if (p == null) return null;
                    try
                    {
                        Stopwatch wait = Stopwatch.StartNew();
                        while (!p.WaitForExit(40))
                        {
                            Budget.Check();
                            if (wait.ElapsedMilliseconds > waitMs + 450) return null;
                        }
                    }
                    finally { if (!p.HasExited) { try { p.Kill(); } catch { } } }
                    if (p.ExitCode != 0 || !File.Exists(tmp)) return null;
                    byte[] bytes = File.ReadAllBytes(tmp);
                    using (MemoryStream ms = new MemoryStream(bytes)) return new Bitmap(ms);
                }
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
        }
        catch (ToolError) { throw; }
        catch { return null; }
    }

    Dictionary<string, object> CaptureWindow(IntPtr h, Dictionary<string, object> crop, long requestId)
    {
        Stopwatch clock = Stopwatch.StartNew();
        Dictionary<string, object> stages = new Dictionary<string, object>();
        Dictionary<string, object> diagnostic = new Dictionary<string, object> { { "requestId", requestId }, { "stages", stages } };
        Bitmap bitmap = null;
        try
        {
            RECT r = BoundsOf(h);
            int frameWidth = r.Right - r.Left, frameHeight = r.Bottom - r.Top;
            if (frameWidth <= 0 || frameHeight <= 0 || frameWidth > 16384 || frameHeight > 16384
                || (long)frameWidth * frameHeight > 24000000)
                throw new ToolError("capture_bounds", "the window bounds exceed the native capture budget");
            Rectangle wanted = GetCrop(crop, frameWidth, frameHeight);
            stages["geometryCheckMs"] = clock.ElapsedMilliseconds;
            clock.Restart();
            diagnostic["originalSize"] = new int[] { frameWidth, frameHeight };
            stages["backend"] = "wgc";
            bitmap = TryCaptureWithWgc(h);
            bool printed = bitmap != null;
            if (bitmap == null)
            {
                stages["backend"] = "PrintWindow";
                bitmap = PrintWindowFrame(h, r, stages);
                printed = bitmap != null;
                if (bitmap == null)
                {
                    stages["backend"] = "BitBlt";
                    bitmap = CaptureVisibleWindow(h, r, frameWidth, frameHeight);
                }
            }
            stages["captureMs"] = clock.ElapsedMilliseconds;
            Budget.Check();
            clock.Restart();
            double ratioX = (double)bitmap.Width / frameWidth, ratioY = (double)bitmap.Height / frameHeight;
            int left = (int)Math.Floor(wanted.Left * ratioX), top = (int)Math.Floor(wanted.Top * ratioY);
            int right = (int)Math.Ceiling(wanted.Right * ratioX), bottom = (int)Math.Ceiling(wanted.Bottom * ratioY);
            int rawWidth = right - left, rawHeight = bottom - top;
            double limit = Math.Min(1.0, 2560.0 / Math.Max(rawWidth, rawHeight));
            int width = Math.Max(1, (int)(rawWidth * limit)), height = Math.Max(1, (int)(rawHeight * limit));
            using (Bitmap delivered = new Bitmap(width, height, PixelFormat.Format24bppRgb))
            using (Graphics graphics = Graphics.FromImage(delivered))
            using (MemoryStream output = new MemoryStream())
            {
                graphics.DrawImage(bitmap, new Rectangle(0, 0, width, height),
                    new Rectangle(left, top, rawWidth, rawHeight), GraphicsUnit.Pixel);
                delivered.Save(output, ImageFormat.Png);
                stages["encodePngMs"] = clock.ElapsedMilliseconds;
                diagnostic["deliveredSize"] = new int[] { width, height };
                return new Dictionary<string, object> {
                    { "mediaType", "image/png" }, { "base64", Convert.ToBase64String(output.ToArray()) },
                    { "width", width }, { "height", height }, { "originX", r.Left + wanted.Left },
                    { "originY", r.Top + wanted.Top }, { "printed", printed },
                    { "scaleX", (double)wanted.Width / width }, { "scaleY", (double)wanted.Height / height },
                    { "diagnostic", diagnostic }
                };
            }
        }
        catch (Exception error)
        {
            stages["elapsedMs"] = clock.ElapsedMilliseconds;
            ToolError native = error as ToolError;
            throw new ToolError(native != null ? native.Code : "capture_failed",
                (native != null ? native.Message : "native window capture failed") + " [cua-screenshot] " + Json.ToJson(diagnostic));
        }
        finally { if (bitmap != null) bitmap.Dispose(); }
    }

    static Rectangle GetCrop(Dictionary<string, object> crop, int width, int height)
    {
        if (crop == null) return new Rectangle(0, 0, width, height);
        long x = Json.GetLong(crop, "x", -1), y = Json.GetLong(crop, "y", -1);
        long w = Json.GetLong(crop, "width", -1), h = Json.GetLong(crop, "height", -1);
        if (x < 0 || y < 0 || w < 1 || h < 1 || w > width || h > height || x > width - w || y > height - h)
            throw new ToolError("bad_request", "screenshot region must be inside the window");
        return new Rectangle((int)x, (int)y, (int)w, (int)h);
    }

    Bitmap CaptureVisibleWindow(IntPtr h, RECT frame, int width, int height)
    {
        StopOverlay();
        foreach (IntPtr other in EnumerateWindows(true))
        {
            if (other == h) break;
            if (IsIconic(other)) continue;
            RECT r = BoundsOf(other);
            if (r.Left < frame.Right && frame.Left < r.Right && r.Top < frame.Bottom && frame.Top < r.Bottom)
                throw new ToolError("capture_occluded", "window capture needs an unobstructed target when using the BitBlt fallback");
        }
        IntPtr source = GetWindowDC(h);
        if (source == IntPtr.Zero) throw new ToolError("capture_failed", "the window device context could not be opened");
        try
        {
            RECT window;
            if (!GetWindowRect(h, out window)) throw new ToolError("window_gone", "the target window closed");
            Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
            try
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    IntPtr dest = graphics.GetHdc();
                    try
                    {
                        if (!BitBlt(dest, 0, 0, width, height, source, frame.Left - window.Left, frame.Top - window.Top, 0x00CC0020))
                            throw new ToolError("capture_failed", "BitBlt failed for the target window");
                    }
                    finally { graphics.ReleaseHdc(dest); }
                }
                return bitmap;
            }
            catch { bitmap.Dispose(); throw; }
        }
        finally { ReleaseDC(h, source); }
    }

    /// PrintWindow draws the whole window rectangle, invisible resize borders included,
    /// from the DC origin, so render at window size and crop the DWM frame out of it.
    /// A window whose DPI differs from its monitor's (DPI virtualization) renders at its
    /// own logical size; the crop then scales by windowDpi / monitorDpi. The black-region
    /// probe confirms which size Windows actually rendered before trusting that scale.
    /// Returns null when PrintWindow fails or renders nothing, so BitBlt can take over.
    static Bitmap PrintWindowFrame(IntPtr h, RECT frame, Dictionary<string, object> stages)
    {
        RECT window;
        if (!GetWindowRect(h, out window)) throw new ToolError("window_gone", "the target window closed");
        int ww = window.Right - window.Left, wh = window.Bottom - window.Top;
        int fw = frame.Right - frame.Left, fh = frame.Bottom - frame.Top;
        double s = VirtualizationScale(h);
        int lw = (int)Math.Round(ww * s), lh = (int)Math.Round(wh * s);
        int bw = Math.Max(ww, lw), bh = Math.Max(wh, lh);
        if (ww <= 0 || wh <= 0 || bw > 16384 || bh > 16384 || (long)bw * bh > 40000000) return null;
        using (Bitmap full = new Bitmap(bw, bh, PixelFormat.Format24bppRgb))
        {
            using (Graphics graphics = Graphics.FromImage(full))
            {
                IntPtr dc = graphics.GetHdc();
                bool printed;
                try { printed = PrintWindow(h, dc, 2); } // PW_RENDERFULLCONTENT
                finally { graphics.ReleaseHdc(dc); }
                if (!printed) return null;
            }
            bool virtualized = s < 0.99 ? AllDarkOutside(full, lw, lh) : s > 1.01 && !AllDarkOutside(full, ww, wh);
            double k = virtualized ? s : 1.0;
            int ox = frame.Left - window.Left, oy = frame.Top - window.Top;
            Rectangle crop = new Rectangle((int)Math.Round(ox * k), (int)Math.Round(oy * k),
                Math.Max(1, (int)Math.Round(fw * k)), Math.Max(1, (int)Math.Round(fh * k)));
            crop.Intersect(new Rectangle(0, 0, bw, bh));
            if (crop.Width < 1 || crop.Height < 1) return null;
            if (virtualized) stages["dpiScale"] = Math.Round(s, 4);
            Bitmap result = full.Clone(crop, PixelFormat.Format24bppRgb);
            if (!IsBlank(result)) return result;
            result.Dispose();
            return null;
        }
    }

    /// windowDpi / monitorDpi: 1 for DPI-aware windows, below 1 for DPI-unaware windows
    /// that DWM stretches up, above 1 for system-aware windows on a lower-DPI monitor.
    static double VirtualizationScale(IntPtr h)
    {
        try
        {
            uint windowDpi = GetDpiForWindow(h), monitorX, monitorY;
            IntPtr monitor = MonitorFromWindow(h, 2); // MONITOR_DEFAULTTONEAREST
            if (windowDpi == 0 || monitor == IntPtr.Zero || GetDpiForMonitor(monitor, 0, out monitorX, out monitorY) != 0 || monitorX == 0)
                return 1.0;
            return (double)windowDpi / monitorX;
        }
        catch (EntryPointNotFoundException) { return 1.0; } // pre-8.1 systems have no per-monitor DPI
        catch (DllNotFoundException) { return 1.0; }
    }

    /// Calls visit(r, g, b) for a grid of pixels inside area; stops when visit returns false.
    static void Sample(Bitmap bmp, Rectangle area, int maxSamples, Func<int, int, int, bool> visit)
    {
        area.Intersect(new Rectangle(0, 0, bmp.Width, bmp.Height));
        if (area.Width <= 0 || area.Height <= 0) return;
        int step = Math.Max(1, (int)Math.Sqrt((double)area.Width * area.Height / Math.Max(1, maxSamples)));
        BitmapData data = bmp.LockBits(area, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            byte[] row = new byte[area.Width * 3];
            for (int y = 0; y < area.Height; y += step)
            {
                Marshal.Copy(new IntPtr(data.Scan0.ToInt64() + (long)y * data.Stride), row, 0, row.Length);
                for (int x = 0; x < area.Width; x += step)
                    if (!visit(row[x * 3 + 2], row[x * 3 + 1], row[x * 3])) return;
            }
        }
        finally { bmp.UnlockBits(data); }
    }

    /// True when every sampled pixel right of x = w or below y = h is black, i.e. the
    /// renderer drew nothing there. Two pixels of slack absorb rounding.
    static bool AllDarkOutside(Bitmap bmp, int w, int h)
    {
        bool dark = true;
        int samples = 0;
        Func<int, int, int, bool> visit = (r, g, b) => { samples++; dark = r <= 8 && g <= 8 && b <= 8; return dark; };
        Sample(bmp, new Rectangle(w + 2, 0, bmp.Width - w - 2, bmp.Height), 2000, visit);
        if (dark) Sample(bmp, new Rectangle(0, h + 2, bmp.Width, bmp.Height - h - 2), 2000, visit);
        return dark && samples > 0;
    }

    static bool IsBlank(Bitmap bmp)
    {
        bool blank = true;
        Sample(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height), 144, (r, g, b) => blank = r < 6 && g < 6 && b < 6);
        return blank;
    }

    // ---- element resolution ----
    AutomationElement ElementAt(IntPtr hwnd, long index)
    {
        Snapshot snap;
        lock (_sync)
        {
            if (!_snapshots.TryGetValue(hwnd.ToInt64(), out snap))
                throw new ToolError("stale_snapshot", "no observation for this window yet: call get_window_state with include_text=true before using element_index");
        }
        if ((DateTime.UtcNow - snap.At).TotalMilliseconds > _snapshotTtlMs)
            throw new ToolError("stale_snapshot", "the element snapshot is older than " + _snapshotTtlMs + "ms: call get_window_state again before acting on element indexes");
        AutomationElement el;
        if (!snap.Elements.TryGetValue(index, out el))
            throw new ToolError("bad_index", "element index " + index + " is not part of the latest observation for this window");
        return el;
    }

    static Dictionary<string, object> ScreenshotTarget(IntPtr h, AutomationElement el)
    {
        RECT obs = BoundsOf(h);
        System.Windows.Rect r = el.Current.BoundingRectangle;
        if (r.IsEmpty || r.Width <= 0 || r.Height <= 0)
            throw new ToolError("no_geometry", "the element has no bounding rectangle; use x/y coordinates instead");
        Dictionary<string, object> d = new Dictionary<string, object>();
        d["screenX"] = (int)r.X + (int)(r.Width / 2);
        d["screenY"] = (int)r.Y + (int)(r.Height / 2);
        d["originX"] = obs.Left;
        d["originY"] = obs.Top;
        return d;
    }

    // ---- input ----
    static void SendMouse(uint flags) { SendMouseData(flags, 0); }

    static void SendMouseData(uint flags, int data)
    {
        INPUT inp = new INPUT();
        inp.type = INPUT_MOUSE;
        inp.u.mi.dx = 0; inp.u.mi.dy = 0;
        inp.u.mi.mouseData = (uint)data;
        inp.u.mi.dwFlags = flags;
        INPUT[] arr = new INPUT[] { inp };
        if (SendInput(1, arr, Marshal.SizeOf(typeof(INPUT))) != 1)
            throw new ToolError("input_rejected", "Windows rejected the mouse input");
    }

    static void KeyDown(ushort vk) { SendKey(vk, 0, 0); }
    static void KeyUp(ushort vk) { SendKey(vk, 0, KEYEVENTF_KEYUP); }

    static void SendKey(ushort vk, ushort scan, uint flags)
    {
        INPUT inp = new INPUT();
        inp.type = INPUT_KEYBOARD;
        inp.u.ki.wVk = vk;
        inp.u.ki.wScan = scan;
        inp.u.ki.dwFlags = flags;
        INPUT[] arr = new INPUT[] { inp };
        SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
    }

    static void SendUnicode(char ch, bool up)
    {
        INPUT inp = new INPUT();
        inp.type = INPUT_KEYBOARD;
        inp.u.ki.wVk = 0;
        inp.u.ki.wScan = ch;
        inp.u.ki.dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0);
        INPUT[] arr = new INPUT[] { inp };
        SendInput(1, arr, Marshal.SizeOf(typeof(INPUT)));
    }

    sealed class PointerTarget
    {
        public POINT Point;
        public IntPtr Surface;
    }

    static int RelativeOffset(double coord, int size)
    {
        if (!(coord >= 0 && coord <= 999 && Math.Truncate(coord) == coord) || size <= 0)
            throw new ToolError("bad_request", "relative coordinates must be integers from 0 to 999");
        return Math.Min(size - 1, (int)Math.Floor(coord * size / 1000.0 + 0.5));
    }

    PointerTarget ResolvePoint(IntPtr h, Dictionary<string, object> p, string xKey, string yKey)
    {
        Geometry now = ReadGeometry(h);
        Geometry before;
        bool observed = _geometry.TryGetValue(h.ToInt64(), out before);
        if (observed)
        {
            AssertGeometry(before, now);
            if ((DateTime.UtcNow - before.At).TotalMilliseconds > _shotTtlMs)
                throw new ToolError("fresh_observation_required", "the coordinate observation expired");
        }
        double x = Json.GetDouble(p, xKey, double.NaN), y = Json.GetDouble(p, yKey, double.NaN);
        if (Json.GetBool(p, "relative", false))
        {
            if (!observed) throw new ToolError("SCREENSHOT_REQUIRED", "observe the window before using relative coordinates");
            // The DSH CUA contract measures relative points on the window bounds that
            // list_windows reports (the DWM frame); the flat tools use the client area.
            RECT area = Json.GetString(p, "relative_to") == "frame" ? now.Frame : now.Client;
            return new PointerTarget { Surface = h, Point = new POINT {
                X = area.Left + RelativeOffset(x, area.Right - area.Left),
                Y = area.Top + RelativeOffset(y, area.Bottom - area.Top)
            } };
        }
        if (double.IsNaN(x) || double.IsNaN(y))
            throw new ToolError("bad_request", "the pointer action needs finite window or screenshot coordinates");
        string id = Json.GetString(p, "screenshotId");
        if (!string.IsNullOrEmpty(id))
        {
            ShotRegion shot = ResolveShot(h, id);
            AssertPointInsideShot(x, y, shot, id, "pointer");
            if (!IsWindow(shot.Surface) || !IsWindowVisible(shot.Surface))
                throw new ToolError("WINDOW_CHANGED", "the screenshot surface is no longer visible");
            Geometry surface = ReadGeometry(shot.Surface);
            AssertGeometry(shot.Geometry, surface);
            return new PointerTarget { Surface = shot.Surface, Point = new POINT {
                X = shot.OriginX + surface.Frame.Left - shot.Geometry.Frame.Left + (int)Math.Round(x * shot.ScaleX),
                Y = shot.OriginY + surface.Frame.Top - shot.Geometry.Frame.Top + (int)Math.Round(y * shot.ScaleY)
            } };
        }
        if (x < 0 || y < 0 || x >= now.Frame.Right - now.Frame.Left || y >= now.Frame.Bottom - now.Frame.Top)
            throw new ToolError("point_outside_window", "pointer coordinates are outside the target window");
        return new PointerTarget { Surface = h, Point = new POINT {
            X = now.Frame.Left + (int)Math.Round(x), Y = now.Frame.Top + (int)Math.Round(y)
        } };
    }

    static void AssertPointOwner(IntPtr target, POINT point, string code)
    {
        // UIA bounds and screenshot pixels use physical screen coordinates.
        IntPtr hit;
        try { hit = WindowFromPhysicalPoint(point); }
        catch (EntryPointNotFoundException) { hit = WindowFromPoint(point); }
        IntPtr root = hit == IntPtr.Zero ? hit : GetAncestor(hit, 2); // GA_ROOT
        if (root != target)
            throw new ToolError(code, "the pointer point (" + point.X + ", " + point.Y + ") is not owned by the selected window (surface: " + ProcessNameOf(PidOf(root)) + ")");
    }

    void MovePointer(IntPtr target, POINT point, string errorCode)
    {
        AssertPointOwner(target, point, errorCode);
        if (!SetPhysicalCursorPos(point.X, point.Y)) throw new ToolError("pointer_failed", "Windows rejected the pointer move");
        MarkCursor(point.X, point.Y);
    }

    static void AssertPointerReady(IntPtr window, PointerTarget target)
    {
        AssertForegroundInput(window);
        POINT current;
        if (!GetPhysicalCursorPos(out current) || current.X != target.Point.X || current.Y != target.Point.Y)
            throw new ToolError("input_busy", "the pointer moved before the action; the user may be using the mouse");
        AssertPointOwner(target.Surface, current, "pointer_intercepted_by_foreign_window");
    }

    static List<ushort> Modifiers(Dictionary<string, object> p)
    {
        List<ushort> keys = new List<ushort>();
        List<object> values = Json.Get(p, "modifiers") as List<object>;
        if (values == null) return keys;
        foreach (object value in values)
        {
            string candidate = Convert.ToString(value).ToLowerInvariant();
            if (DeniedKeys.Contains(candidate)) throw new ToolError("hard_denied", "the Windows key family is hard-denied");
            ushort key;
            switch (candidate)
            {
                case "ctrl": case "control": key = 0x11; break;
                case "alt": key = 0x12; break;
                case "shift": key = 0x10; break;
                default: throw new ToolError("bad_key", "unsupported modifier");
            }
            if (!keys.Contains(key)) keys.Add(key);
        }
        return keys;
    }

    static bool IsDown(int key) { return (GetAsyncKeyState(key) & 0x8000) != 0; }

    static bool ReleaseModifiers(List<ushort> pressed)
    {
        for (int i = pressed.Count - 1; i >= 0; i--) SendVk(pressed[i], true);
        bool released = true;
        foreach (ushort key in pressed)
        {
            if (!IsDown(key)) continue;
            SendVk(key, true);
            released &= !IsDown(key);
        }
        return released;
    }

    void Hold(int milliseconds, Dictionary<string, object> p)
    {
        Stopwatch clock = Stopwatch.StartNew();
        while (clock.ElapsedMilliseconds < milliseconds)
        {
            CheckCancel(p);
            System.Threading.Thread.Sleep((int)Math.Max(1, Math.Min(20, milliseconds - clock.ElapsedMilliseconds)));
        }
    }

    public Dictionary<string, object> Click(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        AssertInputTarget(h);
        long index = Json.GetLong(p, "element_index", -1);
        string button = NormalizeButton(Json.GetString(p, "mouse_button") ?? Json.GetString(p, "mouseButton"));
        int count = (int)Json.GetLong(p, "click_count", Json.GetLong(p, "clickCount", 1));
        int hold = (int)Json.GetLong(p, "holdMs", 0);
        if (count < 1 || count > 3 || hold < 0 || hold > _maxClickHoldMs)
            throw new ToolError("bad_request", "click count or hold duration is outside the allowed range");
        List<ushort> modifiers = Modifiers(p);
        AutomationElement element = index >= 0 ? ElementAt(h, index) : null;
        bool location = HasLocationField(h);
        if (element != null && location) AssertLocationTarget(h, element, IntPtr.Zero, "This click");
        object invoke;
        if (element != null && count == 1 && button == "l" && hold == 0 && modifiers.Count == 0
            && element.TryGetCurrentPattern(InvokePattern.Pattern, out invoke))
        {
            CheckCancel(p);
            EnsureOverlay(8000);
            ((InvokePattern)invoke).Invoke();
            return Dispatched(new Dictionary<string, object> { { "clicked", "invoke" }, { "element_index", index } }, true, false);
        }
        if (Json.GetBool(p, "no_pointer", false))
            throw new ToolError("system_input_blocked", "system input is blocked by the plugin configuration (blockSystemInput), and this click would need the real pointer; use an element that exposes Invoke, or perform_secondary_action / set_value");

        if (element == null) ResolvePoint(h, p, "x", "y");
        bool changed = Activate(h);
        ResolveWindow(p);
        PointerTarget target = element == null ? ResolvePoint(h, p, "x", "y") : ResolveElementPoint(h, element);
        if (location) AssertLocationClick(h, target.Point, "This click");
        EnsureOverlay(Math.Max(8000, hold * count + 1000));
        CheckCancel(p);
        MovePointer(target.Surface, target.Point, "pointer_intercepted_by_foreign_window");
        uint down = MOUSEEVENTF_LEFTDOWN, up = MOUSEEVENTF_LEFTUP;
        int buttonKey = 1;
        if (button == "r") { down = MOUSEEVENTF_RIGHTDOWN; up = MOUSEEVENTF_RIGHTUP; buttonKey = 2; }
        if (button == "m") { down = MOUSEEVENTF_MIDDLEDOWN; up = MOUSEEVENTF_MIDDLEUP; buttonKey = 4; }
        List<ushort> pressed = new List<ushort>();
        bool mouseReleased = true, keysReleased = true;
        try
        {
            Hold(35, p);
            AssertPointerReady(h, target);
            foreach (ushort key in modifiers)
                if (!IsDown(key)) { SendVk(key, false); pressed.Add(key); }
            for (int i = 0; i < count; i++)
            {
                if (i > 0) Hold(60, p);
                CheckCancel(p);
                AssertPointerReady(h, target);
                if (IsDown(buttonKey)) throw new ToolError("input_busy", "the mouse button is already held");
                SendMouse(down);
                try { Hold(hold == 0 ? 22 : hold, p); }
                finally
                {
                    mouseReleased &= ReleaseMouse(up, buttonKey);
                }
            }
        }
        finally { keysReleased = ReleaseModifiers(pressed); }
        return Dispatched(new Dictionary<string, object> {
            { "clicked", "pointer" }, { "screenX", target.Point.X }, { "screenY", target.Point.Y },
            { "clickCount", count }, { "releaseVerified", mouseReleased && keysReleased }
        }, true, changed);
    }

    static PointerTarget ResolveElementPoint(IntPtr h, AutomationElement element)
    {
        Dictionary<string, object> target = ScreenshotTarget(h, element);
        return new PointerTarget { Surface = h, Point = new POINT { X = (int)target["screenX"], Y = (int)target["screenY"] } };
    }

    static bool ReleaseMouse(uint flags, int key)
    {
        try { SendMouse(flags); } catch (ToolError) { /* retry after sampling the key */ }
        System.Threading.Thread.Sleep(10);
        if (IsDown(key))
        {
            try { SendMouse(flags); } catch (ToolError) { return false; }
            System.Threading.Thread.Sleep(10);
        }
        return !IsDown(key) && !DesktopLocked();
    }

    public Dictionary<string, object> MouseMove(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        long index = Json.GetLong(p, "element_index", -1);
        AutomationElement element = index >= 0 ? ElementAt(h, index) : null;
        bool physical = Json.GetBool(p, "useSystemInput", Json.GetBool(p, "useSystemPointer", false));
        PointerTarget target = element == null ? ResolvePoint(h, p, "x", "y") : ResolveElementPoint(h, element);
        bool changed = false;
        if (physical)
        {
            AssertInputTarget(h);
            changed = Activate(h);
            ResolveWindow(p);
            target = element == null ? ResolvePoint(h, p, "x", "y") : ResolveElementPoint(h, element);
            EnsureOverlay(8000);
            CheckCancel(p);
            MovePointer(target.Surface, target.Point, "pointer_intercepted_by_foreign_window");
        }
        return Dispatched(new Dictionary<string, object> {
            { "hoverRoute", physical ? "system-pointer" : "accessibility" },
            { "systemPointerMoved", physical }, { "screenX", target.Point.X }, { "screenY", target.Point.Y }
        }, physical, changed);
    }

    static string NormalizeButton(string b)
    {
        if (string.IsNullOrEmpty(b)) return "l";
        string s = b.Trim().ToLowerInvariant();
        if (s == "right" || s == "r") return "r";
        if (s == "middle" || s == "m") return "m";
        return "l";
    }

    public Dictionary<string, object> PressKey(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        string key = Json.GetString(p, "key");
        if (string.IsNullOrEmpty(key)) throw new ToolError("bad_request", "press_key requires 'key'");
        AssertInputTarget(h);
        bool changed = Activate(h);
        ResolveWindow(p);
        if (HasLocationField(h) && IsCommitChord(h, key)) AssertLocationCommit(h, "Pressing " + key);
        EnsureOverlay(8000);
        Chord(h, key, p);
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["pressed"] = key;
        return Dispatched(r, true, changed);
    }

    static readonly Dictionary<string, ushort> KeyMap = BuildKeyMap();

    static Dictionary<string, ushort> BuildKeyMap()
    {
        Dictionary<string, ushort> m = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'a'; c <= 'z'; c++) m[c.ToString()] = (ushort)(0x41 + (c - 'a'));
        for (char c = 'A'; c <= 'Z'; c++) m[c.ToString()] = (ushort)(0x41 + (c - 'A'));
        for (char c = '0'; c <= '9'; c++) m[c.ToString()] = (ushort)(0x30 + (c - '0'));
        m["return"] = 0x0D; m["enter"] = 0x0D; m["kp_enter"] = 0x0D;
        m["tab"] = 0x09; m["space"] = 0x20; m["backspace"] = 0x08; m["escape"] = 0x1B; m["esc"] = 0x1B;
        m["delete"] = 0x2E; m["insert"] = 0x2D; m["home"] = 0x24; m["end"] = 0x23;
        m["page_up"] = 0x21; m["pageup"] = 0x21; m["prior"] = 0x21; m["page_down"] = 0x22; m["pagedown"] = 0x22; m["next"] = 0x22;
        m["left"] = 0x25; m["up"] = 0x26; m["right"] = 0x27; m["down"] = 0x28;
        m["shift_l"] = 0xA0; m["shift"] = 0xA0; m["shift_r"] = 0xA1;
        m["control_l"] = 0xA2; m["control"] = 0xA2; m["ctrl"] = 0xA2; m["control_r"] = 0xA3;
        m["alt_l"] = 0xA4; m["alt"] = 0xA4; m["alt_r"] = 0xA5;
        m["super_l"] = 0x5B; m["win"] = 0x5B; m["meta"] = 0x5B; m["lwin"] = 0x5B; m["super"] = 0x5B;
        m["super_r"] = 0x5C; m["rwin"] = 0x5C;
        m["caps_lock"] = 0x14; m["num_lock"] = 0x90; m["scroll_lock"] = 0x91;
        m["menu"] = 0x5D; m["apps"] = 0x5D; m["print"] = 0x2C; m["pause"] = 0x13;
        // Names the DSH CUA Windows provider accepts.
        m["arrowleft"] = 0x25; m["arrowup"] = 0x26; m["arrowright"] = 0x27; m["arrowdown"] = 0x28;
        m["forwarddelete"] = 0x2E; m["capslock"] = 0x14; m["numlock"] = 0x90; m["scrolllock"] = 0x91; m["printscreen"] = 0x2C;
        // Punctuation keysyms resolve through SymbolKeysyms and the target's keyboard layout.
        for (int i = 1; i <= 24; i++) { m["f" + i] = (ushort)(0x6F + i); }
        // Numpad: both X keysym style (KP_0) and the aliases the API documents.
        for (int i = 0; i <= 9; i++)
        {
            m["kp_" + i] = (ushort)(0x60 + i);
            m["numpad_" + i] = (ushort)(0x60 + i);
        }
        m["kp_add"] = 0x6B; m["numpad_add"] = 0x6B; m["plus_numpad"] = 0x6B;
        m["kp_subtract"] = 0x6D; m["numpad_subtract"] = 0x6D; m["minus_numpad"] = 0x6D;
        m["kp_multiply"] = 0x6A; m["numpad_multiply"] = 0x6A; m["kp_asterisk"] = 0x6A;
        m["kp_divide"] = 0x6F; m["numpad_divide"] = 0x6F; m["kp_slash"] = 0x6F;
        m["kp_decimal"] = 0x6E; m["numpad_decimal"] = 0x6E; m["kp_separator"] = 0x6C;
        m["numpad_enter"] = 0x0D;
        m["kp_plus"] = 0x6B; m["kp_minus"] = 0x6D; m["kp_period"] = 0x6E;
        return m;
    }

    static readonly HashSet<ushort> ExtendedKeys = new HashSet<ushort>(new ushort[] {
        0x21,0x22,0x23,0x24,0x25,0x26,0x27,0x28,0x2D,0x2E,0x5B,0x5C,0x5D,0x90,0x6F,0xA3,0xA5
    });

    static void SendVk(ushort vk, bool up)
    {
        uint flags = up ? KEYEVENTF_KEYUP : 0;
        if (ExtendedKeys.Contains(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        SendKey(vk, 0, flags);
    }

    /// X keysym names of punctuation. They resolve to the key that types the character
    /// on the target's keyboard layout, plus the Shift/Ctrl/Alt that layout requires,
    /// so "question" types '?' instead of '/' and non-US layouts get the right key.
    static readonly Dictionary<string, char> SymbolKeysyms = new Dictionary<string, char>(StringComparer.OrdinalIgnoreCase) {
        { "period", '.' }, { "comma", ',' }, { "slash", '/' }, { "backslash", '\\' }, { "semicolon", ';' },
        { "apostrophe", '\'' }, { "quote", '\'' }, { "minus", '-' }, { "equal", '=' }, { "bracketleft", '[' },
        { "bracketright", ']' }, { "grave", '`' }, { "exclam", '!' }, { "at", '@' }, { "numbersign", '#' },
        { "dollar", '$' }, { "percent", '%' }, { "asciicircum", '^' }, { "ampersand", '&' }, { "asterisk", '*' },
        { "parenleft", '(' }, { "parenright", ')' }, { "underscore", '_' }, { "plus", '+' }, { "braceleft", '{' },
        { "braceright", '}' }, { "bar", '|' }, { "colon", ':' }, { "quotedbl", '"' }, { "less", '<' },
        { "greater", '>' }, { "question", '?' }, { "asciitilde", '~' },
    };

    /// One resolved chord: virtual keys in press order, or a lone character the layout
    /// cannot produce, which is then sent as Unicode input.
    sealed class ResolvedChord
    {
        public List<ushort> Keys = new List<ushort>();
        public char? Unicode;
    }

    static void AddKey(List<ushort> keys, ushort vk)
    {
        if (!keys.Contains(vk)) keys.Add(vk);
    }

    static ResolvedChord ResolveChord(IntPtr h, string chord)
    {
        List<string> tokens = new List<string>();
        foreach (string raw in chord.Split('+'))
        {
            string token = raw.Trim();
            if (token.Length > 0) tokens.Add(token);
        }
        if (tokens.Count == 0) throw new ToolError("bad_request", "empty key chord");
        IntPtr layout = GetKeyboardLayout(GetWindowThreadProcessId(h, IntPtr.Zero));
        ResolvedChord resolved = new ResolvedChord();
        foreach (string token in tokens)
        {
            if (DeniedKeys.Contains(token))
                throw new ToolError("hard_denied", "the Windows/Meta/Super key ('" + token + "') is hard-denied: it opens Run, Settings and shell surfaces that Computer Use must never drive.");
            ushort vk;
            if (KeyMap.TryGetValue(token, out vk)) { AddKey(resolved.Keys, vk); continue; }
            char c;
            if (!SymbolKeysyms.TryGetValue(token, out c))
            {
                if (token.Length != 1) throw new ToolError("bad_key", "unknown key name '" + token + "'");
                c = token[0];
            }
            short scan = VkKeyScanEx(c, layout);
            if (scan == -1 || (scan & 0xFF) == 0xFF)
            {
                if (tokens.Count == 1) { resolved.Unicode = c; return resolved; }
                throw new ToolError("bad_key", "the target window's keyboard layout has no key for '" + c + "'; use type_text for characters");
            }
            int shift = (scan >> 8) & 0xFF;
            if ((shift & 1) != 0) AddKey(resolved.Keys, 0xA0); // VK_LSHIFT
            if ((shift & 2) != 0) AddKey(resolved.Keys, 0xA2); // VK_LCONTROL
            if ((shift & 4) != 0) AddKey(resolved.Keys, 0xA4); // VK_LMENU
            AddKey(resolved.Keys, (ushort)(scan & 0xFF));
        }
        return resolved;
    }

    void Chord(IntPtr h, string chord, Dictionary<string, object> p)
    {
        ResolvedChord resolved = ResolveChord(h, chord);
        if (resolved.Unicode.HasValue)
        {
            CheckCancel(p);
            AssertForegroundInput(h);
            SendUnicode(resolved.Unicode.Value, false);
            SendUnicode(resolved.Unicode.Value, true);
            return;
        }
        List<ushort> keys = resolved.Keys;
        int pressed = 0;
        try
        {
            for (int i = 0; i < keys.Count; i++)
            {
                CheckCancel(p);
                AssertForegroundInput(h);
                SendVk(keys[i], false); pressed++;
                System.Threading.Thread.Sleep(12);
            }
        }
        finally { for (int i = pressed - 1; i >= 0; i--) SendVk(keys[i], true); }
    }

    /// The Windows/Meta key family is hard-denied: it opens Run, Settings and
    /// shell surfaces that Computer Use must never drive. Enforced in the helper
    /// as well as in the plugin, so a direct protocol call cannot bypass it.
    static readonly HashSet<string> DeniedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
        "win", "win_l", "win_r", "lwin", "rwin", "windows", "windows_l", "windows_r",
        "super", "super_l", "super_r", "meta", "meta_l", "meta_r", "cmd", "command", "os", "os_l", "os_r"
    };

    /// Activation succeeded earlier, but another window took the foreground while the
    /// input was being sent. Distinct from focus_failed, where activation was refused.
    static void AssertForegroundInput(IntPtr h)
    {
        if (GetForegroundWindow() != h)
            throw new ToolError("focus_lost", "the selected window lost the foreground while the input was being sent, so the rest was not sent. " + DescribeForeground());
    }

    // ---- File Explorer location fields ----
    // The address bar of File Explorer and of the Open/Save dialogs runs what it commits:
    // "cmd /c ..." there starts a shell, which would get around the hard deny on the Run
    // dialog and on terminals. The helper lets such a field commit only an absolute path to
    // an existing local folder, in every approval mode. Typing and editing stay free; the
    // commit points are guarded: Return (and a line break in type_text), the go button of the
    // Win32 address band, the query and refresh buttons of the XAML one, and picks from the
    // suggestion and history lists. Opening a file from the file list is not covered here.
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendMessageTimeoutText(IntPtr hwnd, uint msg, IntPtr wParam, StringBuilder lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern bool GetComboBoxInfo(IntPtr combo, ref COMBOBOXINFO info);

    [StructLayout(LayoutKind.Sequential)]
    struct COMBOBOXINFO
    {
        public int cbSize; public RECT rcItem, rcButton; public int stateButton;
        public IntPtr hwndCombo, hwndItem, hwndList;
    }

    const string AddressBandClass = "Address Band Root";

    /// What keys sent to a window reach. All members empty: the XAML focus could not be
    /// read, which is treated as the address box.
    sealed class LocationField
    {
        public IntPtr Edit;            // the edit of a Win32 address band
        public AutomationElement Box;  // the XAML address box of Windows 11 File Explorer
        public AutomationElement Item; // a suggestion of that box that holds the focus
    }

    static List<IntPtr> DescendantsOfClass(IntPtr parent, string cls, int max)
    {
        List<IntPtr> found = new List<IntPtr>();
        EnumChildWindows(parent, delegate(IntPtr child, IntPtr lp)
        {
            if (ClassOf(child) == cls) found.Add(child);
            return found.Count < max;
        }, IntPtr.Zero);
        return found;
    }

    static IntPtr DescendantOfClass(IntPtr parent, string cls)
    {
        List<IntPtr> found = DescendantsOfClass(parent, cls, 1);
        return found.Count > 0 ? found[0] : IntPtr.Zero;
    }
    /// File Explorer windows and the common Open/Save dialogs.
    static bool IsShellBrowser(IntPtr h)
    {
        string cls = ClassOf(h);
        if (cls == "CabinetWClass" || cls == "ExploreWClass") return true;
        return cls == "#32770" && DescendantOfClass(h, "DUIViewWndClassName") != IntPtr.Zero;
    }

    /// Windows that can hold an address bar; every other window skips these checks.
    static bool HasLocationField(IntPtr h)
    {
        return IsShellBrowser(h) || DescendantOfClass(h, AddressBandClass) != IntPtr.Zero;
    }

    /// The Win32 address band that holds hwnd, or zero.
    static IntPtr AddressBandOf(IntPtr hwnd)
    {
        for (int depth = 0; depth < 32 && hwnd != IntPtr.Zero; depth++)
        {
            string cls = ClassOf(hwnd);
            if (cls == AddressBandClass) return hwnd;
            if (cls == "#32769") break; // the desktop window
            hwnd = GetAncestor(hwnd, 1); // GA_PARENT
        }
        return IntPtr.Zero;
    }

    /// The breadcrumb half of the band: its buttons go to folders and never run text.
    static bool InBreadcrumb(IntPtr hwnd, IntPtr band)
    {
        for (int depth = 0; depth < 32 && hwnd != IntPtr.Zero && hwnd != band; depth++)
        {
            if (ClassOf(hwnd) == "Breadcrumb Parent") return true;
            hwnd = GetAncestor(hwnd, 1); // GA_PARENT
        }
        return false;
    }

    /// The band's edit while the address is being edited (it is hidden otherwise), or zero.
    static IntPtr EditingBandEdit(IntPtr band)
    {
        IntPtr edit = DescendantOfClass(band, "Edit");
        return edit != IntPtr.Zero && IsWindowVisible(edit) ? edit : IntPtr.Zero;
    }

    static bool IsXamlHost(IntPtr hwnd)
    {
        string cls = ClassOf(hwnd);
        return cls == "InputSiteWindowClass" || cls.StartsWith("Microsoft.UI.Content.", StringComparison.Ordinal);
    }
    /// The TextBox of the XAML AutoSuggestBox that holds element (the TextBox, its inner text
    /// element or one of its buttons), that box's AutomationId, and the button on the way.
    static AutomationElement SuggestBoxTextOf(AutomationElement element, out string boxId, out AutomationElement button)
    {
        boxId = null;
        button = null;
        TreeWalker walker = TreeWalker.RawViewWalker;
        AutomationElement node = element;
        for (int depth = 0; depth < 4 && node != null; depth++)
        {
            if (node.Current.AutomationId == "TextBox")
            {
                AutomationElement parent = walker.GetParent(node);
                boxId = parent == null ? null : parent.Current.AutomationId;
                return node;
            }
            if (button == null && node.Current.ControlType == ControlType.Button) button = node;
            node = walker.GetParent(node);
        }
        button = null;
        return null;
    }

    /// The item of a XAML suggestion list that holds element, or null.
    static AutomationElement XamlSuggestionItem(AutomationElement element)
    {
        TreeWalker walker = TreeWalker.RawViewWalker;
        AutomationElement node = element;
        for (int depth = 0; depth < 4 && node != null; depth++)
        {
            AutomationElement parent = walker.GetParent(node);
            if (parent != null && parent.Current.AutomationId == "SuggestionsList") return node;
            node = parent;
        }
        return null;
    }

    /// The UI Automation focus when it is in the window's process (throws when unreadable).
    static AutomationElement FocusedElementOf(IntPtr h)
    {
        AutomationElement focused = AutomationElement.FocusedElement;
        object pid = focused == null ? null : focused.GetCurrentPropertyValue(AutomationElement.ProcessIdProperty);
        return pid is int && ProcessIdsOf(h).Contains((int)pid) ? focused : null;
    }
    /// Whether a suggestion item belongs to the search box, whose suggestions run no command.
    /// An item that cannot be placed counts as the address box's.
    static bool IsSearchSuggestion(IntPtr h, AutomationElement item)
    {
        TreeWalker walker = TreeWalker.RawViewWalker;
        AutomationElement node = walker.GetParent(item);
        for (int depth = 0; depth < 8 && node != null; depth++)
        {
            string id = node.Current.AutomationId;
            if (id == "PART_AutoSuggestBox") return false;
            if (id == "FileExplorerSearchBox") return true;
            node = walker.GetParent(node);
        }
        // A windowed popup is a root of its own: the focused box owns the open suggestions.
        AutomationElement focused;
        try { focused = FocusedElementOf(h); }
        catch (Exception) { return false; }
        string box;
        AutomationElement button;
        return focused != null && SuggestBoxTextOf(focused, out box, out button) != null && box == "FileExplorerSearchBox";
    }

    /// The XAML address box of a File Explorer window, or null.
    static AutomationElement XamlAddressBoxOf(IntPtr h)
    {
        Condition suggestBox = new PropertyCondition(AutomationElement.AutomationIdProperty, "PART_AutoSuggestBox");
        Condition textBox = new PropertyCondition(AutomationElement.AutomationIdProperty, "TextBox");
        foreach (IntPtr bridge in DescendantsOfClass(h, "Microsoft.UI.Content.DesktopChildSiteBridge", 8))
        {
            AutomationElement box = AutomationElement.FromHandle(bridge).FindFirst(TreeScope.Descendants, suggestBox);
            AutomationElement text = box == null ? null : box.FindFirst(TreeScope.Children, textBox);
            if (text != null) return text;
        }
        return null;
    }

    /// The suggestion chosen in the open list of the address box: Return submits it.
    static AutomationElement ChosenXamlSuggestion(AutomationElement box)
    {
        AutomationElement suggestBox = TreeWalker.RawViewWalker.GetParent(box);
        AutomationElement list = suggestBox == null ? null : suggestBox.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "SuggestionsList"));
        object pattern;
        if (list == null || list.Current.IsOffscreen || !list.TryGetCurrentPattern(SelectionPattern.Pattern, out pattern)) return null;
        AutomationElement[] chosen = ((SelectionPattern)pattern).Current.GetSelection();
        return chosen.Length > 0 ? chosen[0] : null;
    }
    static IntPtr FocusWindowOf(IntPtr h)
    {
        GUITHREADINFO info = new GUITHREADINFO();
        info.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
        return GetGUIThreadInfo(GetWindowThreadProcessId(h, IntPtr.Zero), ref info) ? info.hwndFocus : IntPtr.Zero;
    }

    /// The address field, or address suggestion, that keys sent to window h reach; null for anything else.
    static LocationField FocusedLocationField(IntPtr h)
    {
        IntPtr focus = FocusWindowOf(h);
        if (focus == IntPtr.Zero) return null;
        IntPtr band = AddressBandOf(focus);
        if (band != IntPtr.Zero)
        {
            IntPtr edit = InBreadcrumb(focus, band) ? IntPtr.Zero : EditingBandEdit(band);
            return edit == IntPtr.Zero ? null : new LocationField { Edit = edit };
        }
        // Windows 11 File Explorer: the XAML island of the header holds the Win32 focus.
        if (ClassOf(focus) != "InputSiteWindowClass" || !IsShellBrowser(h)) return null;
        try
        {
            AutomationElement focused = FocusedElementOf(h);
            if (focused == null) return new LocationField(); // the island has the focus but UI Automation disagrees
            string box;
            AutomationElement button;
            AutomationElement text = SuggestBoxTextOf(focused, out box, out button);
            if (text != null) return box == "PART_AutoSuggestBox" ? new LocationField { Box = text } : null;
            AutomationElement item = XamlSuggestionItem(focused);
            return item != null && !IsSearchSuggestion(h, item) ? new LocationField { Item = item } : null;
        }
        catch (Exception) { return new LocationField(); } // unreadable: treated as the address box
    }

    static string FieldKey(LocationField field)
    {
        if (field == null) return "none";
        if (field.Edit != IntPtr.Zero) return "edit " + field.Edit.ToInt64();
        AutomationElement element = field.Box ?? field.Item;
        if (element == null) return "unknown";
        try { return (field.Box != null ? "box " : "item ") + string.Join(".", Array.ConvertAll(element.GetRuntimeId(), part => part.ToString())); }
        catch (Exception) { return "unknown"; }
    }
    /// The focused field once two reads 80 ms apart agree, so that keys still queued for the
    /// window (a Tab, a dialog mnemonic) are accounted for. Focus that keeps moving is unknown.
    static LocationField SettledLocationField(IntPtr h)
    {
        string key = FieldKey(FocusedLocationField(h));
        for (int i = 0; i < 10; i++)
        {
            Budget.Check();
            System.Threading.Thread.Sleep(80);
            LocationField next = FocusedLocationField(h);
            string nextKey = FieldKey(next);
            if (nextKey == key) return next;
            key = nextKey;
        }
        return new LocationField();
    }

    /// The text in an address field, or null when it cannot be read.
    static string LocationText(LocationField field)
    {
        if (field.Box != null)
        {
            try
            {
                object pattern;
                if (!field.Box.TryGetCurrentPattern(ValuePattern.Pattern, out pattern)) return null;
                return ((ValuePattern)pattern).Current.Value ?? "";
            }
            catch (Exception) { return null; }
        }
        IntPtr length, copied;
        if (SendMessageTimeoutW(field.Edit, 0x000E, IntPtr.Zero, IntPtr.Zero, 0x0002, 300, out length) == IntPtr.Zero) return null; // WM_GETTEXTLENGTH, SMTO_ABORTIFHUNG
        if (length.ToInt64() < 0 || length.ToInt64() > 4096) return null; // no folder path is this long
        StringBuilder text = new StringBuilder((int)length.ToInt64() + 2);
        if (SendMessageTimeoutText(field.Edit, 0x000D, new IntPtr(text.Capacity), text, 0x0002, 300, out copied) == IntPtr.Zero) return null; // WM_GETTEXT
        return text.ToString();
    }

    /// The field's text once two reads 80 ms apart agree, so that characters still queued for
    /// the field are counted; null when it cannot be read or keeps changing.
    static string SettledLocationText(LocationField field)
    {
        string last = LocationText(field);
        for (int i = 0; i < 10 && last != null; i++)
        {
            Budget.Check();
            System.Threading.Thread.Sleep(80);
            string next = LocationText(field);
            if (next == last) return next;
            last = next;
        }
        return null;
    }
    /// The only text an address bar may commit: an absolute path to an existing local folder.
    /// Environment variables are expanded. Network paths, shell: and file: locations, relative
    /// paths, streams and path parts that Windows would trim (such as "..") are refused.
    static bool IsFolderLocation(string text)
    {
        if (text == null) return false;
        string trimmed = text.Trim(' ');
        if (trimmed.Length == 0 || trimmed.Length > 1024) return false;
        foreach (char c in trimmed)
            if (char.IsControl(c) || "\"<>|*?".IndexOf(c) >= 0) return false;
        string path;
        try { path = Environment.ExpandEnvironmentVariables(trimmed); }
        catch (Exception) { return false; }
        if (path.IndexOf('%') >= 0 || !IsAbsoluteLocal(path) || path.IndexOf(':', 2) >= 0) return false;
        foreach (string part in path.Substring(3).Split('\\', '/'))
            if (part.Length > 0 && part != "." && (part.EndsWith(".") || part.EndsWith(" "))) return false;
        try { return Directory.Exists(path); }
        catch (Exception) { return false; }
    }

    static ToolError LocationDenied(string what, string text)
    {
        string commits = text == null ? "what it would commit could not be read"
            : "it would commit \"" + Trim(text.Replace('\r', ' ').Replace('\n', ' '), 120) + "\"";
        return new ToolError("hard_denied", what + " was refused: this address bar (File Explorer or an Open/Save dialog) runs what it commits as a command,"
            + " so it may only commit an absolute path to an existing local folder, and " + commits
            + ". Type a folder path such as C:\\Users and press Return, or start programs with launch_app.");
    }

    static ToolError TypedBreakDenied(int typed)
    {
        return new ToolError("hard_denied", "type_text was refused at a line break: the focus is in an address bar (File Explorer or an Open/Save dialog),"
            + " which runs what it commits as a command. " + (typed == 0 ? "Nothing was typed. "
                : "The " + typed + " characters before the line break were typed; the line break and the rest were not. ")
            + "Type the folder path without a line break, then press Return with press_key; the address bar commits only an absolute path to an existing local folder.");
    }

    static void AssertFolderItem(AutomationElement item, string what)
    {
        string text = item.Current.Name;
        if (!IsFolderLocation(text)) throw LocationDenied(what, string.IsNullOrEmpty(text) ? null : text);
    }
    /// The text of a field about to be committed must be empty or a folder, and so must the
    /// suggestion chosen in its open list.
    static void AssertFolderField(LocationField field, string what)
    {
        string text = SettledLocationText(field);
        if (text == null) throw LocationDenied(what, null);
        if (text.Trim(' ').Length > 0 && !IsFolderLocation(text)) throw LocationDenied(what, text);
        if (field.Box == null) return;
        AutomationElement chosen;
        try { chosen = ChosenXamlSuggestion(field.Box); }
        catch (ElementNotAvailableException) { chosen = null; } // the list closed meanwhile
        if (chosen != null) AssertFolderItem(chosen, what);
    }

    /// Before a key that commits: the focused address field, or suggestion, must hold a folder.
    static void AssertLocationCommit(IntPtr h, string what)
    {
        try
        {
            LocationField field = SettledLocationField(h);
            if (field == null) return;
            if (field.Item != null) AssertFolderItem(field.Item, what);
            else if (field.Edit != IntPtr.Zero || field.Box != null) AssertFolderField(field, what);
            else throw LocationDenied(what, null);
        }
        catch (ToolError) { throw; }
        catch (Exception) { throw LocationDenied(what, null); }
    }

    /// Enter in any chord, and Ctrl+M or Ctrl+J, which type a line break.
    static bool IsCommitChord(IntPtr h, string chord)
    {
        ResolvedChord resolved = ResolveChord(h, chord);
        if (resolved.Unicode.HasValue) return resolved.Unicode.Value == '\r' || resolved.Unicode.Value == '\n';
        List<ushort> keys = resolved.Keys;
        if (keys.Contains(0x0D)) return true; // VK_RETURN
        return (keys.Contains(0xA2) || keys.Contains(0xA3)) && (keys.Contains(0x4D) || keys.Contains(0x4A)); // Ctrl with M or J
    }

    /// A pick from the band's autocomplete or history dropdown must name a folder.
    static void AssertDropdownPick(AutomationElement element, string what)
    {
        TreeWalker walker = TreeWalker.RawViewWalker;
        AutomationElement node = element;
        for (int depth = 0; depth < 4 && node != null; depth++)
        {
            ControlType type = node.Current.ControlType;
            if (type == ControlType.ScrollBar) return; // scrolling the list picks nothing
            if (type == ControlType.ListItem || type == ControlType.DataItem) { AssertFolderItem(node, what); return; }
            node = walker.GetParent(node);
        }
        throw LocationDenied(what, null);
    }
    /// Whether an open dropdown belongs to an address band of window h.
    static bool OwnsDropdown(IntPtr h, IntPtr root, string rootClass)
    {
        if (rootClass == "ComboLBox")
        {
            foreach (IntPtr band in DescendantsOfClass(h, AddressBandClass, 4))
            {
                IntPtr edit = DescendantOfClass(band, "Edit");
                COMBOBOXINFO info = new COMBOBOXINFO();
                info.cbSize = Marshal.SizeOf(typeof(COMBOBOXINFO));
                if (edit != IntPtr.Zero && GetComboBoxInfo(GetAncestor(edit, 1), ref info) && info.hwndList == root) return true;
            }
        }
        // The autocomplete list, and a history list that cannot be matched, follow the focus.
        LocationField field = FocusedLocationField(h);
        return field != null && field.Edit != IntPtr.Zero;
    }

    static void AssertXamlTarget(IntPtr h, AutomationElement element, string what)
    {
        AutomationElement item = XamlSuggestionItem(element);
        if (item != null)
        {
            if (!IsSearchSuggestion(h, item)) AssertFolderItem(item, what);
            return;
        }
        string box;
        AutomationElement button;
        AutomationElement text = SuggestBoxTextOf(element, out box, out button);
        if (text != null)
        {
            // A query (go) button of the address box submits it; its delete button only clears it.
            if (box == "PART_AutoSuggestBox" && button != null && button.Current.AutomationId != "DeleteButton")
                AssertFolderField(new LocationField { Box = text }, what);
            return;
        }
        AutomationElement node = element;
        for (int depth = 0; depth < 2 && node != null; depth++)
        {
            if (node.Current.AutomationId == "refreshButton")
            {
                // The refresh button beside the address box, in case it submits an edited address.
                AutomationElement address = XamlAddressBoxOf(h);
                if (address != null) AssertFolderField(new LocationField { Box = address }, what);
                return;
            }
            node = TreeWalker.RawViewWalker.GetParent(node);
        }
    }
    static IntPtr NativeWindowOf(AutomationElement element)
    {
        TreeWalker walker = TreeWalker.RawViewWalker;
        AutomationElement node = element;
        for (int depth = 0; depth < 24 && node != null; depth++)
        {
            int handle = node.Current.NativeWindowHandle;
            if (handle != 0) return new IntPtr(handle);
            node = walker.GetParent(node);
        }
        return IntPtr.Zero;
    }

    /// Refuses an element action or a click that would commit an address bar, or pick one of
    /// its suggestion or history entries, holding anything but an existing local folder.
    /// hit is the native window under the pointer, or zero for an element action.
    static void AssertLocationTarget(IntPtr h, AutomationElement element, IntPtr hit, string what)
    {
        try
        {
            if (hit == IntPtr.Zero && element != null) hit = NativeWindowOf(element);
            IntPtr band = hit == IntPtr.Zero ? IntPtr.Zero : AddressBandOf(hit);
            if (band != IntPtr.Zero)
            {
                // Beside the breadcrumb, the band's toolbar holds the go/refresh button,
                // which commits the edit while the address is being edited.
                if (ClassOf(hit) != "ToolbarWindow32" || InBreadcrumb(hit, band)) return;
                IntPtr edit = EditingBandEdit(band);
                if (edit != IntPtr.Zero) AssertFolderField(new LocationField { Edit = edit }, what);
                return;
            }
            IntPtr root = hit == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hit, 2); // GA_ROOT
            string rootClass = root == IntPtr.Zero ? "" : ClassOf(root);
            if (rootClass == "ComboLBox" || rootClass == "Auto-Suggest Dropdown")
            {
                if (OwnsDropdown(h, root, rootClass)) AssertDropdownPick(element, what);
                return;
            }
            if (element != null && (hit == IntPtr.Zero || IsXamlHost(hit) || IsXamlHost(root)) && IsShellBrowser(h))
                AssertXamlTarget(h, element, what);
        }
        catch (ToolError) { throw; }
        catch (ElementNotAvailableException) { throw new ToolError("stale_snapshot", "the element is no longer available; observe the window again"); }
        catch (Exception) { throw LocationDenied(what, null); }
    }
    /// AssertLocationTarget for a screen point: judges the window and element under it.
    static void AssertLocationClick(IntPtr h, POINT point, string what)
    {
        IntPtr hit;
        try { hit = WindowFromPhysicalPoint(point); }
        catch (EntryPointNotFoundException) { hit = WindowFromPoint(point); }
        if (hit == IntPtr.Zero) return;
        IntPtr root = GetAncestor(hit, 2); // GA_ROOT
        string rootClass = ClassOf(root);
        AutomationElement element = null;
        if (rootClass == "ComboLBox" || rootClass == "Auto-Suggest Dropdown" || IsXamlHost(hit) || IsXamlHost(root))
        {
            try
            {
                element = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
                object pid = element == null ? null : element.GetCurrentPropertyValue(AutomationElement.ProcessIdProperty);
                if (!(pid is int) || !ProcessIdsOf(h).Contains((int)pid)) element = null;
            }
            catch (Exception) { element = null; }
            // An unreadable suggestion popup could be offering a command.
            if (element == null && rootClass == "Microsoft.UI.Content.PopupWindowSiteBridge" && IsShellBrowser(h))
                throw LocationDenied(what, null);
        }
        AssertLocationTarget(h, element, hit, what);
    }

    public Dictionary<string, object> TypeText(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        string text = Json.GetString(p, "text");
        if (text == null) throw new ToolError("bad_request", "type_text requires 'text'");
        AssertInputTarget(h);
        bool changed = Activate(h);
        ResolveWindow(p);
        // A line break commits an address bar: refuse it there before any key is sent.
        bool location = text.IndexOf('\n') >= 0 && HasLocationField(h);
        if (location && SettledLocationField(h) != null) throw TypedBreakDenied(0);
        EnsureOverlay(8000);
        for (int i = 0; i < text.Length; i++)
        {
            CheckCancel(p);
            AssertForegroundInput(h);
            char c = text[i];
            if (c == '\n')
            {
                // The keys before it (a Tab, a dialog mnemonic) may have moved the focus there.
                if (location && i > 0 && SettledLocationField(h) != null) throw TypedBreakDenied(i);
                SendVk(0x0D, false); SendVk(0x0D, true);
                continue;
            }
            if (c == '\t') { SendVk(0x09, false); SendVk(0x09, true); continue; }
            if (c == '\r') continue;
            SendUnicode(c, false);
            SendUnicode(c, true);
            if ((i & 15) == 0) System.Threading.Thread.Sleep(4);
        }
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["typed"] = (long)text.Length;
        return Dispatched(r, true, changed);
    }

    public Dictionary<string, object> Scroll(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        // Validation first: an invalid call must not activate a window or move the pointer.
        int wheelV, wheelH;
        bool lines = Json.Get(p, "deltaLinesX") != null || Json.Get(p, "deltaLinesY") != null;
        if (lines) LineWheelData(p, out wheelH, out wheelV);
        else
        {
            double scrollY = Json.GetDouble(p, "scrollY", 0);
            double scrollX = Json.GetDouble(p, "scrollX", 0);
            if (Math.Abs(scrollX) < 0.0001 && Math.Abs(scrollY) < 0.0001)
                throw new ToolError("bad_request", "scroll requires a non-zero scrollX or scrollY");
            // WHEEL: positive rotates away from the user (content moves up), so scrollY > 0
            // (scroll down) is negative. HWHEEL: positive tilts right, so scrollX > 0 stays positive.
            wheelV = (int)(-scrollY * 120);
            wheelH = (int)(scrollX * 120);
        }
        AssertInputTarget(h);
        ResolvePoint(h, p, "x", "y");
        bool changed = Activate(h);
        ResolveWindow(p);
        PointerTarget target = ResolvePoint(h, p, "x", "y");
        EnsureOverlay(8000);
        CheckCancel(p);
        MovePointer(target.Surface, target.Point, "pointer_intercepted_by_foreign_window");
        Hold(40, p);
        AssertPointerReady(h, target);
        if (wheelV != 0) SendMouseData(MOUSEEVENTF_WHEEL, wheelV);
        if (wheelH != 0) SendMouseData(MOUSEEVENTF_HWHEEL, wheelH);
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["scrolled"] = true;
        r["screenX"] = target.Point.X; r["screenY"] = target.Point.Y;
        r["wheel"] = new int[] { wheelH, wheelV };
        return Dispatched(r, true, changed);
    }

    const uint SPI_GETWHEELSCROLLLINES = 0x0068, SPI_GETWHEELSCROLLCHARS = 0x006C, WHEEL_PAGESCROLL = 0xFFFFFFFF;

    /// DSH CUA line deltas: integers -10..10, positive reveals content above or to the
    /// left. One wheel notch scrolls the user's "lines per notch" setting, so a line is
    /// 120 / setting wheel units. A page-scroll or zero setting has no line unit.
    static void LineWheelData(Dictionary<string, object> p, out int horizontal, out int vertical)
    {
        double x = Json.GetDouble(p, "deltaLinesX", 0), y = Json.GetDouble(p, "deltaLinesY", 0);
        if (Math.Truncate(x) != x || Math.Truncate(y) != y || Math.Abs(x) > 10 || Math.Abs(y) > 10 || (x == 0 && y == 0))
            throw new ToolError("bad_request", "deltaLinesX and deltaLinesY must be integers from -10 to 10, at least one of them nonzero");
        horizontal = vertical = 0;
        if (y != 0) vertical = WheelUnits(SPI_GETWHEELSCROLLLINES, "lines", y);
        // HWHEEL positive scrolls right, which reveals content to the right: invert it.
        if (x != 0) horizontal = WheelUnits(SPI_GETWHEELSCROLLCHARS, "characters", -x);
    }

    static int WheelUnits(uint setting, string what, double delta)
    {
        uint perNotch = 0;
        if (!SystemParametersInfoRef(setting, 0, ref perNotch, 0) || perNotch == 0 || perNotch == WHEEL_PAGESCROLL)
            throw new ToolError("UNSUPPORTED", "the Windows wheel setting scrolls by page or by zero " + what + ", so line deltas have no meaning; use the scroll tool's scrollX / scrollY notches");
        int units = (int)Math.Round(delta * 120.0 / perNotch);
        return units != 0 ? units : (delta > 0 ? 1 : -1);
    }

    public Dictionary<string, object> Drag(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        if (!Json.GetBool(p, "useSystemInput", Json.GetBool(p, "useSystemPointer", true)))
            throw new ToolError("ACCESSIBILITY_DRAG_UNAVAILABLE", "Windows UI Automation has no generic drag action; request the system pointer");
        List<ushort> modifiers = Modifiers(p);
        AssertInputTarget(h);
        ResolvePoint(h, p, "from_x", "from_y");
        ResolvePoint(h, p, "to_x", "to_y");
        bool changed = Activate(h);
        ResolveWindow(p);
        PointerTarget from = ResolvePoint(h, p, "from_x", "from_y");
        PointerTarget to = ResolvePoint(h, p, "to_x", "to_y");
        if (from.Surface != to.Surface) throw new ToolError("bad_request", "drag endpoints must be in one window");
        // Releasing the button over a history or suggestion entry picks it.
        if (HasLocationField(h))
        {
            AssertLocationClick(h, from.Point, "This drag");
            AssertLocationClick(h, to.Point, "This drag");
        }
        const string intercepted = "drag_intercepted_by_foreign_window";
        EnsureOverlay(8000);
        CheckCancel(p);
        MovePointer(from.Surface, from.Point, intercepted);
        Hold(60, p);
        AssertPointOwner(from.Surface, from.Point, intercepted);
        AssertPointerReady(h, from);
        if (IsDown(1)) throw new ToolError("input_busy", "the left button is already held");
        bool pressedButton = false;
        List<ushort> pressed = new List<ushort>();
        try
        {
            foreach (ushort key in modifiers)
                if (!IsDown(key)) { SendVk(key, false); pressed.Add(key); }
            SendMouse(MOUSEEVENTF_LEFTDOWN);
            pressedButton = true;
            Hold(80, p);
            const int steps = 16;
            for (int i = 1; i <= steps; i++)
            {
                CheckCancel(p);
                AssertForegroundInput(h);
                POINT point = new POINT {
                    X = from.Point.X + (to.Point.X - from.Point.X) * i / steps,
                    Y = from.Point.Y + (to.Point.Y - from.Point.Y) * i / steps
                };
                MovePointer(from.Surface, point, intercepted);
                Hold(18, p);
            }
            Hold(90, p);
            CheckCancel(p);
            AssertPointOwner(to.Surface, to.Point, intercepted);
            AssertPointerReady(h, to);
        }
        finally
        {
            if (pressedButton)
            {
                ReleaseMouse(MOUSEEVENTF_LEFTUP, 1);
            }
            ReleaseModifiers(pressed);
        }

        Dictionary<string, object> r = new Dictionary<string, object>();
        r["dragged"] = true;
        r["from"] = new int[] { from.Point.X, from.Point.Y };
        r["to"] = new int[] { to.Point.X, to.Point.Y };
        return Dispatched(r, true, changed);
    }

    public Dictionary<string, object> SetValue(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        EnsureOverlay(8000);
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        long elementIndex = Json.GetLong(p, "element_index", -1);
        if (elementIndex < 0) throw new ToolError("bad_request", "set_value requires 'element_index'");
        string value = Json.GetString(p, "value");
        if (value == null) throw new ToolError("bad_request", "set_value requires 'value'");
        AssertInputTarget(h);
        AutomationElement el = ElementAt(h, elementIndex);
        object pattern;
        if (el.TryGetCurrentPattern(ValuePattern.Pattern, out pattern))
        {
            ValuePattern setter = (ValuePattern)pattern;
            if (setter.Current.IsReadOnly)
                throw new ToolError("pattern_unavailable", "element [" + elementIndex + "] has a read-only value");
            setter.SetValue(value);
        }
        else if (el.TryGetCurrentPattern(RangeValuePattern.Pattern, out pattern))
        {
            // Sliders, spinners and progress-like controls take a number within their range.
            RangeValuePattern range = (RangeValuePattern)pattern;
            double number;
            if (!double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out number)
                || double.IsNaN(number) || double.IsInfinity(number))
                throw new ToolError("bad_request", "element [" + elementIndex + "] is a range control and needs a finite number");
            if (range.Current.IsReadOnly || number < range.Current.Minimum || number > range.Current.Maximum)
                throw new ToolError("pattern_unavailable", "element [" + elementIndex + "] accepts values from " + range.Current.Minimum + " to " + range.Current.Maximum);
            range.SetValue(number);
        }
        else throw new ToolError("pattern_unavailable", "element [" + elementIndex + "] does not expose the Value or RangeValue pattern; use click + type_text instead");
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["valueSet"] = true;
        r["element_index"] = elementIndex;
        return Dispatched(r, true, false);
    }

    public Dictionary<string, object> PerformSecondaryAction(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        EnsureOverlay(8000);
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        long elementIndex = Json.GetLong(p, "element_index", -1);
        string action = Json.GetString(p, "action");
        if (elementIndex < 0 || string.IsNullOrEmpty(action))
            throw new ToolError("bad_request", "perform_secondary_action requires 'element_index' and 'action'");
        AssertInputTarget(h);
        AutomationElement el = ElementAt(h, elementIndex);
        string a = action.Trim().ToLowerInvariant();
        if (!a.StartsWith("scroll") && HasLocationField(h)) AssertLocationTarget(h, el, IntPtr.Zero, "The " + action + " action");
        object pattern;

        if ((a == "raise" || a == "focus") && el.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
        { ((InvokePattern)pattern).Invoke(); }
        else if (a == "raise" || a == "focus") { try { el.SetFocus(); } catch (Exception ex) { throw new ToolError("action_failed", ex.Message); } }
        else if ((a == "invoke" || a == "press") && el.TryGetCurrentPattern(InvokePattern.Pattern, out pattern))
        { ((InvokePattern)pattern).Invoke(); }
        else if ((a == "expand" || a == "collapse") && el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out pattern))
        {
            ExpandCollapsePattern ec = (ExpandCollapsePattern)pattern;
            if (a == "expand") ec.Expand(); else ec.Collapse();
        }
        else if ((a == "toggle") && el.TryGetCurrentPattern(TogglePattern.Pattern, out pattern))
        { ((TogglePattern)pattern).Toggle(); }
        else if ((a == "select" || a == "selectitem") && el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern))
        { ((SelectionItemPattern)pattern).Select(); }
        else if (a.StartsWith("scroll") && el.TryGetCurrentPattern(ScrollPattern.Pattern, out pattern))
        {
            ScrollPattern sp = (ScrollPattern)pattern;
            if (a.Contains("up")) sp.ScrollVertical(ScrollAmount.SmallDecrement);
            else if (a.Contains("down")) sp.ScrollVertical(ScrollAmount.SmallIncrement);
            else if (a.Contains("left")) sp.ScrollHorizontal(ScrollAmount.SmallDecrement);
            else if (a.Contains("right")) sp.ScrollHorizontal(ScrollAmount.SmallIncrement);
            else throw new ToolError("bad_action", "unsupported scroll direction in '" + action + "'");
        }
        else
        {
            throw new ToolError("action_unavailable", "element [" + elementIndex + "] does not expose action '" + action + "'");
        }

        Dictionary<string, object> r = new Dictionary<string, object>();
        r["performed"] = action;
        r["element_index"] = elementIndex;
        return Dispatched(r, true, false);
    }

    // ---- DSH CUA Pattern.Action operations ----
    // Names follow the DSH Windows provider: "<Pattern>.<Method>", case-sensitive.
    // The table holds the operations this helper performs; query methods are not actions.
    sealed class PatternOperation
    {
        public AutomationPattern Pattern;
        public string Name;
        public string Argument; // null, "string", "number", "scrollAmount", "scrollPair", "percentPair", "visualState", "point", "size"
    }

    static readonly PatternOperation[] PatternOperations = {
        Op(InvokePattern.Pattern, "Invoke.Invoke", null),
        Op(TogglePattern.Pattern, "Toggle.Toggle", null),
        Op(SelectionItemPattern.Pattern, "SelectionItem.Select", null),
        Op(SelectionItemPattern.Pattern, "SelectionItem.AddToSelection", null),
        Op(SelectionItemPattern.Pattern, "SelectionItem.RemoveFromSelection", null),
        Op(ExpandCollapsePattern.Pattern, "ExpandCollapse.Expand", null),
        Op(ExpandCollapsePattern.Pattern, "ExpandCollapse.Collapse", null),
        Op(ScrollItemPattern.Pattern, "ScrollItem.ScrollIntoView", null),
        Op(ValuePattern.Pattern, "Value.SetValue", "string"),
        Op(RangeValuePattern.Pattern, "RangeValue.SetValue", "number"),
        Op(ScrollPattern.Pattern, "Scroll.Scroll", "scrollPair"),
        Op(ScrollPattern.Pattern, "Scroll.ScrollHorizontal", "scrollAmount"),
        Op(ScrollPattern.Pattern, "Scroll.ScrollVertical", "scrollAmount"),
        Op(ScrollPattern.Pattern, "Scroll.SetScrollPercent", "percentPair"),
        Op(TransformPattern.Pattern, "Transform.Move", "point"),
        Op(TransformPattern.Pattern, "Transform.Resize", "size"),
        Op(WindowPattern.Pattern, "Window.SetWindowVisualState", "visualState"),
    };

    static PatternOperation Op(AutomationPattern pattern, string name, string argument)
    {
        return new PatternOperation { Pattern = pattern, Name = name, Argument = argument };
    }

    static PatternOperation FindOperation(string name)
    {
        foreach (PatternOperation op in PatternOperations) if (op.Name == name) return op;
        return null;
    }

    public Dictionary<string, object> ListActions(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        long elementIndex = Json.GetLong(p, "element_index", -1);
        if (elementIndex < 0) throw new ToolError("bad_request", "list_actions requires 'element_index'");
        AutomationElement el = ElementAt(h, elementIndex);
        HashSet<int> supported = new HashSet<int>();
        try { foreach (AutomationPattern pattern in el.GetSupportedPatterns()) supported.Add(pattern.Id); }
        catch (ElementNotAvailableException) { throw new ToolError("stale_snapshot", "element [" + elementIndex + "] is no longer available; observe the window again"); }
        List<object> names = new List<object>();
        foreach (PatternOperation op in PatternOperations) if (supported.Contains(op.Pattern.Id)) names.Add(op.Name);
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["actions"] = names;
        r["element_index"] = elementIndex;
        return r;
    }

    public Dictionary<string, object> PerformAction(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        long elementIndex = Json.GetLong(p, "element_index", -1);
        string name = Json.GetString(p, "action");
        if (elementIndex < 0 || string.IsNullOrEmpty(name)) throw new ToolError("bad_request", "perform_action requires 'element_index' and 'action'");
        PatternOperation op = FindOperation(name);
        if (op == null) throw new ToolError("bad_action", "unknown action '" + name + "'; use a Pattern.Action name from listActions, such as Invoke.Invoke");
        object argument = Json.Get(p, "argument");
        AssertInputTarget(h);
        AutomationElement el = ElementAt(h, elementIndex);
        object pattern;
        if (!el.TryGetCurrentPattern(op.Pattern, out pattern))
            throw new ToolError("action_unavailable", "element [" + elementIndex + "] does not expose " + name);
        bool picks = name.StartsWith("Invoke.") || name.StartsWith("Toggle.") || name.StartsWith("SelectionItem.") || name.StartsWith("ExpandCollapse.");
        if (picks && HasLocationField(h)) AssertLocationTarget(h, el, IntPtr.Zero, name);
        EnsureOverlay(8000);
        CheckCancel(p);
        try { RunOperation(op, pattern, argument); }
        catch (ArgumentException ex) { throw new ToolError("bad_request", "the control rejected the argument for " + name + ": " + ex.Message); }
        catch (ElementNotEnabledException) { throw new ToolError("action_failed", "element [" + elementIndex + "] is disabled"); }
        catch (InvalidOperationException ex) { throw new ToolError("action_failed", "the control could not complete " + name + " in its current state (" + ex.Message + "); observe it again before further input"); }
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["performed"] = name;
        r["element_index"] = elementIndex;
        return Dispatched(r, true, false);
    }

    /// The element's default action without pointer input: Invoke, else select, else toggle.
    public Dictionary<string, object> InvokeElement(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        long elementIndex = Json.GetLong(p, "element_index", -1);
        if (elementIndex < 0) throw new ToolError("bad_request", "invoke_element requires 'element_index'");
        AssertInputTarget(h);
        AutomationElement el = ElementAt(h, elementIndex);
        if (HasLocationField(h)) AssertLocationTarget(h, el, IntPtr.Zero, "Invoking element [" + elementIndex + "]");
        EnsureOverlay(8000);
        CheckCancel(p);
        object pattern;
        string performed = null;
        if (el.TryGetCurrentPattern(InvokePattern.Pattern, out pattern)) { ((InvokePattern)pattern).Invoke(); performed = "Invoke.Invoke"; }
        else if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern)) { ((SelectionItemPattern)pattern).Select(); performed = "SelectionItem.Select"; }
        else if (el.TryGetCurrentPattern(TogglePattern.Pattern, out pattern)) { ((TogglePattern)pattern).Toggle(); performed = "Toggle.Toggle"; }
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["element_index"] = elementIndex;
        if (performed != null) r["performed"] = performed;
        return Dispatched(r, performed != null, false);
    }

    static void RunOperation(PatternOperation op, object pattern, object argument)
    {
        switch (op.Name)
        {
            case "Invoke.Invoke": ((InvokePattern)pattern).Invoke(); return;
            case "Toggle.Toggle": ((TogglePattern)pattern).Toggle(); return;
            case "SelectionItem.Select": ((SelectionItemPattern)pattern).Select(); return;
            case "SelectionItem.AddToSelection": ((SelectionItemPattern)pattern).AddToSelection(); return;
            case "SelectionItem.RemoveFromSelection": ((SelectionItemPattern)pattern).RemoveFromSelection(); return;
            case "ExpandCollapse.Expand": ((ExpandCollapsePattern)pattern).Expand(); return;
            case "ExpandCollapse.Collapse": ((ExpandCollapsePattern)pattern).Collapse(); return;
            case "ScrollItem.ScrollIntoView": ((ScrollItemPattern)pattern).ScrollIntoView(); return;
            case "Value.SetValue":
                if (!(argument is string)) throw new ArgumentException("pass a string");
                if (((ValuePattern)pattern).Current.IsReadOnly) throw new InvalidOperationException("the value is read-only");
                ((ValuePattern)pattern).SetValue((string)argument);
                return;
            case "RangeValue.SetValue": ((RangeValuePattern)pattern).SetValue(FiniteArgument(argument, "pass a finite number")); return;
            case "Scroll.Scroll":
            {
                Dictionary<string, object> pair = ObjectArgument(argument, "horizontalAmount", "verticalAmount");
                ((ScrollPattern)pattern).Scroll(ScrollAmountOf(pair["horizontalAmount"]), ScrollAmountOf(pair["verticalAmount"]));
                return;
            }
            case "Scroll.ScrollHorizontal": ((ScrollPattern)pattern).ScrollHorizontal(ScrollAmountOf(argument)); return;
            case "Scroll.ScrollVertical": ((ScrollPattern)pattern).ScrollVertical(ScrollAmountOf(argument)); return;
            case "Scroll.SetScrollPercent":
            {
                Dictionary<string, object> pair = ObjectArgument(argument, "horizontalPercent", "verticalPercent");
                ((ScrollPattern)pattern).SetScrollPercent(PercentOf(pair["horizontalPercent"]), PercentOf(pair["verticalPercent"]));
                return;
            }
            case "Transform.Move":
            {
                Dictionary<string, object> point = ObjectArgument(argument, "x", "y");
                ((TransformPattern)pattern).Move(FiniteArgument(point["x"], "x must be finite"), FiniteArgument(point["y"], "y must be finite"));
                return;
            }
            case "Transform.Resize":
            {
                Dictionary<string, object> size = ObjectArgument(argument, "width", "height");
                double width = FiniteArgument(size["width"], "width must be finite"), height = FiniteArgument(size["height"], "height must be finite");
                if (width <= 0 || height <= 0) throw new ArgumentException("width and height must be positive");
                ((TransformPattern)pattern).Resize(width, height);
                return;
            }
            case "Window.SetWindowVisualState":
            {
                string state = argument as string;
                WindowVisualState visual;
                if (state == "Normal") visual = WindowVisualState.Normal;
                else if (state == "Maximized") visual = WindowVisualState.Maximized;
                else if (state == "Minimized") visual = WindowVisualState.Minimized;
                else throw new ArgumentException("pass Normal, Maximized or Minimized");
                ((WindowPattern)pattern).SetWindowVisualState(visual);
                return;
            }
        }
        throw new ArgumentException("unsupported action");
    }

    static double FiniteArgument(object value, string message)
    {
        if (!(value is double || value is long || value is int)) throw new ArgumentException(message);
        double number = Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        if (double.IsNaN(number) || double.IsInfinity(number)) throw new ArgumentException(message);
        return number;
    }

    static double PercentOf(object value)
    {
        double number = FiniteArgument(value, "pass a scroll percentage from 0 to 100, or -1 to leave that axis unchanged");
        if (number != ScrollPattern.NoScroll && (number < 0 || number > 100))
            throw new ArgumentException("pass a scroll percentage from 0 to 100, or -1 to leave that axis unchanged");
        return number;
    }

    static ScrollAmount ScrollAmountOf(object value)
    {
        switch (value as string)
        {
            case "LargeDecrement": return ScrollAmount.LargeDecrement;
            case "SmallDecrement": return ScrollAmount.SmallDecrement;
            case "NoAmount": return ScrollAmount.NoAmount;
            case "LargeIncrement": return ScrollAmount.LargeIncrement;
            case "SmallIncrement": return ScrollAmount.SmallIncrement;
        }
        throw new ArgumentException("pass LargeDecrement, SmallDecrement, NoAmount, LargeIncrement or SmallIncrement");
    }

    static Dictionary<string, object> ObjectArgument(object value, string first, string second)
    {
        Dictionary<string, object> map = value as Dictionary<string, object>;
        if (map == null || map.Count != 2 || !map.ContainsKey(first) || !map.ContainsKey(second))
            throw new ArgumentException("pass an object with exactly " + first + " and " + second);
        return map;
    }

    // ---- element queries: approval labels and search ----
    static readonly HashSet<string> ActionableRoles = new HashSet<string>(StringComparer.Ordinal) {
        "Button", "SplitButton", "MenuItem", "Hyperlink", "ListItem", "TreeItem", "TabItem", "CheckBox",
        "RadioButton", "ComboBox", "DataItem", "HeaderItem",
    };

    static bool Actionable(ElementFacts facts)
    {
        return facts.Actions.Contains("Invoke") || facts.Actions.Contains("Toggle") || facts.Actions.Contains("Select")
            || facts.Actions.Contains("ExpandCollapse") || ActionableRoles.Contains(facts.Role);
    }

    static string LabelOf(ElementFacts facts)
    {
        return facts.Role + (facts.Name.Length > 0 ? " \"" + Trim(facts.Name, 120) + "\"" : "");
    }

    static HashSet<int> ProcessIdsOf(IntPtr h)
    {
        WindowApp app = AppOfWindow(h);
        HashSet<int> pids = new HashSet<int> { (int)app.Owner.Pid };
        if (app.Hosted != null) pids.Add((int)app.Hosted.Pid);
        return pids;
    }

    static ElementFacts CachedFacts(AutomationElement element)
    {
        return FactsFromCache(element.GetUpdatedCache(WalkCache()));
    }

    /// Ancestor-or-self chain (deepest first) for an element, up to the window root.
    static List<ElementFacts> ChainFrom(AutomationElement element, IntPtr root)
    {
        List<ElementFacts> chain = new List<ElementFacts>();
        TreeWalker walker = TreeWalker.ControlViewWalker;
        AutomationElement node = element;
        for (int depth = 0; depth < 12 && node != null; depth++)
        {
            AutomationElement cached;
            try { cached = node.GetUpdatedCache(WalkCache()); }
            catch (Exception) { break; } // the element vanished; keep what was read
            chain.Add(FactsFromCache(cached));
            object handle = cached.GetCachedPropertyValue(AutomationElement.NativeWindowHandleProperty);
            if (handle is int && new IntPtr((int)handle) == root) break;
            try { node = walker.GetParent(node); }
            catch (Exception) { break; } // parent unavailable; the chain ends here
        }
        return chain;
    }

    /// Descend the window's own subtree to the point, choosing the smallest containing
    /// child at each level. Works while other windows still cover the target.
    static List<ElementFacts> DescendTo(IntPtr surface, System.Windows.Point point)
    {
        List<ElementFacts> chain = new List<ElementFacts>();
        AutomationElement node;
        try { node = AutomationElement.FromHandle(surface); }
        catch (Exception) { return chain; } // no UIA provider: no labels
        int visited = 0;
        for (int depth = 0; depth < 48 && node != null && visited < 3000; depth++)
        {
            Budget.Check();
            AutomationElementCollection kids;
            try { using (WalkCache().Activate()) kids = node.FindAll(TreeScope.Children, Condition.TrueCondition); }
            catch (Exception) { break; } // the subtree vanished mid-read
            AutomationElement best = null;
            ElementFacts bestFacts = null;
            double bestArea = double.MaxValue;
            foreach (AutomationElement k in kids)
            {
                visited++;
                ElementFacts f;
                try
                {
                    if (Cached(k, AutomationElement.IsOffscreenProperty) as bool? == true) continue;
                    f = FactsFromCache(k);
                }
                catch (Exception) { continue; } // an unreadable sibling cannot be the hit
                if (f.Bounds.IsEmpty || !f.Bounds.Contains(point)) continue;
                double area = f.Bounds.Width * f.Bounds.Height;
                if (area <= bestArea) { best = k; bestFacts = f; bestArea = area; }
            }
            if (best == null) break;
            chain.Insert(0, bestFacts);
            node = best;
        }
        return chain;
    }

    /// UI Automation reports every element of a minimized window as offscreen, so a
    /// search or hit test there would quietly find nothing.
    static void AssertNotMinimized(IntPtr h, string what)
    {
        if (IsIconic(h))
            throw new ToolError("window_minimized", "window " + h.ToInt64() + " is minimized, so " + what + ": call activate_window (or restore it) first.");
    }

    static List<object> LabelsOf(List<ElementFacts> chain)
    {
        List<object> labels = new List<object>();
        ElementFacts actionable = chain.Find(Actionable);
        ElementFacts named = chain.Find(f => f.Name.Length > 0);
        if (actionable != null) labels.Add(LabelOf(actionable));
        if (named != null && named != actionable) labels.Add(LabelOf(named));
        return labels;
    }

    /// Names what a coordinate action would hit, so the approval policy can judge a
    /// pixel click the way it judges an element click.
    public Dictionary<string, object> HitTest(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        AssertNotCloaked(h);
        AssertNotMinimized(h, "its coordinates point at nothing");
        PointerTarget target = ResolvePoint(h, p, "x", "y");
        System.Windows.Point point = new System.Windows.Point(target.Point.X, target.Point.Y);
        List<ElementFacts> chain = null;
        string route = "descend";
        try
        {
            AutomationElement hit = AutomationElement.FromPoint(point);
            object pid = hit == null ? null : hit.GetCurrentPropertyValue(AutomationElement.ProcessIdProperty);
            if (pid is int && ProcessIdsOf(h).Contains((int)pid)) { chain = ChainFrom(hit, target.Surface); route = "point"; }
        }
        catch (ToolError) { throw; }
        catch (Exception) { chain = null; } // fall back to the window's own subtree
        if (chain == null || chain.Count == 0) chain = DescendTo(target.Surface, point);
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["screenX"] = target.Point.X;
        r["screenY"] = target.Point.Y;
        r["labels"] = LabelsOf(chain);
        r["route"] = route;
        string dialog = DialogContext(h);
        if (dialog != null) r["dialog"] = dialog;
        return r;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeout, out IntPtr result);
    [DllImport("user32.dll")] static extern IntPtr GetDlgItem(IntPtr dialog, int id);

    /// The default push button of a classic dialog: Enter activates it wherever focus is.
    static string DefaultButtonLabel(IntPtr dialog)
    {
        if (ClassOf(dialog) != "#32770") return null;
        IntPtr result;
        if (SendMessageTimeoutW(dialog, 0x0400, IntPtr.Zero, IntPtr.Zero, 0x0002, 200, out result) == IntPtr.Zero) return null; // DM_GETDEFID, SMTO_ABORTIFHUNG
        long value = result.ToInt64();
        if (((value >> 16) & 0xFFFF) != 0x534B) return null; // DC_HASDEFID
        IntPtr button = GetDlgItem(dialog, (int)(value & 0xFFFF));
        if (button == IntPtr.Zero) return null;
        string text = TitleOf(button).Replace("&", "");
        return text.Length > 0 ? "Button \"" + Trim(text, 120) + "\"" : null;
    }

    /// Title and message of a classic dialog, so "OK" or "Yes" can be judged by what it confirms.
    static string DialogContext(IntPtr h)
    {
        if (ClassOf(h) != "#32770") return null;
        StringBuilder text = new StringBuilder(TitleOf(h));
        int statics = 0;
        EnumChildWindows(h, delegate(IntPtr child, IntPtr lp)
        {
            if (text.Length < 400 && IsWindowVisible(child) && ClassOf(child) == "Static")
            {
                string t = TitleOf(child).Trim();
                if (t.Length > 0) { text.Append(" | ").Append(t); statics++; }
            }
            return true;
        }, IntPtr.Zero);
        if (statics == 0)
        {
            // Task dialogs draw their text in DirectUI; UI Automation still exposes it.
            try
            {
                AutomationElementCollection texts;
                using (WalkCache().Activate())
                    texts = AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants,
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
                for (int i = 0; i < texts.Count && i < 20 && text.Length < 400; i++)
                {
                    string t = SafeString(Cached(texts[i], AutomationElement.NameProperty) as string).Trim();
                    if (t.Length > 0) text.Append(" | ").Append(t);
                }
            }
            catch (Exception) { } // no UIA text: the title alone describes the dialog
        }
        return Trim(text.ToString().Replace('\r', ' ').Replace('\n', ' '), 400);
    }

    /// Names the control that a key such as Enter or Space would act on.
    public Dictionary<string, object> FocusedElement(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        AssertNotCloaked(h);
        AutomationElement focused = null;
        string source = "none";
        if (GetForegroundWindow() == h)
        {
            try
            {
                AutomationElement candidate = AutomationElement.FocusedElement;
                object pid = candidate == null ? null : candidate.GetCurrentPropertyValue(AutomationElement.ProcessIdProperty);
                if (pid is int && ProcessIdsOf(h).Contains((int)pid)) { focused = candidate; source = "uia"; }
            }
            catch (Exception) { focused = null; } // focus moved while it was read
        }
        if (focused == null)
        {
            GUITHREADINFO info = new GUITHREADINFO();
            info.cbSize = Marshal.SizeOf(typeof(GUITHREADINFO));
            if (GetGUIThreadInfo(GetWindowThreadProcessId(h, IntPtr.Zero), ref info) && info.hwndFocus != IntPtr.Zero
                && GetAncestor(info.hwndFocus, 2) == h)
            {
                try { focused = AutomationElement.FromHandle(info.hwndFocus); source = "thread"; }
                catch (Exception) { focused = null; } // the focus window closed
            }
        }
        List<object> labels = new List<object>();
        bool onButton = false;
        if (focused != null)
        {
            try
            {
                ElementFacts facts = CachedFacts(focused);
                labels.Add(LabelOf(facts));
                onButton = facts.Role == "Button";
            }
            catch (Exception) { source = "none"; } // the focused element vanished
        }
        // Enter on a focused push button presses that button; elsewhere it presses the default one.
        string defaultButton = onButton ? null : DefaultButtonLabel(h);
        if (defaultButton != null && !labels.Contains(defaultButton)) labels.Add(defaultButton);
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["labels"] = labels;
        r["source"] = source;
        string dialog = DialogContext(h);
        if (dialog != null) r["dialog"] = dialog;
        return r;
    }

    sealed class FindMatch
    {
        public AutomationElement Element;
        public ElementFacts Facts;
        public string RuntimeId;
        public int Depth;
    }

    sealed class FindResult
    {
        public List<FindMatch> Matches = new List<FindMatch>();
        public int Scanned;
        public bool Truncated;
        public string StopReason;
    }

    static bool MatchesQuery(ElementFacts facts, string name, string role, string automationId)
    {
        if (!string.IsNullOrEmpty(name) && facts.Name.IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) return false;
        if (!string.IsNullOrEmpty(role) && !string.Equals(facts.Role, role.Replace("ControlType.", ""), StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrEmpty(automationId) && !string.Equals(facts.AutomationId, automationId, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// Breadth-first search of the whole window, menus included, so shallow matches come first.
    static FindResult ScanWindow(IntPtr h, string name, string role, string automationId, bool includeOffscreen, int maxResults, int maxScan)
    {
        FindResult result = new FindResult();
        AutomationElement root;
        try { root = AutomationElement.FromHandle(h); }
        catch (Exception ex) { throw new ToolError("uia_unavailable", "UI Automation cannot read this window: " + ex.Message); }
        Queue<KeyValuePair<AutomationElement, int>> queue = new Queue<KeyValuePair<AutomationElement, int>>();
        queue.Enqueue(new KeyValuePair<AutomationElement, int>(root, 0));
        while (queue.Count > 0)
        {
            Budget.Check();
            // Some providers answer at ~15-40 ms per element; stop with partial results
            // rather than letting the request budget expire.
            if (Budget.RemainingMs() < 1000) { result.Truncated = true; result.StopReason = "time"; return result; }
            KeyValuePair<AutomationElement, int> item = queue.Dequeue();
            AutomationElementCollection kids;
            try { using (WalkCache().Activate()) kids = item.Key.FindAll(TreeScope.Children, Condition.TrueCondition); }
            catch (Exception) { continue; } // a subtree that vanished mid-scan
            foreach (AutomationElement k in kids)
            {
                if (result.Scanned >= maxScan) { result.Truncated = true; result.StopReason = "max_scan"; return result; }
                result.Scanned++;
                ElementFacts facts;
                try
                {
                    if (!includeOffscreen && Cached(k, AutomationElement.IsOffscreenProperty) as bool? == true) continue;
                    facts = FactsFromCache(k);
                }
                catch (Exception) { continue; } // the element vanished during the read
                if (MatchesQuery(facts, name, role, automationId))
                {
                    int[] runtime = Cached(k, AutomationElement.RuntimeIdProperty) as int[];
                    result.Matches.Add(new FindMatch { Element = k, Facts = facts, Depth = item.Value, RuntimeId = runtime == null ? null : string.Join(".", runtime) });
                    if (result.Matches.Count >= maxResults) return result;
                }
                if (item.Value + 1 < 64) queue.Enqueue(new KeyValuePair<AutomationElement, int>(k, item.Value + 1));
            }
        }
        return result;
    }

    static Dictionary<string, object> SummaryOf(long idx, ElementFacts facts, int depth, bool details)
    {
        Dictionary<string, object> summary = new Dictionary<string, object>();
        summary["index"] = idx;
        summary["role"] = facts.Role;
        summary["name"] = facts.Name;
        summary["depth"] = depth;
        summary["focused"] = facts.Focused;
        if (details) summary["automationId"] = facts.AutomationId;
        System.Windows.Rect rect = facts.Bounds;
        if (!rect.IsEmpty && rect.Width > 0 && rect.Height > 0)
        {
            summary["x"] = (int)rect.X;
            summary["y"] = (int)rect.Y;
            summary["width"] = (int)rect.Width;
            summary["height"] = (int)rect.Height;
        }
        summary["actions"] = facts.Actions;
        if (facts.Selected.HasValue) summary["selected"] = facts.Selected.Value;
        if (!facts.Password && facts.Actions.Contains("SetValue"))
        {
            summary["valueWritable"] = !facts.ValueReadOnly;
            if (!string.IsNullOrEmpty(facts.Value)) summary["value"] = Trim(SafeString(facts.Value), 200);
        }
        if (!facts.Enabled) summary["enabled"] = false;
        return summary;
    }

    /// Search the window's accessibility tree and add the matches to its element
    /// snapshot, so element_index actions can use them without a full tree read.
    public Dictionary<string, object> FindElement(Dictionary<string, object> p)
    {
        CheckCancel(p);
        AssertUnlocked();
        IntPtr h = ResolveWindow(p);
        AssertAppApproved(h);
        AssertNotCloaked(h);
        string name = Json.GetString(p, "name");
        string role = Json.GetString(p, "role");
        string automationId = Json.GetString(p, "automation_id") ?? Json.GetString(p, "automationId");
        if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(role) && string.IsNullOrEmpty(automationId))
            throw new ToolError("bad_request", "find_element needs name, role or automation_id");
        int maxResults = (int)Math.Max(1, Math.Min(50, Json.GetLong(p, "max_results", 10)));
        long timeoutMs = Math.Max(0, Math.Min(30000, Json.GetLong(p, "timeout_ms", 0)));
        string until = (Json.GetString(p, "until") ?? "appear").Trim().ToLowerInvariant();
        if (until != "appear" && until != "disappear") throw new ToolError("bad_request", "until must be 'appear' or 'disappear'");
        bool includeOffscreen = Json.GetBool(p, "include_offscreen", false);
        int maxScan = (int)Math.Max(100, Math.Min(20000, Json.GetLong(p, "max_scan", 5000)));

        Stopwatch clock = Stopwatch.StartNew();
        FindResult found;
        bool satisfied;
        int polls = 0;
        while (true)
        {
            polls++;
            AssertNotMinimized(h, "its elements cannot be searched");
            found = ScanWindow(h, name, role, automationId, includeOffscreen, until == "appear" ? maxResults : 1, maxScan);
            AssertNotMinimized(h, "its elements cannot be searched"); // minimized mid-scan: "disappeared" would be a lie
            satisfied = until == "appear" ? found.Matches.Count > 0 : found.Matches.Count == 0 && !found.Truncated;
            if (satisfied || found.StopReason == "time" || clock.ElapsedMilliseconds + 250 > timeoutMs) break;
            Hold(250, p);
            if (!IsWindow(h)) throw new ToolError("window_gone", "window " + h.ToInt64() + " closed while waiting");
        }

        Snapshot snap;
        bool created = false;
        lock (_sync)
        {
            if (!_snapshots.TryGetValue(h.ToInt64(), out snap) || (DateTime.UtcNow - snap.At).TotalMilliseconds > _snapshotTtlMs)
            {
                snap = new Snapshot { WindowId = h.ToInt64(), At = DateTime.UtcNow, MaxDepth = 25 };
                _snapshots[snap.WindowId] = snap;
                created = true;
            }
        }
        long next = 0;
        foreach (long key in snap.Elements.Keys) next = Math.Max(next, key + 1);
        List<object> matches = new List<object>();
        if (until == "appear")
        {
            foreach (FindMatch m in found.Matches)
            {
                long idx;
                if (m.RuntimeId == null || !snap.IndexByRuntime.TryGetValue(m.RuntimeId, out idx))
                {
                    idx = next++;
                    snap.Elements[idx] = m.Element;
                    snap.Facts[idx] = m.Facts;
                    if (m.RuntimeId != null) { snap.IndexByRuntime[m.RuntimeId] = idx; snap.RuntimeIds.Add(m.RuntimeId); }
                    snap.Summary.Add(SummaryOf(idx, m.Facts, m.Depth, snap.Details));
                }
                matches.Add(SummaryOf(idx, m.Facts, m.Depth, true));
            }
        }
        Dictionary<string, object> r = new Dictionary<string, object>();
        r["matches"] = matches;
        r["count"] = (long)matches.Count;
        r["scanned"] = (long)found.Scanned;
        r["truncated"] = found.Truncated;
        if (found.StopReason != null) r["stopReason"] = found.StopReason;
        r["until"] = until;
        r["satisfied"] = satisfied;
        r["polls"] = (long)polls;
        r["elapsedMs"] = clock.ElapsedMilliseconds;
        r["snapshotAt"] = snap.At.ToString("o");
        r["snapshotCreated"] = created; // earlier element indexes for this window are gone
        return r;
    }
}
