using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using GenShin_Launcher_Plus.Models;
using GenShin_Launcher_Plus.Service.Library;
using GenShin_Launcher_Plus.Service.Runtime;
using GenShin_Launcher_Plus.Service.Runtime.Gamepad;

internal static class B6Tests
{
    private sealed class ScriptedGamepadReader : IGamepadReader
    {
        private readonly Queue<GamepadState> _states = new();

        public void Push(GamepadState state) => _states.Enqueue(state);

        public bool TryRead(int index, out GamepadState state)
        {
            if (_states.Count == 0)
            {
                state = GamepadState.Disconnected;
                return false;
            }
            state = _states.Dequeue();
            return state.IsConnected;
        }
    }

    private sealed class RecordingInputSink : ISimulatedInputSink
    {
        public List<string> Calls { get; } = new();
        public void MoveMouse(int dx, int dy) => Calls.Add($"move:{dx},{dy}");
        public void MoveMouseTo(int x, int y) => Calls.Add($"moveTo:{x},{y}");
        public void Scroll(int dx, int dy) => Calls.Add($"scroll:{dx},{dy}");
        public void KeyDown(uint virtualKey) => Calls.Add($"keydown:{virtualKey}");
        public void KeyUp(uint virtualKey) => Calls.Add($"keyup:{virtualKey}");
        public void MouseButtonDown(uint button) => Calls.Add($"mousedown:{button}");
        public void MouseButtonUp(uint button) => Calls.Add($"mouseup:{button}");
    }

    private sealed class FakeHotkeyRegistrar : IHotkeyRegistrar
    {
        public Dictionary<int, (uint Modifiers, uint Key)> Registered { get; } = new();
        public HashSet<string> Blocked { get; } = new(StringComparer.Ordinal);

        public bool TryRegister(int id, uint modifiers, uint key, out int errorCode)
        {
            if (Blocked.Contains($"{modifiers}+{key}"))
            {
                errorCode = HotkeyBinding.ErrorHotkeyAlreadyRegistered;
                return false;
            }
            Registered[id] = (modifiers, key);
            errorCode = 0;
            return true;
        }

        public void Unregister(int id) => Registered.Remove(id);
    }

    private sealed class EmptyProcessSource : IRunningGameProcessSource
    {
        public IReadOnlyList<Process> EnumerateGameProcesses() => Array.Empty<Process>();
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly string _json;
        public StubHttpHandler(string json) => _json = json;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(_json, System.Text.Encoding.UTF8, "application/json"),
            });
    }

    private static GamepadState Connected(
        GamepadButtons buttons,
        short leftX = 0,
        short leftY = 0,
        short rightX = 0,
        short rightY = 0,
        byte leftTrigger = 0)
        => new(true, buttons, leftTrigger, 0, leftX, leftY, rightX, rightY);

    private static RunningGameService NewRunningGames()
        => new(biz => null, new EmptyProcessSource());

    public static async Task RunAsync(Action<string, bool> check)
    {
        RunIdentityChecks(check);
        RunOverlayChecks(check);
        RunHotkeyChecks(check);
        RunGamepadLogicChecks(check);
        RunGamepadServiceChecks(check);
        await RunCloudChecksAsync(check);
    }

    private static void RunIdentityChecks(Action<string, bool> check)
    {
        var registered = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["starrail_cn"] = @"C:\Games\StarRail CN",
            ["starrail_global"] = @"C:\Games\StarRail Global",
            ["genshin_cn"] = @"C:\Games\原神 国服",
        };

        check("B6 resolves a shared executable only through its registered path",
            GameProcessIdentity.ResolveGameBiz(@"C:\Games\StarRail Global\StarRail.exe", "StarRail", b => registered.GetValueOrDefault(b.Value))?.Value == "starrail_global"
            && GameProcessIdentity.ResolveGameBiz(@"C:\Games\StarRail CN\StarRail.exe", "StarRail", b => registered.GetValueOrDefault(b.Value))?.Value == "starrail_cn");
        check("B6 treats a shared executable name as ambiguous",
            GameProcessIdentity.GetCandidateBizValues(@"D:\Other\StarRail.exe", "StarRail").Count > 1
            && GameProcessIdentity.GetCandidateBizValues(@"D:\Anywhere\GenshinImpact.exe", "GenshinImpact").Count == 1);
        // GameBiz converts implicitly from string, so `is null` here also pins that
        // an unresolved lookup is a true null and not an empty GameBiz.
        var withoutEvidence = GameProcessIdentity.ResolveGameBiz(@"D:\Other\StarRail.exe", "StarRail", _ => null);
        check("B6 refuses to guess a server for an unregistered shared executable", withoutEvidence is null);
        var unrelatedDirectory = GameProcessIdentity.ResolveGameBiz(@"D:\Other\StarRail.exe", "StarRail", b => registered.GetValueOrDefault(b.Value));
        check("B6 does not accept an unrelated directory as a registered install", unrelatedDirectory is null);
        check("B6 resolves a unique executable name without a registered path",
            GameProcessIdentity.ResolveGameBiz(@"D:\Anywhere\GenshinImpact.exe", "GenshinImpact", b => null)?.Value == "genshin_global");
        check("B6 ignores processes that are not game clients",
            GameProcessIdentity.ResolveGameBiz(@"C:\Windows\notepad.exe", "notepad", b => null) is null
            && !GameProcessIdentity.IsKnownGameExecutable(@"C:\Windows\notepad.exe", "notepad"));
        check("B6 known executables drive external discovery",
            GameProcessIdentity.KnownExecutableNames().Contains("StarRail")
            && GameProcessIdentity.KnownExecutableNames().Contains("YuanShen"));

        var keyA = RunningGameInfo.BuildIdentityKey(100, 111, @"C:\Games\a\YuanShen.exe");
        var keyB = RunningGameInfo.BuildIdentityKey(100, 222, @"C:\Games\a\YuanShen.exe");
        var keyC = RunningGameInfo.BuildIdentityKey(100, 111, @"C:\Games\b\YuanShen.exe");
        check("B6 process identity separates pid reuse and same-name clients",
            keyA != keyB && keyA != keyC);
        check("B6 process identity folds path casing",
            keyA == RunningGameInfo.BuildIdentityKey(100, 111, @"C:\Games\a\yUaNsHeN.exe")
            && RunningGameInfo.BuildIdentityKey(100, 111, @"C:\Games\A\") == RunningGameInfo.BuildIdentityKey(100, 111, @"c:\games\a"));
        check("B6 identity paths tolerate trailing separators and casing",
            RunningGameInfo.PathsEqual(@"C:\Games\A\", @"c:\games\a")
            && !RunningGameInfo.PathsEqual(@"C:\Games\A", @"C:\Games\B"));

        var registry = new RunningGameRegistry();
        int started = 0;
        int exited = 0;
        registry.GameStarted += (_, _) => started++;
        registry.GameExited += (_, _) => exited++;

        var first = new RunningGameInfo(new GameBiz("genshin_cn"), 4242, "YuanShen", 111, @"C:\Games\原神 国服\YuanShen.exe", null) { WindowHandle = 77 };
        var duplicate = first with { };
        var second = new RunningGameInfo(new GameBiz("starrail_cn"), 5150, "StarRail", 222, @"C:\Games\StarRail CN\StarRail.exe", null);
        check("B6 registers a running game and rejects the duplicate identity",
            registry.Add(first) && !registry.Add(duplicate) && registry.Count == 1 && started == 1);
        check("B6 tracks the latest active instance and can switch foreground",
            registry.Add(second) && registry.LatestActive?.ProcessId == 5150
            && registry.SetForeground(first) && registry.LatestActive?.ProcessId == 4242);
        check("B6 answers per-game questions without confusing other servers",
            registry.IsRunning(new GameBiz("genshin_cn")) && !registry.IsRunning(new GameBiz("genshin_global")));
        check("B6 removes exited instances and reports them",
            registry.RemoveWhere(x => x.ProcessId == 4242) == 1 && exited == 1 && registry.Count == 1
            && registry.LatestActive?.ProcessId == 5150);
        check("B6 rejects a foreground update for an unknown instance",
            !registry.SetForeground(first) && !registry.SetForegroundByProcessId(9999));
        registry.Clear();
        check("B6 clears the registry and reports every exit",
            registry.Count == 0 && exited == 2 && registry.LatestActive is null);

        var service = NewRunningGames();
        try
        {
            var info = service.Track(new GameBiz("starrail_global"), Process.GetCurrentProcess());
            check("B6 describes a live process with pid, start time and path",
                info is not null && info.ProcessId == Environment.ProcessId && info.HasKnownStartTime
                && info.ProcessName.Length > 0
                && info.IdentityKey.StartsWith(info.ProcessId.ToString(), StringComparison.Ordinal));
            check("B6 keeps live instances and prunes only exited ones",
                service.PruneExited() == 0 && service.LatestActive?.ProcessId == Environment.ProcessId);
            check("B6 reports an unknown pid as exited instead of tracking it",
                RunningGameService.HasExited(new RunningGameInfo(new GameBiz("genshin_cn"), int.MaxValue, "gone", 1, null, null)));
            check("B6 external discovery stays empty when no game client is running",
                service.DiscoverExternalGames() == 0);
        }
        finally
        {
            service.Dispose();
        }
    }

    private static void RunOverlayChecks(Action<string, bool> check)
    {
        var primary = new ScreenBounds(0, 0, 1920, 1080);
        var secondary = new ScreenBounds(1920, 0, 2560, 1440);
        var screens = new[] { primary, secondary };

        check("B6 overlay matches the game client area on the primary display",
            OverlayLayout.TryPlace(100, 50, 1280, 720, screens, out var primaryPlacement)
            && primaryPlacement.X == 100 && primaryPlacement.Y == 50
            && primaryPlacement.Width == 1280 && primaryPlacement.Height == 720);
        check("B6 overlay follows a window on another monitor",
            OverlayLayout.TryPlace(2200, 120, 1600, 900, screens, out var secondPlacement)
            && secondPlacement.X == 2200 && secondPlacement.Y == 120
            && secondPlacement.Width == 1600 && secondPlacement.Height == 900
            && secondPlacement.Right <= secondary.Right);
        check("B6 overlay clamps a window that extends past the display edge",
            OverlayLayout.TryPlace(-200, -100, 1920, 1080, new[] { primary }, out var clamped)
            && clamped.X == 0 && clamped.Y == 0
            && clamped.Width <= primary.Width && clamped.Height <= primary.Height);
        check("B6 overlay keeps a usable minimum size for a tiny client area",
            OverlayLayout.TryPlace(10, 10, 40, 30, new[] { primary }, out var minimum)
            && minimum.Width >= OverlayLayout.MinWidth && minimum.Height >= OverlayLayout.MinHeight);
        check("B6 overlay refuses a window that is not on any display",
            !OverlayLayout.TryPlace(50_000, 50_000, 800, 600, screens, out _));
        check("B6 overlay refuses an invalid client area",
            !OverlayLayout.TryPlace(0, 0, 0, 600, screens, out _));

        var game = new RunningGameInfo(new GameBiz("genshin_cn"), 10, "YuanShen", 1, null, null);
        check("B6 overlay refuses to open without a running game",
            !OverlayService.EvaluateCore(null, false, false).CanOpen);
        check("B6 overlay refuses to open before the game window exists",
            !OverlayService.EvaluateCore(game, false, false).CanOpen);
        check("B6 overlay refuses a minimized game window",
            !OverlayService.EvaluateCore(game, true, true).CanOpen);
        check("B6 overlay opens for a visible tracked game",
            OverlayService.EvaluateCore(game, true, false).CanOpen);
    }

    private static void RunHotkeyChecks(Action<string, bool> check)
    {
        check("B6 parses a modifier combination",
            HotkeyText.TryParse("Ctrl+Alt+D", out var parsed, out _)
            && parsed.Modifiers == (HotkeyModifiers.Control | HotkeyModifiers.Alt) && parsed.Key == 0x44u);
        check("B6 formats shortcuts in a stable order",
            HotkeyText.Format(new HotkeyGesture(HotkeyModifiers.Shift | HotkeyModifiers.Control, 0x41u)) == "Ctrl+Shift+A");
        check("B6 treats an empty value as a disabled shortcut",
            HotkeyText.TryParse("", out var empty, out _) && empty.IsEmpty
            && HotkeyText.TryParse("0", out var disabled, out _) && disabled.IsEmpty);
        check("B6 allows a bare function key but rejects a bare letter",
            HotkeyText.TryParse("F5", out var functionKey, out _) && functionKey.Key == 0x74u
            && !HotkeyText.TryParse("D", out _, out _));
        check("B6 rejects unknown keys and multiple main keys",
            !HotkeyText.TryParse("Ctrl+NotAKey", out _, out _)
            && !HotkeyText.TryParse("Ctrl+A+B", out _, out _)
            && !HotkeyText.TryParse("Ctrl+", out _, out _));

        var store = new Dictionary<string, string>(StringComparer.Ordinal);
        var service = new HotkeyService(
            name => store.GetValueOrDefault(name),
            (name, value) => store[name] = value ?? "");
        var registrar = new FakeHotkeyRegistrar();
        service.RegisterAll(registrar);
        check("B6 registers the default shortcuts on a clean profile",
            registrar.Registered.Count == 3
            && service.Bindings.All(x => x.IsRegistered && x.StatusText == "已注册"));

        bool applied = service.TryApply("HotkeyScreenshotCapture", "Ctrl+Shift+D", out var appliedMessage);
        check("B6 persists and registers a changed shortcut",
            applied
            && registrar.Registered[HotkeyService.IdScreenshotCapture] == (HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x44u)
            && store["HotkeyScreenshotCapture"] == $"{HotkeyModifiers.Control | HotkeyModifiers.Shift}+68"
            && appliedMessage.Contains("Ctrl+Shift+D", StringComparison.Ordinal));

        check("B6 rejects an unsafe shortcut before touching the system",
            !service.TryApply("HotkeyScreenshotCapture", "D", out _)
            && service.FindByConfigKey("HotkeyScreenshotCapture")!.Gesture.Text == "Ctrl+Shift+D");

        registrar.Blocked.Add($"{HotkeyModifiers.Control | HotkeyModifiers.Alt}+88");
        bool conflict = service.TryApply("HotkeyToggleOverlay", "Ctrl+Alt+X", out var conflictMessage);
        var overlayBinding = service.FindByConfigKey("HotkeyToggleOverlay")!;
        check("B6 reports a shortcut conflict instead of reporting success",
            !conflict && !overlayBinding.IsRegistered
            && overlayBinding.LastErrorCode == HotkeyBinding.ErrorHotkeyAlreadyRegistered
            && conflictMessage.Contains("占用", StringComparison.Ordinal)
            && !store.ContainsKey("HotkeyToggleOverlay"));

        bool cleared = service.TryApply("HotkeyToggleOverlay", "0", out _);
        check("B6 clears a shortcut and unregisters it",
            cleared && !registrar.Registered.ContainsKey(HotkeyService.IdToggleOverlay)
            && store["HotkeyToggleOverlay"] == "0");

        service.RegisterAll(registrar);
        check("B6 reloads a disabled shortcut as disabled",
            !service.FindByConfigKey("HotkeyToggleOverlay")!.IsRegistered
            && service.FindByConfigKey("HotkeyToggleOverlay")!.IsDisabled);

        HotkeyBinding? activated = null;
        service.Activated += (_, binding) => activated = binding;
        bool handled = service.HandleWindowMessage(0x0312, HotkeyService.IdScreenshotCapture, out bool wasHandled);
        check("B6 dispatches WM_HOTKEY to the matching action",
            handled && wasHandled && activated?.Id == HotkeyService.IdScreenshotCapture);
        service.HandleWindowMessage(0x0001, HotkeyService.IdScreenshotCapture, out bool otherHandled);
        check("B6 ignores unrelated window messages", !otherHandled);

        service.UnregisterAll();
        check("B6 releases every registration on shutdown", registrar.Registered.Count == 0);
        service.Dispose();
    }

    private static void RunGamepadLogicChecks(Action<string, bool> check)
    {
        check("B6 detects button edges",
            GamepadLogic.PressedButtons(GamepadButtons.A, GamepadButtons.A | GamepadButtons.B) == GamepadButtons.B
            && GamepadLogic.ReleasedButtons(GamepadButtons.A | GamepadButtons.B, GamepadButtons.B) == GamepadButtons.A);
        check("B6 toggles simulated input only on a combined stick-click",
            GamepadLogic.IsSimulateInputToggle(GamepadButtons.None, GamepadButtons.LeftThumb | GamepadButtons.RightThumb)
            && !GamepadLogic.IsSimulateInputToggle(GamepadButtons.None, GamepadButtons.LeftThumb));
        check("B6 stops simulated input with Start+Back",
            GamepadLogic.IsStopRequested(GamepadButtons.None, GamepadButtons.Start | GamepadButtons.Back)
            && !GamepadLogic.IsStopRequested(GamepadButtons.None, GamepadButtons.Start));
        check("B6 translates navigation deterministically",
            GamepadLogic.TranslateNavigation(GamepadButtons.None, GamepadButtons.A) == GamepadUiAction.Confirm
            && GamepadLogic.TranslateNavigation(GamepadButtons.None, GamepadButtons.B) == GamepadUiAction.Back
            && GamepadLogic.TranslateNavigation(GamepadButtons.None, GamepadButtons.Start) == GamepadUiAction.Menu
            && GamepadLogic.TranslateNavigation(GamepadButtons.None, GamepadButtons.DPadDown) == GamepadUiAction.Down
            && GamepadLogic.TranslateNavigation(GamepadButtons.DPadDown, GamepadButtons.DPadDown) == GamepadUiAction.None);

        int repeats = 7;
        var idle = GamepadLogic.MoveCursor(Connected(GamepadButtons.None, leftX: 1000, leftY: 1000), ref repeats);
        check("B6 ignores cursor input inside the dead zone", idle == (0, 0) && repeats == 0);
        repeats = 200;
        var moved = GamepadLogic.MoveCursor(Connected(GamepadButtons.None, leftX: 20000, leftY: 20000), ref repeats);
        check("B6 applies the accelerated cursor curve with an inverted Y axis",
            moved.Dx > 0 && moved.Dy < 0 && repeats == 201);
        check("B6 keeps scrolling inside the dead zone",
            GamepadLogic.Scroll(Connected(GamepadButtons.None, rightX: 1000, rightY: 1000)) == (0, 0)
            && GamepadLogic.Scroll(Connected(GamepadButtons.None, rightX: 20000, rightY: 0)).Dx > 0);
        check("B6 fires the trigger edge once",
            GamepadLogic.IsLeftTriggerPressed(0, GamepadLogic.TriggerThreshold)
            && !GamepadLogic.IsLeftTriggerPressed(GamepadLogic.TriggerThreshold, GamepadLogic.TriggerThreshold)
            && !GamepadLogic.IsLeftTriggerPressed(GamepadLogic.TriggerThreshold, 0));
        check("B6 maps fixed keyboard and mouse buttons for simulation",
            GamepadLogic.KeyboardMappings.Any(x => x.Flag == GamepadButtons.X && x.VirtualKey == VirtualKeys.Enter)
            && GamepadLogic.MouseMappings.Any(x => x.Flag == GamepadButtons.A && x.MouseButton == SimulatedMouseButton.Left));

        var tracked = new SimulatedInputState();
        tracked.KeyDown(0x0D);
        tracked.MouseDown(SimulatedMouseButton.Left);
        var releases = tracked.ReleaseAll();
        check("B6 releases every held key and mouse button",
            releases.Count == 2 && !tracked.HasActiveInput
            && releases.Any(x => x.InputKind == SimulatedInputKind.KeyUp && x.Code == 0x0D)
            && releases.Any(x => x.InputKind == SimulatedInputKind.MouseButtonUp && x.Code == SimulatedMouseButton.Left));
    }

    private static void RunGamepadServiceChecks(Action<string, bool> check)
    {
        var running = NewRunningGames();
        running.Registry.Add(new RunningGameInfo(new GameBiz("genshin_cn"), 4321, "YuanShen", 1, null, null));
        var reader = new ScriptedGamepadReader();
        var sink = new RecordingInputSink();
        bool launcherActive = true;
        var navigation = new List<GamepadUiAction>();
        var gamepad = new GamepadService(running, reader, sink, () => 4321, () => launcherActive);
        gamepad.EnableNavigation = true;
        gamepad.NavigationRequested += (_, action) => navigation.Add(action);
        try
        {
            reader.Push(Connected(GamepadButtons.None));
            gamepad.PollOnce();
            reader.Push(Connected(GamepadButtons.DPadDown));
            gamepad.PollOnce();
            check("B6 raises launcher navigation while the launcher is active",
                navigation.Count == 1 && navigation[0] == GamepadUiAction.Down);

            reader.Push(Connected(GamepadButtons.None));
            gamepad.PollOnce();
            launcherActive = false;
            reader.Push(Connected(GamepadButtons.DPadUp));
            gamepad.PollOnce();
            check("B6 does not navigate while another window has focus", navigation.Count == 1);
            launcherActive = true;

            reader.Push(Connected(GamepadButtons.None));
            gamepad.PollOnce();
            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb));
            gamepad.PollOnce();
            check("B6 refuses simulated input until the user enables it", !gamepad.IsSimulateInputActive);

            reader.Push(Connected(GamepadButtons.None));
            gamepad.PollOnce();
            gamepad.EnableSimulateInput = true;
            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb));
            gamepad.PollOnce();
            check("B6 starts simulated input for a tracked game", gamepad.IsSimulateInputActive);

            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb));
            gamepad.PollOnce();
            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb | GamepadButtons.A));
            gamepad.PollOnce();
            check("B6 synthesizes a mouse press only for the focused target",
                sink.Calls.Contains($"mousedown:{SimulatedMouseButton.Left}") && gamepad.ActiveInputCount == 1);

            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb));
            gamepad.PollOnce();
            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb | GamepadButtons.X));
            gamepad.PollOnce();
            check("B6 maps X to the Enter key", sink.Calls.Contains($"keydown:{VirtualKeys.Enter}"));

            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb));
            gamepad.PollOnce();
            // The wheel is rate limited, so wait past one interval before asserting it.
            Thread.Sleep(150);
            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb, rightY: 20000));
            gamepad.PollOnce();
            check("B6 scrolls with the right stick",
                sink.Calls.Any(x => x.StartsWith("scroll:", StringComparison.Ordinal)));

            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb, leftX: 20000, leftY: 20000));
            gamepad.PollOnce();
            check("B6 moves the cursor with the left stick",
                sink.Calls.Any(x => x.StartsWith("move:", StringComparison.Ordinal)));

            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb));
            gamepad.PollOnce();
            sink.Calls.Clear();
            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb, leftTrigger: GamepadLogic.TriggerThreshold));
            gamepad.PollOnce();
            check("B6 does not move the cursor while locating the pointer",
                !sink.Calls.Any(x => x.StartsWith("move:", StringComparison.Ordinal)));

            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb | GamepadButtons.Start | GamepadButtons.Back));
            gamepad.PollOnce();
            check("B6 stops and releases simulated input",
                !gamepad.IsSimulateInputActive && gamepad.ActiveInputCount == 0);

            reader.Push(Connected(GamepadButtons.LeftThumb | GamepadButtons.RightThumb));
            gamepad.PollOnce();
            reader.Push(GamepadState.Disconnected);
            gamepad.PollOnce();
            check("B6 stops simulated input when the device disconnects",
                !gamepad.IsConnected && !gamepad.IsSimulateInputActive
                && gamepad.StatusText.Contains("断开", StringComparison.Ordinal));
        }
        finally
        {
            gamepad.Dispose();
            running.Dispose();
        }

        // Focus loss must release the input that is still held down.
        var focusRunning = NewRunningGames();
        focusRunning.Registry.Add(new RunningGameInfo(new GameBiz("genshin_cn"), 888, "YuanShen", 1, null, null));
        var focusReader = new ScriptedGamepadReader();
        var focusSink = new RecordingInputSink();
        int foregroundPid = 888;
        var focusGamepad = new GamepadService(focusRunning, focusReader, focusSink, () => foregroundPid, () => true);
        focusGamepad.EnableSimulateInput = true;
        try
        {
            check("B6 enables simulated input for a tracked target", focusGamepad.StartSimulation());
            focusReader.Push(Connected(GamepadButtons.None));
            focusGamepad.PollOnce();
            focusReader.Push(Connected(GamepadButtons.A));
            focusGamepad.PollOnce();
            check("B6 presses the configured mouse button for a focused target",
                focusGamepad.IsTargetFocused && focusGamepad.ActiveInputCount == 1
                && focusSink.Calls.Contains($"mousedown:{SimulatedMouseButton.Left}"));

            focusSink.Calls.Clear();
            foregroundPid = 4242;
            focusReader.Push(Connected(GamepadButtons.A));
            focusGamepad.PollOnce();
            check("B6 releases held input when the target window loses focus",
                !focusGamepad.IsTargetFocused && focusGamepad.ActiveInputCount == 0
                && focusSink.Calls.Contains($"mouseup:{SimulatedMouseButton.Left}"));
        }
        finally
        {
            focusGamepad.Dispose();
            focusRunning.Dispose();
        }

        var emptyRunning = NewRunningGames();
        var emptyGamepad = new GamepadService(emptyRunning, new ScriptedGamepadReader(), new RecordingInputSink(), () => 0, () => true);
        try
        {
            check("B6 cannot start simulated input without a running game",
                !emptyGamepad.StartSimulation() && !emptyGamepad.IsSimulateInputActive);
        }
        finally
        {
            emptyGamepad.Dispose();
            emptyRunning.Dispose();
        }
    }

    private static async Task RunCloudChecksAsync(Action<string, bool> check)
    {
        using var catalog = new CloudGachaService();
        check("B6 marks cloud gacha support per server",
            catalog.IsSupported(new GameBiz("genshin_cn")) && catalog.IsSupported(new GameBiz("zzz_cn"))
            && !catalog.IsSupported(new GameBiz("starrail_cn")));

        var unsupported = CloudGameService.Describe(new GameBiz("starrail_cn"));
        check("B6 reports cloud clients as unsupported for other games",
            !unsupported.Supported && !unsupported.CanStart && unsupported.DownloadUrl is null);
        var genshinCloud = CloudGameService.Describe(new GameBiz("genshin_cn"));
        check("B6 reports cloud client state with a download fallback",
            genshinCloud.Supported
            && genshinCloud.DownloadUrl!.StartsWith("https://", StringComparison.Ordinal));
        check("B6 never reports a startable state for an unsupported server",
            !CloudGameService.Describe(new GameBiz("genshin_bilibili")).Supported
            && CloudGameService.FindRunningProcessId("") is null);

        const string genshinLink = "https://webstatic.mihoyo.com/hk4e/event/e20190909gacha-v2/index.html?authkey=fixture%2Btoken&lang=zh-cn";
        var markup = $"<html><body><a href=\"{genshinLink.Replace("&", "&amp;")}\">记录</a></body></html>";
        check("B6 extracts an official record link from the cloud page markup",
            CloudGachaService.TryExtractGachaUrl(new GameBiz("genshin_cn"), markup, out var extracted, out _)
            && extracted == genshinLink.Replace("&amp;", "&"));
        check("B6 rejects a link without an authkey",
            !CloudGachaService.TryExtractGachaUrl(new GameBiz("genshin_cn"),
                "https://webstatic.mihoyo.com/hk4e/event/e20190909gacha/index.html?lang=zh-cn", out _, out var missingKey)
            && missingKey.Contains("authkey", StringComparison.Ordinal));
        check("B6 rejects a non-official host",
            !CloudGachaService.TryExtractGachaUrl(new GameBiz("genshin_cn"),
                "https://example.com/hk4e/event/e20190909gacha?authkey=x", out _, out _));
        check("B6 rejects a link for another server",
            !CloudGachaService.TryExtractGachaUrl(new GameBiz("genshin_global"), genshinLink, out _, out _));
        check("B6 redacts the authkey in any description",
            !CloudGachaService.DescribeUrl(genshinLink).Contains("fixture", StringComparison.Ordinal)
            && CloudGachaService.DescribeUrl(genshinLink).Contains("authkey 已隐藏", StringComparison.Ordinal));

        var root = Path.Combine(Path.GetTempPath(), "glp-b6-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var archive = new GachaArchiveService(Path.Combine(root, "gacha.json"));
            using var pending = new CloudGachaService();
            check("B6 has no pending credential before a link is accepted",
                !pending.HasPendingCredential && pending.PendingDescription.Contains("尚未", StringComparison.Ordinal));
            bool accepted = pending.AcceptCallback(new GameBiz("genshin_cn"), genshinLink, out _);
            check("B6 keeps an accepted link in memory only",
                accepted && pending.HasPendingCredential
                && !pending.PendingDescription.Contains("fixture", StringComparison.Ordinal));
            check("B6 cannot sync before a link is accepted",
                await ThrowsAsync<InvalidOperationException>(() =>
                    new CloudGachaService().SyncAsync(new GameBiz("genshin_cn"), archive)));

            const string otherRoleJson = """{"retcode":0,"data":{"list":[{"uid":"123456789","id":"1000","gacha_type":"301","name":"测试","rank_type":"5","time":"2026-09-20 12:00:00"}]}}""";
            using var mismatch = new CloudGachaService(() => new GachaSyncService(new HttpClient(new StubHttpHandler(otherRoleJson))));
            mismatch.AcceptCallback(new GameBiz("genshin_cn"), genshinLink, out _);
            bool rejected = await ThrowsAsync<InvalidDataException>(() =>
                mismatch.SyncAsync(new GameBiz("genshin_cn"), archive, "100000001"));
            check("B6 refuses records that belong to another role",
                rejected && archive.Read().Count == 0 && !mismatch.HasPendingCredential);

            using var success = new CloudGachaService(() => new GachaSyncService(new HttpClient(new StubHttpHandler(otherRoleJson))));
            success.AcceptCallback(new GameBiz("genshin_cn"), genshinLink, out _);
            var result = await success.SyncAsync(new GameBiz("genshin_cn"), archive, "123456789");
            check("B6 imports cloud records and clears the credential afterwards",
                result.Success && result.Added == 1 && result.Uid == "123456789"
                && archive.Read().Count == 1 && !success.HasPendingCredential);

            pending.AcceptCallback(new GameBiz("genshin_cn"), genshinLink, out _);
            bool hadPending = pending.HasPendingCredential;
            pending.Cancel();
            check("B6 cancels a pending link and clears the session",
                hadPending && !pending.HasPendingCredential);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    private static async Task<bool> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try
        {
            await action().ConfigureAwait(false);
            return false;
        }
        catch (T)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }
}
