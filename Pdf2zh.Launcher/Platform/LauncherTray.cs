using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Pdf2zh.Launcher;

internal sealed class LauncherTray : IDisposable
{
    internal enum Action
    {
        Show = 1,
        Monitor,
        Stop,
        Exit,
    }

    private const uint CallbackMessage = 0x8000 + 51;
    private const uint DestroyMessage = 0x0082;
    private const uint ContextMenuMessage = 0x007B;
    private const uint LeftButtonUp = 0x0202;
    private const uint RightButtonUp = 0x0205;
    private const uint NotifySelect = 0x0400;
    private const uint NotifyKeySelect = 0x0401;
    private const uint NotifyAdd = 0;
    private const uint NotifyModify = 1;
    private const uint NotifyDelete = 2;
    private const uint NotifySetVersion = 4;
    private const uint NotifyMessageIconTip = 0x07;
    private const uint NotifyShowTip = 0x80;
    private const uint NotifyInfo = 0x10;
    private const uint NotifyInfoIcon = 0x01;
    private const uint NotifyBalloonUserClick = 0x0405;
    private const uint NotifyVersion = 4;
    private const uint MenuDisabled = 0x03;
    private const uint MenuSeparator = 0x0800;
    private const uint ReturnMenuCommand = 0x0100;
    private const uint RightMenuButton = 0x0002;
    private const uint LoadFromFile = 0x0010;
    private const uint ImageIcon = 1;

    private readonly IntPtr window;
    private readonly uint taskbarCreated;
    private readonly SubclassCallback callback;
    private readonly System.Action<Action> onCommand;
    private readonly Func<Action, bool> isEnabled;
    private IntPtr icon;
    private bool ownsIcon;
    private string currentTip = "PDF2zh Launcher";
    private bool hooked;
    private bool enabled;

    internal bool Available { get; private set; }

    internal LauncherTray(IntPtr window, string? iconPath, System.Action<Action> onCommand, Func<Action, bool> isEnabled,
        bool enabled)
    {
        this.window = window;
        this.onCommand = onCommand;
        this.isEnabled = isEnabled;
        this.enabled = enabled;
        callback = HandleMessage;
        taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        if (!string.IsNullOrWhiteSpace(iconPath))
        {
            icon = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, 0, 0, LoadFromFile);
            ownsIcon = icon != IntPtr.Zero;
        }
        if (icon == IntPtr.Zero)
            LoadFallbackIcon();
        if (icon == IntPtr.Zero || !SetWindowSubclass(window, callback, 1, 0))
        {
            Dispose();
            return;
        }

        hooked = true;
        AddIcon();
    }

    private NotifyIconData IconData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = window,
        Id = 1,
        Flags = NotifyMessageIconTip | NotifyShowTip,
        Callback = CallbackMessage,
        Icon = icon,
        Tip = currentTip,
        Info = "",
        InfoTitle = "",
    };

    private void AddIcon()
    {
        if (!enabled || !hooked)
            return;
        var data = IconData();
        Available = Shell_NotifyIconW(NotifyAdd, ref data);
        if (Available)
        {
            data.Version = NotifyVersion;
            Shell_NotifyIconW(NotifySetVersion, ref data);
        }
    }

    internal void SetEnabled(bool value)
    {
        if (enabled == value)
            return;
        enabled = value;
        if (enabled)
            AddIcon();
        else
            RemoveIcon();
    }

    private void RemoveIcon()
    {
        if (!Available)
            return;
        var data = IconData();
        Shell_NotifyIconW(NotifyDelete, ref data);
        Available = false;
    }

    internal void SetTooltip(string? text)
    {
        var tip = string.IsNullOrWhiteSpace(text) ? "PDF2zh Launcher" : text.Trim();
        if (tip.Length > 127)
            tip = tip[..127];
        if (string.Equals(tip, currentTip, StringComparison.Ordinal))
            return;
        currentTip = tip;
        if (!Available)
            return;
        var data = IconData();
        Shell_NotifyIconW(NotifyModify, ref data);
    }

    internal bool ShowNotification(string title, string message)
    {
        if (!Available)
            AddIcon();
        if (!Available)
            return false;
        var data = IconData();
        data.Flags = NotifyInfo;
        data.InfoTitle = title.Length > 63 ? title[..63] : title;
        data.Info = message.Length > 255 ? message[..254] + "…" : message;
        data.InfoFlags = NotifyInfoIcon;
        return Shell_NotifyIconW(NotifyModify, ref data);
    }

    internal void ClearNotification()
    {
        if (!Available)
            return;
        var data = IconData();
        data.Flags = NotifyInfo;
        Shell_NotifyIconW(NotifyModify, ref data);
    }

    private IntPtr HandleMessage(IntPtr hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint reference)
    {
        if (message == CallbackMessage)
        {
            if (!enabled)
                return IntPtr.Zero;
            var action = (uint)lParam & 0xFFFF;
            if (action is ContextMenuMessage or RightButtonUp)
                ShowMenu();
            else if (action is NotifySelect or NotifyKeySelect or LeftButtonUp)
                onCommand(Action.Show);
            else if (action == NotifyBalloonUserClick)
                onCommand(Action.Monitor);
            return IntPtr.Zero;
        }

        if (taskbarCreated != 0 && message == taskbarCreated)
            AddIcon();
        else if (message == DestroyMessage)
            Dispose();

        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        if (!GetCursorPos(out var position))
            return;
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;

        try
        {
            AddMenuItem(menu, Action.Show, UiText.Get("打开启动器"));
            AddMenuItem(menu, Action.Monitor, UiText.Get("打开翻译监控"));
            AddMenuItem(menu, Action.Stop, UiText.Get("停止 Server"));
            AppendMenuW(menu, MenuSeparator, 0, null);
            AddMenuItem(menu, Action.Exit, UiText.Get("退出启动器"));
            SetForegroundWindow(window);
            var selected = TrackPopupMenuEx(menu, ReturnMenuCommand | RightMenuButton,
                position.X, position.Y, window, IntPtr.Zero);
            PostMessageW(window, 0, 0, 0);
            if (selected != 0)
                onCommand((Action)selected);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void AddMenuItem(IntPtr menu, Action action, string text) =>
        AppendMenuW(menu, isEnabled(action) ? 0 : MenuDisabled, (nuint)action, text);

    public void Dispose()
    {
        RemoveIcon();
        if (hooked)
        {
            RemoveWindowSubclass(window, callback, 1);
            hooked = false;
        }
        if (icon != IntPtr.Zero)
        {
            if (ownsIcon)
                DestroyIcon(icon);
            icon = IntPtr.Zero;
            ownsIcon = false;
        }
    }

    private void LoadFallbackIcon()
    {
        try
        {
            var executable = Environment.ProcessPath;
            if (string.IsNullOrEmpty(executable))
                executable = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrEmpty(executable) &&
                ExtractIconExW(executable, 0, out var largeIcon, out var smallIcon, 1) > 0)
            {
                if (largeIcon != IntPtr.Zero)
                {
                    if (smallIcon != IntPtr.Zero)
                        DestroyIcon(smallIcon);
                    icon = largeIcon;
                    ownsIcon = true;
                    return;
                }
                if (smallIcon != IntPtr.Zero)
                {
                    icon = smallIcon;
                    ownsIcon = true;
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception) { }

        icon = LoadIconW(IntPtr.Zero, new IntPtr(32512));
        ownsIcon = false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id, Flags, Callback;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid GuidItem;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X, Y;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassCallback(IntPtr hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint reference);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(IntPtr hwnd, SubclassCallback callback, nuint id, nuint reference);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint ExtractIconExW(string file, int index, out IntPtr largeIcon, out IntPtr smallIcon, uint count);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern IntPtr LoadIconW(IntPtr instance, IntPtr name);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(IntPtr hwnd, SubclassCallback callback, nuint id);
    [DllImport("comctl32.dll")] private static extern IntPtr DefSubclassProc(IntPtr hwnd, uint message, nuint wParam, nint lParam);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool Shell_NotifyIconW(uint message, ref NotifyIconData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern uint RegisterWindowMessageW(string message);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern IntPtr LoadImageW(IntPtr instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern bool AppendMenuW(IntPtr menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr window, IntPtr parameters);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool PostMessageW(IntPtr window, uint message, nuint wParam, nint lParam);
}
