using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service.Runtime.Gamepad;

public interface IGamepadReader
{
    /// <summary>Reads one controller slot; false when no device is connected.</summary>
    bool TryRead(int index, out GamepadState state);
}

public interface ISimulatedInputSink
{
    void MoveMouse(int dx, int dy);
    void MoveMouseTo(int x, int y);
    void Scroll(int dx, int dy);
    void KeyDown(uint virtualKey);
    void KeyUp(uint virtualKey);
    void MouseButtonDown(uint button);
    void MouseButtonUp(uint button);
}

internal sealed class XInputGamepadReader : IGamepadReader
{
    private const int Success = 0;
    private bool _unavailable;

    public bool TryRead(int index, out GamepadState state)
    {
        state = GamepadState.Disconnected;
        if (_unavailable) return false;
        try
        {
            if (XInputGetState((uint)index, out var native) != Success) return false;
            state = new GamepadState(
                true,
                (GamepadButtons)native.Gamepad.Buttons,
                native.Gamepad.LeftTrigger,
                native.Gamepad.RightTrigger,
                native.Gamepad.LeftThumbX,
                native.Gamepad.LeftThumbY,
                native.Gamepad.RightThumbX,
                native.Gamepad.RightThumbY);
            return true;
        }
        catch (DllNotFoundException)
        {
            _unavailable = true;
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            _unavailable = true;
            return false;
        }
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern int XInputGetState(uint dwUserIndex, out XInputState pState);

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short LeftThumbX;
        public short LeftThumbY;
        public short RightThumbX;
        public short RightThumbY;
    }
}

/// <summary>
/// SendInput based sink. Only the fixed mappings owned by the gamepad service are
/// ever emitted, so no arbitrary keystroke can be synthesised from configuration.
/// </summary>
internal sealed class SendInputSink : ISimulatedInputSink
{
    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;
    private const uint MouseMove = 0x0001;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private const uint MouseRightDown = 0x0008;
    private const uint MouseRightUp = 0x0010;
    private const uint MouseMiddleDown = 0x0020;
    private const uint MouseMiddleUp = 0x0040;
    private const uint MouseWheel = 0x0800;
    private const uint MouseHWheel = 0x1000;
    private const uint MouseMoveAbsolute = 0x8000;
    private const uint KeyUpFlag = 0x0002;
    private const int WheelDelta = 120;

    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    public void MoveMouse(int dx, int dy) => SendMouse(MouseMove, 0, 0, dx, dy);

    public void Scroll(int dx, int dy)
    {
        if (dy != 0) SendMouse(MouseWheel, dy * WheelDelta, 0, 0, 0);
        if (dx != 0) SendMouse(MouseHWheel, dx * WheelDelta, 0, 0, 0);
    }

    public void MoveMouseTo(int x, int y)
    {
        int originX = GetSystemMetrics(SmXVirtualScreen);
        int originY = GetSystemMetrics(SmYVirtualScreen);
        int width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        int height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
        int normalizedX = (int)Math.Round((x - originX) * 65535.0 / Math.Max(1, width - 1));
        int normalizedY = (int)Math.Round((y - originY) * 65535.0 / Math.Max(1, height - 1));
        var input = new Input
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = Math.Clamp(normalizedX, 0, 65535),
                    Dy = Math.Clamp(normalizedY, 0, 65535),
                    Flags = MouseMove | MouseMoveAbsolute,
                },
            },
        };
        Send(new[] { input });
    }

    public void KeyDown(uint virtualKey) => SendKey(virtualKey, up: false);

    public void KeyUp(uint virtualKey) => SendKey(virtualKey, up: true);

    public void MouseButtonDown(uint button)
    {
        uint flags = button switch
        {
            SimulatedMouseButton.Left => MouseLeftDown,
            SimulatedMouseButton.Right => MouseRightDown,
            SimulatedMouseButton.Middle => MouseMiddleDown,
            _ => 0,
        };
        if (flags != 0) SendMouse(flags, 0, 0, 0, 0);
    }

    public void MouseButtonUp(uint button)
    {
        uint flags = button switch
        {
            SimulatedMouseButton.Left => MouseLeftUp,
            SimulatedMouseButton.Right => MouseRightUp,
            SimulatedMouseButton.Middle => MouseMiddleUp,
            _ => 0,
        };
        if (flags != 0) SendMouse(flags, 0, 0, 0, 0);
    }

    private static void SendKey(uint virtualKey, bool up)
    {
        var input = new Input
        {
            Type = InputKeyboard,
            Union = new InputUnion
            {
                Keyboard = new KeyboardInput
                {
                    VirtualKey = (ushort)virtualKey,
                    Flags = up ? KeyUpFlag : 0,
                },
            },
        };
        Send(new[] { input });
    }

    private static void SendMouse(uint flags, int mouseData, int reserved, int dx, int dy)
    {
        var input = new Input
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput { Dx = dx, Dy = dy, MouseData = mouseData, Flags = flags },
            },
        };
        Send(new[] { input });
    }

    private static void Send(Input[] inputs)
    {
        try { SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>()); }
        catch (Exception ex) { Logger.Debug($"Simulated input was rejected: {ex.GetType().Name}", "Gamepad"); }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public int MouseData;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }
}

/// <summary>
/// Reads one controller, translates it into launcher navigation and, when the
/// user turns it on, simulates input for the tracked game only. Input is released
/// whenever the target loses focus, exits or the device disconnects, and nothing
/// is ever sent while another application owns the foreground.
/// </summary>
public sealed class GamepadService : IDisposable
{
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(16);
    private const long ScrollIntervalMs = 100;

    private readonly RunningGameService _runningGames;
    private readonly IGamepadReader _reader;
    private readonly ISimulatedInputSink _sink;
    private readonly Func<int> _foregroundProcessId;
    private readonly Func<bool> _isLauncherActive;
    private readonly SimulatedInputState _simulatedState = new();
    private readonly object _gate = new();

    private Timer? _timer;
    private GamepadState _lastState;
    private bool _hasLastState;
    private bool _connected;
    private bool _simulateActive;
    private bool _targetFocused;
    private int _moveRepeatCount;
    private long _lastScrollTick;
    private bool _disposed;

    public GamepadService(
        RunningGameService runningGames,
        IGamepadReader? reader = null,
        ISimulatedInputSink? sink = null,
        Func<int>? foregroundProcessId = null,
        Func<bool>? isLauncherActive = null)
    {
        _runningGames = runningGames;
        _reader = reader ?? new XInputGamepadReader();
        _sink = sink ?? new SendInputSink();
        _foregroundProcessId = foregroundProcessId ?? (() => _runningGames.ForegroundProcessId);
        _isLauncherActive = isLauncherActive ?? DefaultLauncherActive;
    }

    public bool EnableNavigation { get; set; } = true;
    public bool EnableSimulateInput { get; set; }
    public bool IsConnected { get { lock (_gate) return _connected; } }
    public bool IsSimulateInputActive { get { lock (_gate) return _simulateActive; } }
    public bool IsTargetFocused { get { lock (_gate) return _targetFocused; } }
    public int ActiveInputCount { get { lock (_gate) return _simulatedState.ActiveKeyCount + _simulatedState.ActiveButtonCount; } }
    public string StatusText { get; private set; } = "手柄未连接。";

    public event EventHandler<GamepadUiAction>? NavigationRequested;
    public event EventHandler? SimulateInputChanged;

    public void Start()
    {
        lock (_gate)
        {
            if (_disposed || _timer != null) return;
            _timer = new Timer(_ => SafePoll(), null, PollInterval, PollInterval);
        }
    }

    /// <summary>Stops polling and releases any simulated input.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
        if (IsSimulateInputActive) StopSimulation("模拟输入已停止。");
        else ReleaseInput();
    }

    public void PollOnce()
    {
        if (!_reader.TryRead(0, out var state))
        {
            bool wasConnected;
            lock (_gate)
            {
                wasConnected = _connected;
                _connected = false;
                _hasLastState = false;
            }
            if (wasConnected) StopSimulation("手柄已断开，模拟输入已释放。");
            return;
        }

        GamepadState previous;
        bool firstReading;
        lock (_gate)
        {
            if (!_connected) StatusText = "手柄已连接。";
            _connected = true;
            firstReading = !_hasLastState;
            previous = _hasLastState ? _lastState : state;
            _lastState = state;
            _hasLastState = true;
        }
        if (firstReading) return;

        if (EnableSimulateInput)
        {
            if (GamepadLogic.IsSimulateInputToggle(previous.Buttons, state.Buttons))
            {
                if (IsSimulateInputActive) StopSimulation("模拟输入已关闭。");
                else if (!StartSimulation()) StopSimulation("没有可用的目标游戏，模拟输入未启用。");
                return;
            }
            if (IsSimulateInputActive && GamepadLogic.IsStopRequested(previous.Buttons, state.Buttons))
            {
                StopSimulation("模拟输入已关闭。");
                return;
            }
        }

        if (!IsSimulateInputActive)
        {
            if (EnableNavigation && _isLauncherActive())
            {
                var action = GamepadLogic.TranslateNavigation(previous.Buttons, state.Buttons);
                if (action != GamepadUiAction.None) NavigationRequested?.Invoke(this, action);
            }
            return;
        }

        DispatchSimulatedInput(previous, state);
    }

    /// <summary>Updates the reported status, used by the tools page after manual actions.</summary>
    public void RefreshStatus(string status) => StatusText = status;

    public bool StartSimulation()
    {
        var target = _runningGames.LatestActive;
        if (target is null)
        {
            StatusText = "没有正在运行的游戏，模拟输入未启用。";
            return false;
        }
        lock (_gate) _simulateActive = true;
        StatusText = $"模拟输入已启用，目标：{target.DisplayName}。";
        SimulateInputChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    public void StopSimulation(string message)
    {
        bool wasActive;
        lock (_gate)
        {
            wasActive = _simulateActive;
            _simulateActive = false;
            _targetFocused = false;
        }
        ReleaseInput();
        StatusText = message;
        if (wasActive) SimulateInputChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Releases every key and mouse button this service pressed.</summary>
    public int ReleaseInput()
    {
        IReadOnlyList<SimulatedInputRelease> releases;
        lock (_gate) releases = _simulatedState.ReleaseAll();
        foreach (var release in releases)
        {
            try
            {
                if (release.InputKind == SimulatedInputKind.KeyUp) _sink.KeyUp(release.Code);
                else _sink.MouseButtonUp(release.Code);
            }
            catch (Exception ex)
            {
                Logger.Debug($"Releasing simulated input failed: {ex.GetType().Name}", "Gamepad");
            }
        }
        return releases.Count;
    }

    private void DispatchSimulatedInput(GamepadState previous, GamepadState state)
    {
        var target = _runningGames.LatestActive;
        if (target is null)
        {
            StopSimulation("目标游戏已退出，模拟输入已释放。");
            return;
        }

        bool focused = _foregroundProcessId() == target.ProcessId;
        lock (_gate) _targetFocused = focused;
        if (!focused)
        {
            // Losing the foreground must not leave keys pressed in another app.
            if (ActiveInputCount > 0) ReleaseInput();
            return;
        }

        if (GamepadLogic.IsLeftTriggerPressed(previous.LeftTrigger, state.LeftTrigger)
            && target.WindowHandle != 0
            && WindowGeometry.TryGetClientBounds(target.WindowHandle, out var bounds))
        {
            // Locating the cursor replaces cursor movement for this reading.
            _sink.MoveMouseTo(bounds.CenterX, bounds.CenterY);
            _moveRepeatCount = 0;
        }
        else
        {
            var (dx, dy) = GamepadLogic.MoveCursor(state, ref _moveRepeatCount);
            if (dx != 0 || dy != 0) _sink.MoveMouse(dx, dy);
        }

        long now = Environment.TickCount64;
        if (now - _lastScrollTick >= ScrollIntervalMs)
        {
            _lastScrollTick = now;
            var (sx, sy) = GamepadLogic.Scroll(state);
            if (sx != 0 || sy != 0) _sink.Scroll(sx, sy);
        }

        ApplyButtonEdges(GamepadLogic.PressedButtons(previous.Buttons, state.Buttons),
                         GamepadLogic.ReleasedButtons(previous.Buttons, state.Buttons));
    }

    private void ApplyButtonEdges(GamepadButtons pressed, GamepadButtons released)
    {
        foreach (var (flag, button) in GamepadLogic.MouseMappings)
        {
            if ((pressed & flag) != 0)
            {
                _sink.MouseButtonDown(button);
                lock (_gate) _simulatedState.MouseDown(button);
            }
            if ((released & flag) != 0)
            {
                _sink.MouseButtonUp(button);
                lock (_gate) _simulatedState.MouseUp(button);
            }
        }
        foreach (var (flag, virtualKey) in GamepadLogic.KeyboardMappings)
        {
            if ((pressed & flag) != 0)
            {
                _sink.KeyDown(virtualKey);
                lock (_gate) _simulatedState.KeyDown(virtualKey);
            }
            if ((released & flag) != 0)
            {
                _sink.KeyUp(virtualKey);
                lock (_gate) _simulatedState.KeyUp(virtualKey);
            }
        }
    }

    private void SafePoll()
    {
        try { PollOnce(); }
        catch (Exception ex) { Logger.Warn($"Gamepad poll failed: {ex.Message}", "Gamepad"); }
    }

    private static bool DefaultLauncherActive()
    {
        try
        {
            var window = Application.Current?.MainWindow;
            return window is not null && window.IsActive;
        }
        catch { return false; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        Stop();
    }
}
