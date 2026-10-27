using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using GenShin_Launcher_Plus.Helper;

namespace GenShin_Launcher_Plus.Service.Runtime;

public static class HotkeyModifiers
{
    public const uint None = 0;
    public const uint Alt = 0x0001;
    public const uint Control = 0x0002;
    public const uint Shift = 0x0004;
    public const uint Windows = 0x0008;
    public const uint NoRepeat = 0x4000;
}

public readonly record struct HotkeyGesture(uint Modifiers, uint Key)
{
    public bool IsEmpty => Modifiers == 0 && Key == 0;
    public static HotkeyGesture Disabled => new(0, 0);
    public string Text => HotkeyText.Format(this);
    public override string ToString() => Text;
}

/// <summary>
/// Parses and formats global shortcut text. A shortcut that would swallow an
/// ordinary letter without a modifier is rejected, because a global hotkey must
/// not steal normal typing from other applications.
/// </summary>
public static class HotkeyText
{
    private const int VkF1 = 0x70;
    private const int VkF12 = 0x7B;

    private static readonly Dictionary<string, uint> ModifierNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CTRL"] = HotkeyModifiers.Control,
        ["CONTROL"] = HotkeyModifiers.Control,
        ["ALT"] = HotkeyModifiers.Alt,
        ["MENU"] = HotkeyModifiers.Alt,
        ["SHIFT"] = HotkeyModifiers.Shift,
        ["WIN"] = HotkeyModifiers.Windows,
        ["WINDOWS"] = HotkeyModifiers.Windows,
    };

    private static readonly Dictionary<string, uint> KeyNames = BuildKeyNames();
    private static readonly Dictionary<uint, string> KeyDisplayNames = BuildDisplayNames();

    public static bool TryParse(string? text, out HotkeyGesture gesture, out string message)
    {
        gesture = HotkeyGesture.Disabled;
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(text) || text.Trim() == "0") return true;

        uint modifiers = 0;
        uint key = 0;
        foreach (string raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            string token = raw.Trim();
            if (token.Length == 0) continue;
            if (ModifierNames.TryGetValue(token, out uint modifier))
            {
                modifiers |= modifier;
                continue;
            }
            if (KeyNames.TryGetValue(token, out uint value))
            {
                if (key != 0)
                {
                    message = "快捷键只能包含一个主键。";
                    return false;
                }
                key = value;
                continue;
            }
            message = $"无法识别按键“{token}”。";
            return false;
        }

        if (key == 0)
        {
            message = "快捷键缺少主键，例如 Ctrl+Alt+D。";
            return false;
        }
        if (modifiers == 0 && (key < VkF1 || key > VkF12))
        {
            message = "全局快捷键需要至少一个修饰键（Ctrl/Alt/Shift/Win）。";
            return false;
        }

        gesture = new HotkeyGesture(modifiers, key);
        return true;
    }

    public static string Format(HotkeyGesture gesture)
    {
        if (gesture.IsEmpty) return "未设置";
        var parts = new List<string>();
        if ((gesture.Modifiers & HotkeyModifiers.Control) != 0) parts.Add("Ctrl");
        if ((gesture.Modifiers & HotkeyModifiers.Alt) != 0) parts.Add("Alt");
        if ((gesture.Modifiers & HotkeyModifiers.Shift) != 0) parts.Add("Shift");
        if ((gesture.Modifiers & HotkeyModifiers.Windows) != 0) parts.Add("Win");
        parts.Add(KeyDisplayNames.TryGetValue(gesture.Key, out string? name) ? name : $"0x{gesture.Key:X2}");
        return string.Join("+", parts);
    }

    private static Dictionary<string, uint> BuildKeyNames()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        for (char c = 'A'; c <= 'Z'; c++) map[c.ToString()] = c;
        for (int i = 0; i <= 9; i++) map[i.ToString()] = (uint)('0' + i);
        for (int i = 1; i <= 12; i++) map["F" + i] = (uint)(0x6F + i);
        for (int i = 0; i <= 9; i++) map["PAD" + i] = (uint)(0x60 + i);

        map["SPACE"] = 0x20;
        map["TAB"] = 0x09;
        map["ENTER"] = 0x0D;
        map["RETURN"] = 0x0D;
        map["ESC"] = 0x1B;
        map["ESCAPE"] = 0x1B;
        map["BACKSPACE"] = 0x08;
        map["BACK"] = 0x08;
        map["INSERT"] = 0x2D;
        map["INS"] = 0x2D;
        map["DELETE"] = 0x2E;
        map["DEL"] = 0x2E;
        map["HOME"] = 0x24;
        map["END"] = 0x23;
        map["PAGEUP"] = 0x21;
        map["PGUP"] = 0x21;
        map["PAGEDOWN"] = 0x22;
        map["PGDN"] = 0x22;
        map["CAPSLOCK"] = 0x14;
        map["NUMLOCK"] = 0x90;
        map["SCROLLLOCK"] = 0x91;
        map["PAUSE"] = 0x13;
        map["PRINTSCREEN"] = 0x2C;
        map["PRTSC"] = 0x2C;
        map["LEFT"] = 0x25;
        map["UP"] = 0x26;
        map["RIGHT"] = 0x27;
        map["DOWN"] = 0x28;
        map["←"] = 0x25;
        map["↑"] = 0x26;
        map["→"] = 0x27;
        map["↓"] = 0x28;
        map["`"] = 0xC0;
        map["-"] = 0xBD;
        map["="] = 0xBB;
        map["["] = 0xDB;
        map["]"] = 0xDD;
        map["\\"] = 0xDC;
        map[";"] = 0xBA;
        map["'"] = 0xDE;
        map[","] = 0xBC;
        map["."] = 0xBE;
        map["/"] = 0xBF;
        return map;
    }

    private static Dictionary<uint, string> BuildDisplayNames()
    {
        var map = new Dictionary<uint, string>();
        for (char c = 'A'; c <= 'Z'; c++) map.TryAdd(c, c.ToString());
        for (int i = 0; i <= 9; i++) map.TryAdd((uint)('0' + i), i.ToString());
        for (int i = 1; i <= 12; i++) map.TryAdd((uint)(0x6F + i), "F" + i);
        for (int i = 0; i <= 9; i++) map.TryAdd((uint)(0x60 + i), "Pad" + i);
        map.TryAdd(0x20, "Space");
        map.TryAdd(0x09, "Tab");
        map.TryAdd(0x0D, "Enter");
        map.TryAdd(0x1B, "Esc");
        map.TryAdd(0x08, "Backspace");
        map.TryAdd(0x2D, "Insert");
        map.TryAdd(0x2E, "Delete");
        map.TryAdd(0x24, "Home");
        map.TryAdd(0x23, "End");
        map.TryAdd(0x21, "PageUp");
        map.TryAdd(0x22, "PageDown");
        map.TryAdd(0x14, "CapsLock");
        map.TryAdd(0x90, "NumLock");
        map.TryAdd(0x91, "ScrollLock");
        map.TryAdd(0x13, "Pause");
        map.TryAdd(0x2C, "PrintScreen");
        map.TryAdd(0x25, "←");
        map.TryAdd(0x26, "↑");
        map.TryAdd(0x27, "→");
        map.TryAdd(0x28, "↓");
        map.TryAdd(0xC0, "`");
        map.TryAdd(0xBD, "-");
        map.TryAdd(0xBB, "=");
        map.TryAdd(0xDB, "[");
        map.TryAdd(0xDD, "]");
        map.TryAdd(0xDC, "\\");
        map.TryAdd(0xBA, ";");
        map.TryAdd(0xDE, "'");
        map.TryAdd(0xBC, ",");
        map.TryAdd(0xBE, ".");
        map.TryAdd(0xBF, "/");
        return map;
    }
}

public interface IHotkeyRegistrar
{
    bool TryRegister(int id, uint modifiers, uint key, out int errorCode);
    void Unregister(int id);
}

/// <summary>Registers hotkeys on a hidden message window owned by the launcher.</summary>
public sealed class Win32HotkeyRegistrar : IHotkeyRegistrar, IDisposable
{
    private const int WmHotkey = 0x0312;
    private const nint HwndMessage = -3;
    private readonly HwndSource _source;
    private bool _disposed;

    public event EventHandler<int>? HotkeyPressed;

    public Win32HotkeyRegistrar()
    {
        var parameters = new HwndSourceParameters("GenshinLauncherPlusHotkeys")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ParentWindow = HwndMessage,
        };
        _source = new HwndSource(parameters);
        _source.AddHook(WndProc);
    }

    public bool TryRegister(int id, uint modifiers, uint key, out int errorCode)
    {
        bool ok = RegisterHotKey(_source.Handle, id, modifiers | HotkeyModifiers.NoRepeat, key);
        errorCode = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }

    public void Unregister(int id)
    {
        try { UnregisterHotKey(_source.Handle, id); }
        catch { /* the message window is already gone */ }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            handled = true;
            HotkeyPressed?.Invoke(this, (int)wParam);
        }
        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            _source.RemoveHook(WndProc);
            _source.Dispose();
        }
        catch { }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(nint hWnd, int id);
}

public sealed class HotkeyBinding
{
    public HotkeyBinding(string configKey, int id, string description, HotkeyGesture defaultGesture)
    {
        ConfigKey = configKey;
        Id = id;
        Description = description;
        DefaultGesture = defaultGesture;
        Gesture = defaultGesture;
    }

    public string ConfigKey { get; }
    public int Id { get; }
    public string Description { get; }
    public HotkeyGesture DefaultGesture { get; }

    /// <summary>Gesture the user asked for; equals the registered one unless a conflict occurred.</summary>
    public HotkeyGesture Gesture { get; internal set; }

    public HotkeyGesture RegisteredGesture { get; internal set; } = HotkeyGesture.Disabled;
    public bool IsRegistered { get; internal set; }
    public int LastErrorCode { get; internal set; }
    public bool IsDisabled => Gesture.IsEmpty;

    public string StatusText
    {
        get
        {
            if (IsDisabled) return "未设置";
            if (IsRegistered) return "已注册";
            if (LastErrorCode == ErrorHotkeyAlreadyRegistered) return "已被其他程序占用，请更换快捷键";
            if (LastErrorCode != 0) return $"注册失败（错误码 {LastErrorCode}）";
            return "未注册";
        }
    }

    public const int ErrorHotkeyAlreadyRegistered = 1409;
}

/// <summary>
/// Owns the launcher's global shortcuts: loading, conflict reporting,
/// dispatching and releasing every registration on exit so no hotkey is left
/// bound to a closing process.
/// </summary>
public sealed class HotkeyService : IDisposable
{
    public const int IdShowMainWindow = 44444;
    public const int IdScreenshotCapture = 44445;
    public const int IdToggleOverlay = 44446;

    private readonly Func<string, string?> _read;
    private readonly Action<string, string?> _write;
    private readonly Dictionary<int, HotkeyBinding> _byId = new();
    private readonly List<HotkeyBinding> _bindings = new();
    private IHotkeyRegistrar? _registrar;
    private bool _disposed;

    public event EventHandler<HotkeyBinding>? Activated;

    public HotkeyService(Func<string, string?> read, Action<string, string?> write)
    {
        _read = read;
        _write = write;
        Add(new HotkeyBinding("HotkeyShowMainWindow", IdShowMainWindow, "显示启动器主窗口",
            new HotkeyGesture(HotkeyModifiers.Alt, 0x53)));
        Add(new HotkeyBinding("HotkeyScreenshotCapture", IdScreenshotCapture, "立即截图",
            new HotkeyGesture(HotkeyModifiers.Alt, 0x44)));
        Add(new HotkeyBinding("HotkeyToggleOverlay", IdToggleOverlay, "显示或隐藏游戏浮层",
            new HotkeyGesture(HotkeyModifiers.Alt, 0x58)));
    }

    public IReadOnlyList<HotkeyBinding> Bindings => _bindings;

    public HotkeyBinding? FindById(int id) => _byId.TryGetValue(id, out var binding) ? binding : null;

    public HotkeyBinding? FindByConfigKey(string configKey)
        => _bindings.FirstOrDefault(x => string.Equals(x.ConfigKey, configKey, StringComparison.Ordinal));

    /// <summary>Loads the persisted gestures and registers every enabled binding.</summary>
    public void RegisterAll(IHotkeyRegistrar registrar)
    {
        _registrar = registrar ?? throw new ArgumentNullException(nameof(registrar));
        foreach (var binding in _bindings)
        {
            binding.Gesture = LoadGesture(binding);
            Apply(binding, binding.Gesture, persist: false);
        }
    }

    public void UnregisterAll()
    {
        if (_registrar is null) return;
        foreach (var binding in _bindings)
        {
            _registrar.Unregister(binding.Id);
            binding.IsRegistered = false;
            binding.RegisteredGesture = HotkeyGesture.Disabled;
            binding.LastErrorCode = 0;
        }
    }

    /// <summary>Applies a user-entered shortcut and reports whether it took effect.</summary>
    public bool TryApply(string configKey, string? text, out string message)
    {
        var binding = FindByConfigKey(configKey);
        if (binding is null)
        {
            message = "未知的快捷键项。";
            return false;
        }
        if (!HotkeyText.TryParse(text, out var gesture, out message)) return false;

        if (gesture.IsEmpty)
        {
            Apply(binding, gesture, persist: true);
            message = $"{binding.Description} 的快捷键已清除。";
            return true;
        }

        bool ok = Apply(binding, gesture, persist: true);
        message = ok
            ? $"{binding.Description} 已设置为 {gesture.Text}。"
            : $"{binding.Description} 的 {gesture.Text} {binding.StatusText}。";
        return ok;
    }

    public string GetGestureText(string configKey)
    {
        var binding = FindByConfigKey(configKey);
        return binding is null ? "" : binding.Gesture.Text;
    }

    public void Dispatch(int id)
    {
        if (FindById(id) is { } binding) Activated?.Invoke(this, binding);
    }

    /// <summary>Handles WM_HOTKEY: returns true when the message belonged to us.</summary>
    public bool HandleWindowMessage(int message, nint wParam, out bool handled)
    {
        handled = false;
        const int wmHotkey = 0x0312;
        if (message != wmHotkey) return false;
        handled = true;
        Dispatch((int)wParam);
        return true;
    }

    private void Add(HotkeyBinding binding)
    {
        _bindings.Add(binding);
        _byId[binding.Id] = binding;
    }

    private HotkeyGesture LoadGesture(HotkeyBinding binding)
    {
        string? stored = _read(binding.ConfigKey);
        if (string.IsNullOrWhiteSpace(stored)) return binding.DefaultGesture;
        return HotkeyText.TryParse(stored, out var gesture, out _) ? gesture : binding.DefaultGesture;
    }

    private bool Apply(HotkeyBinding binding, HotkeyGesture gesture, bool persist)
    {
        if (_registrar is null)
        {
            binding.Gesture = gesture;
            binding.IsRegistered = false;
            binding.LastErrorCode = 0;
            return false;
        }

        binding.Gesture = gesture;
        if (gesture.IsEmpty)
        {
            _registrar.Unregister(binding.Id);
            binding.RegisteredGesture = HotkeyGesture.Disabled;
            binding.IsRegistered = false;
            binding.LastErrorCode = 0;
            if (persist) _write(binding.ConfigKey, "0");
            return true;
        }

        bool ok;
        try
        {
            ok = _registrar.TryRegister(binding.Id, gesture.Modifiers, gesture.Key, out int errorCode);
            binding.LastErrorCode = ok ? 0 : errorCode;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Hotkey registration failed for {binding.ConfigKey}: {ex.Message}", "Hotkey");
            binding.LastErrorCode = 0;
            ok = false;
        }

        binding.IsRegistered = ok;
        if (ok)
        {
            binding.RegisteredGesture = gesture;
            if (persist) _write(binding.ConfigKey, $"{gesture.Modifiers}+{gesture.Key}");
        }
        return ok;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnregisterAll();
        _registrar = null;
    }
}
