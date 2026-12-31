using System;
using Data.Serialization;
using Lamb.UI;
using MessagePack;
using MMTools;
using src.UINavigator;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class SaveSyncService
    {
        private readonly FileLogger _log;
        public bool IsApplyingSnapshot { get; private set; }
        public bool PendingWorldLoad { get; private set; }
        // Raised with the exact data both machines share: when the host captured it and when the client unpacked it.
        internal Action<DataManager> Shared;
        private WeakReference<DataManager> _temporaryCult;
        public bool IsTemporaryCult => _temporaryCult != null && _temporaryCult.TryGetTarget(out var cult)
            && ReferenceEquals(cult, DataManager.Instance);

        internal void ProtectTemporaryCult(DataManager cult) => _temporaryCult = new WeakReference<DataManager>(cult);

        public SaveSyncService(FileLogger log)
        {
            _log = log;
        }

        public byte[] CaptureHostDataManagerBytes()
        {
            if (DataManager.Instance == null)
            {
                throw new InvalidOperationException("DataManager.Instance is null on Host; load a save first.");
            }

            // The game keeps MetaData (difficulty, DLC, permadeath) in a file of its own, outside of the cult's data.
            byte[] cult = MessagePackSerializer.Serialize(DataManager.Instance, MPSerialization.options);
            byte[] meta = MessagePackSerializer.Serialize(DataManager.Instance.MetaData, MPSerialization.options);
            var bytes = new byte[4 + meta.Length + cult.Length];
            BitConverter.GetBytes(meta.Length).CopyTo(bytes, 0);
            meta.CopyTo(bytes, 4);
            cult.CopyTo(bytes, 4 + meta.Length);
            Shared?.Invoke(DataManager.Instance);
            _log.Info($"Captured Host DataManager snapshot: {bytes.Length} raw bytes (Day {DataManager.Instance.CurrentDayIndex}, Followers={DataManager.Instance.Followers?.Count ?? 0}).");
            return bytes;
        }

        /// <summary>This guest is about to appear in the cult for the first time. The Lamb it finds there never left.</summary>
        internal bool JoinsAtHome { get; set; }

        public bool ApplyClientDataManagerSnapshot(byte[] rawMessagePackBytes, FollowerLocation hostLocation, string hostSceneName, Action onSceneReady)
        {
            try
            {
                IsApplyingSnapshot = true;
                PendingWorldLoad = true;
                JoinsAtHome = hostSceneName == "Base Biome 1";

                int metaLength = BitConverter.ToInt32(rawMessagePackBytes, 0);
                if (metaLength < 0 || metaLength > rawMessagePackBytes.Length - 4) throw new System.IO.InvalidDataException("Snapshot");
                DataManager deserialized = MessagePackSerializer.Deserialize<DataManager>(
                    new ReadOnlyMemory<byte>(rawMessagePackBytes, 4 + metaLength, rawMessagePackBytes.Length - 4 - metaLength), MPSerialization.options);
                if (deserialized == null)
                {
                    _log.Error("Deserialized DataManager snapshot was null.");
                    IsApplyingSnapshot = false;
                    PendingWorldLoad = false;
                    return false;
                }

                deserialized.MetaData = MessagePackSerializer.Deserialize<MetaData>(
                    new ReadOnlyMemory<byte>(rawMessagePackBytes, 4, metaLength), MPSerialization.options);
                // A new cult asks for its difficulty on arrival. That is the host's to answer.
                deserialized.DifficultyChosen = true;

                // Prevent any accidental disk save on the Client.
                Shared?.Invoke(deserialized);
                ProtectTemporaryCult(deserialized);
                deserialized.AllowSaving = false;
                deserialized.DisableSaving = true;

                string targetScene = string.IsNullOrEmpty(hostSceneName) || hostSceneName == "Main Menu"
                    ? "Base Biome 1"
                    : hostSceneName;

                _log.Info($"Applying Host snapshot (Day {deserialized.CurrentDayIndex}, Followers={deserialized.Followers?.Count ?? 0}) -> loading scene '{targetScene}' (Host location: {hostLocation}).");

                // Cleanly close any active main menu / modal UI before transition.
                try
                {
                    if (MonoSingleton<UINavigatorNew>.Instance != null)
                    {
                        MonoSingleton<UINavigatorNew>.Instance.Clear();
                        MonoSingleton<UINavigatorNew>.Instance.LockInput = false;
                        MonoSingleton<UINavigatorNew>.Instance.LockNavigation = false;
                    }
                    if (AudioManager.Instance != null)
                    {
                        AudioManager.Instance.StopCurrentMusic();
                    }
                }
                catch (Exception uiEx)
                {
                    _log.Warn($"Non-fatal UI cleanup warning before snapshot load: {uiEx.Message}");
                }

                // Apply DataManager immediately so any scene Awake/Start hooks see Host data,
                // and re-apply inside MMTransition callback to guarantee consistency.
                InjectDataManager(deserialized);

                MMTransition.Play(
                    MMTransition.TransitionType.ChangeRoomWaitToResume,
                    MMTransition.Effect.BlackFade,
                    targetScene,
                    1.0f,
                    string.Empty,
                    () =>
                    {
                        try
                        {
                            InjectDataManager(deserialized);
                            SaveAndLoad.Loaded = true;
                            SaveAndLoad.OnLoadComplete?.Invoke();
                            if (MonoSingleton<UINavigatorNew>.Instance != null)
                            {
                                MonoSingleton<UINavigatorNew>.Instance.LockInput = false;
                                MonoSingleton<UINavigatorNew>.Instance.LockNavigation = false;
                            }
                            _log.Info($"Snapshot injected inside transition for scene '{targetScene}'.");
                        }
                        catch (Exception cbEx)
                        {
                            _log.Error($"Error in snapshot transition callback: {cbEx}");
                        }
                    },
                    () =>
                    {
                        IsApplyingSnapshot = false;
                        PendingWorldLoad = false;
                        _log.Info($"Client finished loading scene '{SceneManager.GetActiveScene().name}'.");
                        onSceneReady?.Invoke();
                    });

                return true;
            }
            catch (Exception ex)
            {
                IsApplyingSnapshot = false;
                PendingWorldLoad = false;
                _log.Error($"Failed to apply Host DataManager snapshot: {ex}");
                return false;
            }
        }

        private static void InjectDataManager(DataManager dm)
        {
            dm.AllowSaving = false;
            dm.DisableSaving = true;
            DataManager.Instance = dm;
            if (DataManager.Instance.Followers != null && DataManager.Instance.Followers.Count > 1)
            {
                DataManager.Instance.Followers.Sort((a, b) => a.ID.CompareTo(b.ID));
            }
            if (DataManager.Instance.MetaData.Difficulty >= 0)
            {
                DifficultyManager.ForceDifficulty(DataManager.Instance.MetaData.Difficulty);
            }
        }
    }
}
