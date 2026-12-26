using System.Runtime.InteropServices;
using Sesame.Services.GameOptimizer;

namespace Sesame.Deck.Input;

/// <summary>Poll standard SDL bindings on one worker. Per-instance state survives device index changes.</summary>
internal static class SdlGamepads
{
    private const string Lib = "libSDL2-2.0.so.0";
    private const uint Controllers = 0x2000;
    [DllImport(Lib)] private static extern int SDL_InitSubSystem(uint flags);
    [DllImport(Lib)] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport(Lib)] private static extern int SDL_NumJoysticks();
    [DllImport(Lib)] private static extern int SDL_IsGameController(int index);
    [DllImport(Lib)] private static extern int SDL_JoystickGetDeviceInstanceID(int index);
    [DllImport(Lib)] private static extern int SDL_GameControllerAddMapping([MarshalAs(UnmanagedType.LPUTF8Str)] string map);
    [DllImport(Lib)] private static extern nint SDL_GameControllerOpen(int index);
    [DllImport(Lib)] private static extern void SDL_GameControllerClose(nint handle);
    [DllImport(Lib)] private static extern void SDL_GameControllerUpdate();
    [DllImport(Lib)] private static extern int SDL_GameControllerGetAttached(nint handle);
    [DllImport(Lib)] private static extern byte SDL_GameControllerGetButton(nint handle, int button);
    [DllImport(Lib)] private static extern short SDL_GameControllerGetAxis(nint handle, int axis);
    [DllImport(Lib)] private static extern int SDL_GameControllerEventState(int state);
    [DllImport(Lib)] private static extern int SDL_JoystickEventState(int state);

    private static readonly (int Button, PadAction Action)[] Buttons =
    [
        (0, PadAction.Confirm), (1, PadAction.Back), (2, PadAction.Native), (3, PadAction.Gamepads),
        (4, PadAction.Menu), (6, PadAction.Menu), (9, PadAction.PrevTab), (10, PadAction.NextTab),
        (11, PadAction.Up), (12, PadAction.Down), (13, PadAction.Left), (14, PadAction.Right),
        (7, PadAction.Projects), (8, PadAction.CheckPads)
    ];

    private sealed class Pad(nint handle)
    {
        public nint Handle => handle;
        private int _held;
        private bool _initial = true;

        public void Read(Action<PadAction> send)
        {
            var x = SDL_GameControllerGetAxis(handle, 0);
            var y = SDL_GameControllerGetAxis(handle, 1);
            int mask = 0;
            foreach (var (button, action) in Buttons)
            {
                var axis = action switch
                {
                    PadAction.Left => x < -16000, PadAction.Right => x > 16000,
                    PadAction.Up => y < -16000, PadAction.Down => y > 16000, _ => false
                };
                if (!axis && SDL_GameControllerGetButton(handle, button) == 0) continue;
                var bit = 1 << (int)action;
                if (!_initial && ((_held | mask) & bit) == 0) send(action);
                mask |= bit;
            }
            _held = mask;
            _initial = false;
        }
    }

    public static bool Run(CancellationToken token, Action<PadAction> send)
    {
        if (SDL_InitSubSystem(Controllers) != 0) return false;
        var pads = new Dictionary<int, Pad>();
        try
        {
            SDL_JoystickEventState(0);
            SDL_GameControllerEventState(0);
            if (Environment.GetEnvironmentVariable("SDL_GAMECONTROLLERCONFIG_FILE") == null &&
                Environment.GetEnvironmentVariable("SDL_GAMECONTROLLERCONFIG") == null)
                foreach (var line in NativeRecomp.ControllerMappings.Split('\n'))
                    if (line.Length > 32 && line[32] == ',') SDL_GameControllerAddMapping(line);
            long nextScan = 0;
            var sent = new Dictionary<PadAction, long>();
            void Dispatch(PadAction action)
            {
                var now = Environment.TickCount64;
                if (sent.TryGetValue(action, out var previous) && now - previous < 65) return;
                sent[action] = now;
                send(action);
            }
            while (!token.IsCancellationRequested)
            {
                SDL_GameControllerUpdate();
                if (Environment.TickCount64 >= nextScan)
                {
                    foreach (var (id, pad) in pads.ToArray())
                        if (SDL_GameControllerGetAttached(pad.Handle) == 0)
                        {
                            SDL_GameControllerClose(pad.Handle);
                            pads.Remove(id);
                        }
                    var count = SDL_NumJoysticks();
                    for (int i = 0; i < count; ++i)
                    {
                        var id = SDL_JoystickGetDeviceInstanceID(i);
                        if (id < 0 || pads.ContainsKey(id) || SDL_IsGameController(i) == 0) continue;
                        var handle = SDL_GameControllerOpen(i);
                        if (handle != 0) pads.Add(id, new Pad(handle));
                    }
                    nextScan = Environment.TickCount64 + 400;
                }
                foreach (var pad in pads.Values) pad.Read(Dispatch);
                token.WaitHandle.WaitOne(pads.Count > 0 ? 16 : 200);
            }
            return true;
        }
        finally
        {
            foreach (var pad in pads.Values) SDL_GameControllerClose(pad.Handle);
            SDL_QuitSubSystem(Controllers);
        }
    }
}
