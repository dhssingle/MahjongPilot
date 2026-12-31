using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;

namespace MahjongPilot.Capture;

internal sealed record WindowPosition(nint Handle, Rectangle Client, uint Dpi);

internal sealed class GameWindowFocusException()
    : InvalidOperationException("The game window lost focus or was minimized.");

internal sealed class GameInputBusyException()
    : InvalidOperationException("Release the mouse button and keyboard modifiers before input.");

internal sealed class HudNotFoundException()
    : InvalidOperationException("Could not confirm the game HUD. Open a board and close menus or dialogs.");

internal sealed class WindowsDesktop
{
    private const string GamePackage = "Microsoft.MicrosoftMahjong_8wekyb3d8bbwe";
    private static readonly nint PerMonitorAwareV2 = new(-4);

    public WindowsDesktop()
    {
        if (Native.SetThreadDpiAwarenessContext(PerMonitorAwareV2) == 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not enable physical-pixel coordinates.");
    }

    public WindowPosition WaitForGame(TimeSpan timeout, CancellationToken cancellationToken, bool activate = false)
    {
        var waiting = Stopwatch.StartNew();
        int activateAttempts = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            nint foreground = Native.GetForegroundWindow();
            if (foreground != 0 && IsGameWindow(foreground))
                return ReadPosition(foreground);

            if (activate && (activateAttempts == 0 || (activateAttempts == 1 && waiting.Elapsed >= TimeSpan.FromSeconds(5))))
            {
                ActivateGame();
                activateAttempts++;
            }

            cancellationToken.WaitHandle.WaitOne(100);
        }
        while (waiting.Elapsed < timeout);

        cancellationToken.ThrowIfCancellationRequested();
        throw new InvalidOperationException(
            $"Microsoft Mahjong did not reach the foreground within {timeout.TotalSeconds:0}s. Open the game and switch to it.");
    }

    private static void ActivateGame()
    {
        nint existing = FindGameWindow();
        if (existing != 0)
        {
            Native.ShowWindow(existing, 9);
            Native.SwitchToThisWindow(existing, true);
            Native.SetForegroundWindow(existing);
            if (Native.GetForegroundWindow() == existing && IsGameWindow(existing)) return;
            // A background process cannot take focus until Alt is tapped.
            Native.keybd_event(0x12, 0, 0, 0);
            Native.SetForegroundWindow(existing);
            Native.keybd_event(0x12, 0, 2, 0);
            if (Native.GetForegroundWindow() == existing && IsGameWindow(existing)) return;
        }

#if !NATIVE_AOT
        if (TryActivatePackagedApp()) return;
#endif

        // Native AOT has no built-in COM activation. Use the same AppsFolder fallback.
        string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        using Process? shell = Process.Start(new ProcessStartInfo(explorer)
        {
            ArgumentList = { $@"shell:AppsFolder\{GamePackage}!App" },
            UseShellExecute = false
        });
    }

#if !NATIVE_AOT
    private static bool TryActivatePackagedApp()
    {
        try
        {
            Type? type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
            if (type is null) return false;
            object? instance = Activator.CreateInstance(type);
            if (instance is not Native.IApplicationActivationManager manager) return false;
            try
            {
                return manager.ActivateApplication($"{GamePackage}!App", null, 0, out _) == 0;
            }
            finally
            {
                if (Marshal.IsComObject(instance)) Marshal.ReleaseComObject(instance);
            }
        }
        catch
        {
            return false;
        }
    }
#endif

    private static nint FindGameWindow()
    {
        nint fallback = 0, frame = 0, suspendedFrame = 0;
        Native.EnumWindows((window, _) =>
        {
            if (!Native.IsWindowVisible(window)) return true;
            var cls = new StringBuilder(64);
            Native.GetClassName(window, cls, cls.Capacity);
            string className = cls.ToString();
            if (className.Equals("Windows.UI.Core.CoreWindow", StringComparison.Ordinal)) return true;

            if (IsGameWindow(window))
            {
                if (className.Equals("ApplicationFrameWindow", StringComparison.Ordinal))
                {
                    frame = window;
                    return false;
                }
                if (fallback == 0) fallback = window;
                return true;
            }

            if (frame == 0 && suspendedFrame == 0 && className.Equals("ApplicationFrameWindow", StringComparison.Ordinal))
            {
                var title = new StringBuilder(128);
                Native.GetWindowText(window, title, title.Capacity);
                if (title.ToString().Equals("Microsoft Mahjong", StringComparison.OrdinalIgnoreCase))
                    suspendedFrame = window;
            }
            return true;
        }, 0);
        return frame != 0 ? frame : fallback != 0 ? fallback : suspendedFrame;
    }

    public WindowPosition ReadPosition(nint window)
    {
        if (Native.GetForegroundWindow() != window || Native.IsIconic(window))
            throw new GameWindowFocusException();

        var origin = new Native.Point();
        if (!Native.GetClientRect(window, out var client) || !Native.ClientToScreen(window, ref origin))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not read the game client area.");

        uint dpi = Native.GetDpiForWindow(window);
        if (client.Right <= 0 || client.Bottom <= 0 || dpi == 0)
            throw new InvalidOperationException("The game client area or DPI is unavailable.");

        return new WindowPosition(window, new Rectangle(origin.X, origin.Y, client.Right, client.Bottom), dpi);
    }

    public Bitmap Capture(WindowPosition position, Rectangle? region = null)
    {
        EnsureSamePosition(position);
        Rectangle source = region ?? new Rectangle(Point.Empty, position.Client.Size);
        source.Offset(position.Client.Location);
        if (!position.Client.Contains(source)) throw new InvalidOperationException("Capture area is outside the game.");
        var bitmap = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (var graphics = Graphics.FromImage(bitmap))
                graphics.CopyFromScreen(source.Location, Point.Empty, source.Size);

            EnsureSamePosition(position);
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public void Click(WindowPosition expected, Point clientPoint)
    {
        MovePointer(expected, clientPoint);
        Native.Input[] events = [MouseInput(0x0002), MouseInput(0x0004)];
        uint sent = Native.SendInput((uint)events.Length, events, Marshal.SizeOf<Native.Input>());
        if (sent != events.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows did not accept all input events.");
    }

    // notches > 0 rolls the wheel away from the user. The undo list uses a negative
    // notch to bring earlier pairs up into view.
    public void ScrollWheel(WindowPosition expected, Point clientPoint, int notches)
    {
        if (notches == 0) return;
        MovePointer(expected, clientPoint);
        uint data = unchecked((uint)(Math.Sign(notches) * 120));
        var events = new Native.Input[Math.Abs(notches)];
        for (int i = 0; i < events.Length; i++)
            events[i] = new Native.Input { Mouse = new Native.MouseInput { Data = data, Flags = 0x0800 } };
        uint sent = Native.SendInput((uint)events.Length, events, Marshal.SizeOf<Native.Input>());
        if (sent != events.Length)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows did not accept all input events.");
    }

    public void MovePointer(WindowPosition expected, Point clientPoint)
    {
        EnsureSamePosition(expected);
        var screen = new Point(expected.Client.X + clientPoint.X, expected.Client.Y + clientPoint.Y);
        if (!expected.Client.Contains(screen) || !PointBelongsTo(expected.Handle, screen))
            throw new InvalidOperationException("The intended input point is outside the unobstructed game window.");

        if (KeyIsDown(0x01) || KeyIsDown(0x10) || KeyIsDown(0x11) || KeyIsDown(0x12))
            throw new GameInputBusyException();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (!Native.SetCursorPos(screen.X, screen.Y))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Could not position the pointer.");
            EnsureSamePosition(expected);
            if (Native.GetCursorPos(out var cursor) && cursor.X == screen.X && cursor.Y == screen.Y
                && PointBelongsTo(expected.Handle, screen))
                return;
            Thread.Sleep(12);
        }
        throw new InvalidOperationException("The game input point is no longer unobstructed.");
    }

    public static bool KeyIsDown(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;

    private static Native.Input MouseInput(uint flags) => new() { Mouse = new() { Flags = flags } };

    private static bool PointBelongsTo(nint window, Point screen)
    {
        nint child = Native.WindowFromPoint(new Native.Point { X = screen.X, Y = screen.Y });
        nint root = Native.GetAncestor(window, 2);
        return child != 0 && root != 0 && Native.GetAncestor(child, 2) == root;
    }

    private void EnsureSamePosition(WindowPosition expected)
    {
        if (ReadPosition(expected.Handle) != expected)
            throw new InvalidOperationException("The game window changed position, size or DPI.");
    }

    private static bool IsGameWindow(nint window)
    {
        if (IsGameProcess(window)) return true;


        // Some versions of the packaged application are hosted by ApplicationFrameHost.
        bool found = false;
        Native.EnumChildWindows(window, (child, _) =>
        {
            found = IsGameProcess(child);
            return !found;
        }, 0);
        return found;
    }

    private static bool IsGameProcess(nint window)
    {
        Native.GetWindowThreadProcessId(window, out uint processId);
        if (processId == 0) return false;

        const uint QueryLimitedInformation = 0x1000;
        nint process = Native.OpenProcess(QueryLimitedInformation, false, processId);
        if (process == 0) return false;

        try
        {
            var family = new StringBuilder(256);
            uint length = (uint)family.Capacity;
            return Native.GetPackageFamilyName(process, ref length, family) == 0
                && family.ToString().Equals(GamePackage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Native.CloseHandle(process);
        }
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct Point { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct Rect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        public struct MouseInput
        {
            public int X, Y;
            public uint Data, Flags, Time;
            public nuint ExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Input { public uint Type; public MouseInput Mouse; }

        public delegate bool WindowCallback(nint window, nint parameter);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern nint SetThreadDpiAwarenessContext(nint context);

        [DllImport("user32.dll")]
        public static extern nint GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern bool IsIconic(nint window);

        [DllImport("user32.dll")]
        public static extern bool IsWindowVisible(nint window);

        [DllImport("user32.dll")]
        public static extern bool ShowWindow(nint window, int command);

        [DllImport("user32.dll")]
        public static extern bool SetForegroundWindow(nint window);

        [DllImport("user32.dll")]
        public static extern void SwitchToThisWindow(nint window, bool altTab);

        [DllImport("user32.dll")]
        public static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);

        [DllImport("user32.dll")]
        public static extern bool EnumWindows(WindowCallback callback, nint parameter);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetClassName(nint window, StringBuilder name, int maxCount);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        public static extern int GetWindowText(nint window, StringBuilder text, int maxCount);

        [ComImport]
        [Guid("2e941141-7f97-4756-ba1d-9decde894a3d")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IApplicationActivationManager
        {
            [PreserveSig]
            int ActivateApplication(
                [MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                [MarshalAs(UnmanagedType.LPWStr)] string? arguments,
                uint options,
                out uint processId);
        }

        [DllImport("user32.dll")]
        public static extern short GetAsyncKeyState(int key);

        [DllImport("user32.dll")]
        public static extern nint WindowFromPoint(Point point);

        [DllImport("user32.dll")]
        public static extern nint GetAncestor(nint window, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        public static extern bool GetCursorPos(out Point point);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint SendInput(uint count, Input[] input, int size);

        [DllImport("user32.dll")]
        public static extern uint GetDpiForWindow(nint window);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool GetClientRect(nint window, out Rect rect);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool ClientToScreen(nint window, ref Point point);


        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(nint window, out uint processId);

        [DllImport("user32.dll")]
        public static extern bool EnumChildWindows(nint window, WindowCallback callback, nint parameter);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern nint OpenProcess(uint access, bool inherit, uint processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int GetPackageFamilyName(nint process, ref uint length, StringBuilder family);

        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(nint handle);
    }
}

