using System.Diagnostics;
using System.Runtime.InteropServices;
using MahjongPilot.Capture;

namespace MahjongPilot.Solver;

internal sealed class RunControl : IDisposable
{
    private const int StopId = 1;
    private const int PauseId = 2;
    private const uint Escape = 0x1B;
    private const uint F8 = 0x77;
    private const uint NoRepeat = 0x4000;
    private readonly TextWriter messages;
    private readonly CancellationToken cancellationToken;
    private readonly Mutex inputLock = new(false, @"Local\MahjongPilot.GameInput");
    private readonly bool stopRegistered;
    private readonly bool pauseRegistered;
    private bool pauseKeyWasDown;
    private bool pausePending;

    public RunControl(TextWriter messages, CancellationToken cancellationToken)
    {
        this.messages = messages;
        this.cancellationToken = cancellationToken;
        try
        {
            if (!inputLock.WaitOne(0))
                throw new InvalidOperationException("Another MahjongPilot process already controls game input.");
        }
        catch (AbandonedMutexException)
        {
            // Windows has granted ownership after the previous process exited.
        }
        catch
        {
            inputLock.Dispose();
            throw;
        }

        stopRegistered = RegisterHotKey(0, StopId, NoRepeat, Escape);
        pauseRegistered = RegisterHotKey(0, PauseId, NoRepeat, F8);
    }

    public bool Check()
    {
        CheckStop();
        if (!PausePressed()) return false;

        messages.WriteLine("Paused. Press F8 to resume or Esc to stop.");
        messages.Flush();
        while (true)
        {
            cancellationToken.WaitHandle.WaitOne(50);
            CheckStop();
            if (PausePressed())
            {
                messages.WriteLine("Resumed.");
                messages.Flush();
                return true;
            }
        }
    }

    public bool Wait(int milliseconds)
    {
        var timer = Stopwatch.StartNew();
        bool paused = false;
        while (timer.ElapsedMilliseconds < milliseconds)
        {
            paused |= Check();
            cancellationToken.WaitHandle.WaitOne((int)Math.Min(40, Math.Max(0, milliseconds - timer.ElapsedMilliseconds)));
        }
        return Check() || paused;
    }

    private void CheckStop()
    {
        cancellationToken.ThrowIfCancellationRequested();
        const uint HotkeyMessage = 0x0312;
        while (PeekMessage(out var message, 0, HotkeyMessage, HotkeyMessage, 1))
        {
            if (message.Parameter == StopId) throw new OperationCanceledException("Stopped by Esc.");
            if (message.Parameter == PauseId) pausePending = !pausePending;
        }
        if (!stopRegistered && WindowsDesktop.KeyIsDown((int)Escape))
            throw new OperationCanceledException("Stopped by Esc.");
    }

    private bool PausePressed()
    {
        if (pauseRegistered)
        {
            bool pending = pausePending;
            pausePending = false;
            return pending;
        }

        bool down = WindowsDesktop.KeyIsDown((int)F8);
        bool pressed = down && !pauseKeyWasDown;
        pauseKeyWasDown = down;
        return pressed;
    }

    public void Dispose()
    {
        if (pauseRegistered) UnregisterHotKey(0, PauseId);
        if (stopRegistered) UnregisterHotKey(0, StopId);
        inputLock.ReleaseMutex();
        inputLock.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Type;
        public nuint Parameter;
        public nint Data;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("user32.dll", EntryPoint = "PeekMessageW", ExactSpelling = true)]
    private static extern bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
}
