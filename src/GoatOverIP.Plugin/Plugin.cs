using BepInEx;
using GoatOverIP.Plugin.Config;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.n0uur.goatoverip";
        public const string PluginName = "Goat over IP";
        public const string PluginVersion = "0.3.0";
        public const string DisplayVersion = "0.3.0-alpha";

        public static Plugin Instance { get; private set; }
        public static LaunchOptions Options { get; private set; }
        public static FileLogger Log { get; private set; }
        public static MultiplayerRuntime Runtime { get; private set; }

        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Options = LaunchOptions.Load(Config);
            Log = new FileLogger(Logger, Options.LogDirectory, Options.AutoRole.ToString());

            Log.Info($"Initializing {PluginName} v{DisplayVersion} (AutoRole={Options.AutoRole}, AutoStart={Options.AutoStart}, SaveSlot={Options.AutoLoadSaveSlot}, QuickStart={Options.QuickStartBase}, NoSteam={Options.DisableSteam})");

            Application.runInBackground = true;
            // Windows only has the final window a moment later; MultiplayerRuntime places it there.
            if (Application.platform == RuntimePlatform.OSXPlayer) Options.ApplyWindowPlacementIfRequested();

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(Plugin).Assembly);
            Log.Info("Harmony patches applied.");

            GameObject runtimeObj = new GameObject("GoatOverIPRuntime");
            DontDestroyOnLoad(runtimeObj);
            runtimeObj.hideFlags = HideFlags.HideAndDontSave;
            Runtime = runtimeObj.AddComponent<MultiplayerRuntime>();
            Runtime.Initialize(Options, Log);
            MacFrameWatch.Start(Log);

            Application.quitting += OnApplicationQuitting;
        }

        private void OnApplicationQuitting()
        {
            Application.quitting -= OnApplicationQuitting;
            Log?.Info("Application quitting; shutting down multiplayer runtime.");
            MacFrameWatch.Stop();
            Runtime?.Shutdown();
            _harmony?.UnpatchSelf();
            Log?.Dispose();
        }
    }
}
