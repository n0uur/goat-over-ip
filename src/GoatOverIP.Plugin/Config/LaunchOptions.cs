using System;
using System.IO;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using UnityEngine;

namespace GoatOverIP.Plugin.Config
{
    public sealed class LaunchOptions
    {
        public SessionRole AutoRole { get; private set; } = SessionRole.None;
        public string AutoIp { get; private set; } = "127.0.0.1";
        public int AutoPort { get; private set; } = ProtocolConstants.DefaultPort;
        public bool AutoStart { get; private set; }
        public int AutoLoadSaveSlot { get; private set; } = -1;
        public bool DisableSteam { get; private set; }
        public bool Muted { get; private set; }
        public bool QuickStartBase { get; private set; }
        public bool TestCrusadeAutoEnter { get; private set; }
        public string PlayerName { get; private set; } = string.Empty;
        public string LogDirectory { get; private set; } = string.Empty;
        public bool HasWindowRect { get; private set; }
        /// <summary>Part of the name of the display the window belongs on. Empty for the one it opened on.</summary>
        public string WinDisplay { get; private set; } = string.Empty;
        public int WinX { get; private set; }
        public int WinY { get; private set; }
        public int WinW { get; private set; }
        public int WinH { get; private set; }

        public ConfigEntry<bool> FocusGatedInput { get; private set; }
        public ConfigEntry<bool> AllowGamepadUnfocused { get; private set; }
        public ConfigEntry<string> LastJoinIp { get; private set; }
        public ConfigEntry<int> DefaultPort { get; private set; }
        public ConfigEntry<KeyCode> ToggleUiKey { get; private set; }
        public ConfigEntry<bool> ShowOverlayOnStart { get; private set; }

        public static LaunchOptions Load(ConfigFile config)
        {
            LaunchOptions opts = new LaunchOptions();

            opts.FocusGatedInput = config.Bind("DualInstance", "FocusGatedInput", true,
                "When true, keyboard/mouse input is only accepted while this game window is focused (ideal for dual-instance on 1 PC).");
            opts.AllowGamepadUnfocused = config.Bind("DualInstance", "AllowGamepadUnfocused", false,
                "When true, gamepad input still works while this window is unfocused.");
            opts.LastJoinIp = config.Bind("Network", "LastJoinIp", "127.0.0.1",
                "Last IP address used when joining a session.");
            opts.DefaultPort = config.Bind("Network", "DefaultPort", ProtocolConstants.DefaultPort,
                "Default UDP port for hosting/joining.");
            opts.ToggleUiKey = config.Bind("UI", "ToggleOverlayKey", KeyCode.F8,
                "Hotkey to show/hide the Goat over IP overlay.");
            opts.ShowOverlayOnStart = config.Bind("UI", "ShowOverlayOnStart", true,
                "Show the Goat over IP panel by itself when the game's menus cannot be used.");

            opts.AutoPort = opts.DefaultPort.Value;
            opts.AutoIp = opts.LastJoinIp.Value;

            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.IsNullOrEmpty(arg)) continue;

                if (arg.Equals("--mp-auto", StringComparison.OrdinalIgnoreCase))
                {
                    opts.AutoStart = true;
                }
                else if (arg.Equals("--mp-no-steam", StringComparison.OrdinalIgnoreCase))
                {
                    opts.DisableSteam = true;
                }
                else if (arg.Equals("--mp-muted", StringComparison.OrdinalIgnoreCase))
                {
                    opts.Muted = true;
                }
                else if (arg.Equals("--mp-quickstart", StringComparison.OrdinalIgnoreCase))
                {
                    opts.QuickStartBase = true;
                }
                else if (arg.Equals("--mp-test-crusade", StringComparison.OrdinalIgnoreCase))
                {
                    opts.TestCrusadeAutoEnter = true;
                }
                else if (TryParseValue(arg, "--mp-role=", out string roleStr))
                {
                    if (roleStr.Equals("host", StringComparison.OrdinalIgnoreCase))
                    {
                        opts.AutoRole = SessionRole.Host;
                    }
                    else if (roleStr.Equals("client", StringComparison.OrdinalIgnoreCase))
                    {
                        opts.AutoRole = SessionRole.Client;
                    }
                }
                else if (TryParseValue(arg, "--mp-ip=", out string ipStr))
                {
                    opts.AutoIp = ipStr.Trim();
                }
                else if (TryParseValue(arg, "--mp-port=", out string portStr) && int.TryParse(portStr, out int p) && p > 0 && p <= 65535)
                {
                    opts.AutoPort = p;
                }
                else if (TryParseValue(arg, "--mp-save-slot=", out string slotStr) && int.TryParse(slotStr, out int slot))
                {
                    opts.AutoLoadSaveSlot = slot;
                }
                else if (TryParseValue(arg, "--mp-name=", out string nameStr))
                {
                    opts.PlayerName = nameStr.Trim();
                }
                else if (TryParseValue(arg, "--mp-logdir=", out string logDir))
                {
                    opts.LogDirectory = logDir.Trim().Trim('"');
                }
                else if (TryParseValue(arg, "--mp-display=", out string displayName))
                {
                    opts.WinDisplay = displayName.Trim().Trim('"');
                }
                else if (TryParseValue(arg, "--mp-win=", out string rectStr))
                {
                    string[] parts = rectStr.Split(',');
                    if (parts.Length == 4
                        && int.TryParse(parts[0], out int x)
                        && int.TryParse(parts[1], out int y)
                        && int.TryParse(parts[2], out int w)
                        && int.TryParse(parts[3], out int h))
                    {
                        opts.HasWindowRect = true;
                        opts.WinX = x;
                        opts.WinY = y;
                        opts.WinW = w;
                        opts.WinH = h;
                    }
                }
            }

            if (string.IsNullOrEmpty(opts.LogDirectory))
            {
                opts.LogDirectory = Path.Combine(BepInEx.Paths.BepInExRootPath, "GoatOverIPLogs");
            }

            return opts;
        }

        private static bool TryParseValue(string arg, string prefix, out string value)
        {
            if (arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                value = arg.Substring(prefix.Length);
                return true;
            }
            value = null;
            return false;
        }

        public void ApplyWindowPlacementIfRequested()
        {
            if (!HasWindowRect)
            {
                return;
            }

            try
            {
                if (Application.platform == RuntimePlatform.OSXPlayer)
                {
                    PlaceOnMac();
                    return;
                }
                Screen.SetResolution(WinW, WinH, FullScreenMode.Windowed);
                IntPtr hwnd = GetActiveWindow();
                if (hwnd == IntPtr.Zero)
                {
                    hwnd = FindWindow(null, Application.productName);
                }
                if (hwnd != IntPtr.Zero)
                {
                    SetWindowPos(hwnd, IntPtr.Zero, WinX, WinY, WinW, WinH, 0x0040);
                }
            }
            catch
            {
                // Window placement is purely a convenience for local dual-instance testing.
            }
        }

        private DisplayInfo TargetDisplay()
        {
            if (WinDisplay.Length > 0)
            {
                var displays = new System.Collections.Generic.List<DisplayInfo>();
                Screen.GetDisplayLayout(displays);
                foreach (DisplayInfo one in displays)
                    if (one.name != null && one.name.IndexOf(WinDisplay, StringComparison.OrdinalIgnoreCase) >= 0) return one;
            }
            return Screen.mainWindowDisplayInfo;
        }

        private const int RetinaWidth = 2600;
        private int _asked;

        // Sizes are asked for in points, but sizes are reported and positions are given in pixels, twice as many on a Retina display.
        // The window itself learns of that only some time after it has moved there, so the display is asked.
        private static int ScaleOf(DisplayInfo display) => display.width >= RetinaWidth ? 2 : 1;

        /// <summary>On a Mac the size may change again while the game starts. True once it is what was asked for.</summary>
        public bool HasWindowSize()
        {
            if (Application.platform != RuntimePlatform.OSXPlayer) return true;
            int scale = ScaleOf(TargetDisplay());
            return Screen.width == WinW * scale && Screen.height == WinH * scale && Screen.fullScreenMode == FullScreenMode.Windowed;
        }

        private void PlaceOnMac()
        {
            DisplayInfo display = TargetDisplay();
            int scale = ScaleOf(display);
            if (!HasWindowSize())
            {
                // Whether the size is taken as points or as pixels depends on what the window knows by then. One of the two is right.
                int ask = _asked++ % 2 == 0 ? 1 : scale;
                Screen.SetResolution(WinW * ask, WinH * ask, FullScreenMode.Windowed);
            }
            // A window that would hang over the right edge moves left just enough to stay visible.
            int x = Mathf.Clamp(WinX * scale, 0, Mathf.Max(0, display.width - WinW * scale));
            Screen.MoveMainWindowTo(display, new Vector2Int(x, WinY * scale));
            Plugin.Log?.Info($"Window placed at {x},{WinY * scale} on {display.name}, {display.width}x{display.height}; it was {Screen.width}x{Screen.height}.");
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        [DllImport("user32.dll", CharSet = CharSet.Auto)]
        private static extern IntPtr FindWindow(string lpClassName, string lpWindowName);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    }
}
