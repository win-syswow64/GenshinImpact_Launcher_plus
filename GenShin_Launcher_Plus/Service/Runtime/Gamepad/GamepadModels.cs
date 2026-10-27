using System;
using System.Collections.Generic;

namespace GenShin_Launcher_Plus.Service.Runtime.Gamepad;

/// <summary>XInput button flags, kept identical to the native values.</summary>
[Flags]
public enum GamepadButtons : ushort
{
    None = 0,
    DPadUp = 0x0001,
    DPadDown = 0x0002,
    DPadLeft = 0x0004,
    DPadRight = 0x0008,
    Start = 0x0010,
    Back = 0x0020,
    LeftThumb = 0x0040,
    RightThumb = 0x0080,
    LeftShoulder = 0x0100,
    RightShoulder = 0x0200,
    A = 0x1000,
    B = 0x2000,
    X = 0x4000,
    Y = 0x8000,
}

public readonly record struct GamepadState(
    bool IsConnected,
    GamepadButtons Buttons,
    byte LeftTrigger,
    byte RightTrigger,
    short LeftThumbX,
    short LeftThumbY,
    short RightThumbX,
    short RightThumbY)
{
    public static GamepadState Disconnected => new(false, GamepadButtons.None, 0, 0, 0, 0, 0, 0);
}

/// <summary>Launcher navigation intent produced by the controller.</summary>
public enum GamepadUiAction
{
    None,
    Up,
    Down,
    Left,
    Right,
    Confirm,
    Back,
    Menu,
}

public enum SimulatedInputKind
{
    KeyUp,
    MouseButtonUp,
}

public readonly record struct SimulatedInputRelease(SimulatedInputKind InputKind, uint Code);

/// <summary>Logical mouse buttons; the sink maps them to the platform flags.</summary>
public static class SimulatedMouseButton
{
    public const uint Left = 1;
    public const uint Right = 2;
    public const uint Middle = 3;
}

public static class VirtualKeys
{
    public const uint Enter = 0x0D;
    public const uint Escape = 0x1B;
    public const uint Left = 0x25;
    public const uint Up = 0x26;
    public const uint Right = 0x27;
    public const uint Down = 0x28;
}

/// <summary>
/// Pure gamepad translation. Dead zones, edge detection, the button mapping and
/// the cursor curve live here so they can be verified without a controller; the
/// service only polls and sinks the resulting actions.
/// </summary>
public static class GamepadLogic
{
    public const float DeadZone = 0.2f;
    public const byte TriggerThreshold = 51; // 0.2 * 255
    public const int CursorSpeed = 10;
    public const float CursorExponent = 1.5f;

    /// <summary>Keyboard keys simulated while input targets the game.</summary>
    public static IReadOnlyList<(GamepadButtons Flag, uint VirtualKey)> KeyboardMappings { get; } = new[]
    {
        (GamepadButtons.X, VirtualKeys.Enter),
        (GamepadButtons.Y, VirtualKeys.Escape),
        (GamepadButtons.DPadLeft, VirtualKeys.Left),
        (GamepadButtons.DPadUp, VirtualKeys.Up),
        (GamepadButtons.DPadRight, VirtualKeys.Right),
        (GamepadButtons.DPadDown, VirtualKeys.Down),
    };

    /// <summary>Mouse buttons simulated while input targets the game.</summary>
    public static IReadOnlyList<(GamepadButtons Flag, uint MouseButton)> MouseMappings { get; } = new[]
    {
        (GamepadButtons.A, SimulatedMouseButton.Left),
        (GamepadButtons.B, SimulatedMouseButton.Right),
    };

    public static GamepadButtons PressedButtons(GamepadButtons previous, GamepadButtons current)
        => current & ~previous;

    public static GamepadButtons ReleasedButtons(GamepadButtons previous, GamepadButtons current)
        => previous & ~current;

    /// <summary>Both thumb-stick clicks pressed together toggle simulated input.</summary>
    public static bool IsSimulateInputToggle(GamepadButtons previous, GamepadButtons current)
    {
        const GamepadButtons both = GamepadButtons.LeftThumb | GamepadButtons.RightThumb;
        return (PressedButtons(previous, current) & both) == both;
    }

    /// <summary>Start+Back pressed together always releases simulated input.</summary>
    public static bool IsStopRequested(GamepadButtons previous, GamepadButtons current)
    {
        const GamepadButtons both = GamepadButtons.Start | GamepadButtons.Back;
        return (PressedButtons(previous, current) & both) == both;
    }

    /// <summary>
    /// First navigation intent of a reading. The order is fixed so a single poll
    /// never reports two conflicting moves.
    /// </summary>
    public static GamepadUiAction TranslateNavigation(GamepadButtons previous, GamepadButtons current)
    {
        var pressed = PressedButtons(previous, current);
        if ((pressed & GamepadButtons.A) != 0) return GamepadUiAction.Confirm;
        if ((pressed & GamepadButtons.B) != 0) return GamepadUiAction.Back;
        if ((pressed & GamepadButtons.Y) != 0) return GamepadUiAction.Back;
        if ((pressed & GamepadButtons.Start) != 0) return GamepadUiAction.Menu;
        if ((pressed & GamepadButtons.DPadUp) != 0) return GamepadUiAction.Up;
        if ((pressed & GamepadButtons.DPadDown) != 0) return GamepadUiAction.Down;
        if ((pressed & GamepadButtons.DPadLeft) != 0) return GamepadUiAction.Left;
        if ((pressed & GamepadButtons.DPadRight) != 0) return GamepadUiAction.Right;
        return GamepadUiAction.None;
    }

    public static bool IsLeftTriggerPressed(byte previous, byte current)
        => current >= TriggerThreshold && previous < TriggerThreshold;

    /// <summary>
    /// Cursor movement for the left thumb stick. Returns a zero delta inside the
    /// dead zone; the repeat counter accelerates movement while the stick is held.
    /// </summary>
    public static (int Dx, int Dy) MoveCursor(GamepadState state, ref int repeatCount)
    {
        float x = state.LeftThumbX / 32767f;
        float y = state.LeftThumbY / 32767f;
        float magnitude = MathF.Sqrt(x * x + y * y);
        if (magnitude < DeadZone)
        {
            repeatCount = 0;
            return (0, 0);
        }
        repeatCount++;
        float exp = MathF.Pow(magnitude, CursorExponent);
        float gain = 1f + MathF.Min(repeatCount, 250) / 125f;
        int dx = (int)(x * CursorSpeed * exp * gain);
        int dy = (int)(-y * CursorSpeed * exp * gain);
        return (dx, dy);
    }

    public static (int Dx, int Dy) Scroll(GamepadState state)
    {
        float x = state.RightThumbX / 32767f;
        float y = state.RightThumbY / 32767f;
        float magnitude = MathF.Sqrt(x * x + y * y);
        if (magnitude < DeadZone) return (0, 0);
        int dx = MathF.Abs(x) < DeadZone ? 0 : (int)(x * MathF.Pow(magnitude, CursorExponent) * 10);
        int dy = MathF.Abs(y) < DeadZone ? 0 : (int)(y * MathF.Pow(magnitude, CursorExponent) * 10);
        return (dx, dy);
    }
}

/// <summary>
/// Tracks what simulated input is currently held down. Everything recorded here
/// must be released when the target loses focus, the game exits or the device
/// disconnects, so no key or mouse button can stay pressed in another app.
/// </summary>
public sealed class SimulatedInputState
{
    private readonly HashSet<uint> _keys = new();
    private readonly HashSet<uint> _buttons = new();

    public bool HasActiveInput => _keys.Count > 0 || _buttons.Count > 0;
    public int ActiveKeyCount => _keys.Count;
    public int ActiveButtonCount => _buttons.Count;

    public bool KeyDown(uint virtualKey) => _keys.Add(virtualKey);
    public bool KeyUp(uint virtualKey) => _keys.Remove(virtualKey);
    public bool MouseDown(uint button) => _buttons.Add(button);
    public bool MouseUp(uint button) => _buttons.Remove(button);

    public bool IsKeyDown(uint virtualKey) => _keys.Contains(virtualKey);
    public bool IsMouseDown(uint button) => _buttons.Contains(button);

    public IReadOnlyList<SimulatedInputRelease> ReleaseAll()
    {
        var releases = new List<SimulatedInputRelease>(_keys.Count + _buttons.Count);
        foreach (uint key in _keys) releases.Add(new SimulatedInputRelease(SimulatedInputKind.KeyUp, key));
        foreach (uint button in _buttons) releases.Add(new SimulatedInputRelease(SimulatedInputKind.MouseButtonUp, button));
        _keys.Clear();
        _buttons.Clear();
        return releases;
    }

    public void Clear()
    {
        _keys.Clear();
        _buttons.Clear();
    }
}
