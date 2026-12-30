using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.AddressableAssets.ResourceLocators;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace GoatOverIP.Plugin.Runtime
{
    // Finds the prefab behind a name the host sent. Usually the matching enemy or room on this machine has already
    // loaded it; anything else comes from the game's own Addressables catalog.
    internal static class EncounterPrefabs
    {
        private const float ScanInterval = 2f;

        private static readonly Dictionary<string, GameObject> Loaded = new Dictionary<string, GameObject>();
        private static readonly Dictionary<string, AsyncOperationHandle<GameObject>> Requested = new Dictionary<string, AsyncOperationHandle<GameObject>>();
        private static Dictionary<string, string> _addresses;
        private static float _nextScan;

        // The name an instance's prefab has, whatever the instance was renamed to.
        public static string NameOf(GameObject instance)
        {
            if (ObjectPool.instance.spawnedObjects.TryGetValue(instance, out GameObject prefab) && prefab != null) return prefab.name;
            return EncounterValues.PlainName(instance.name);
        }

        public static GameObject Find(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (Loaded.TryGetValue(name, out GameObject prefab) && prefab != null) return prefab;
            foreach (GameObject pooled in ObjectPool.instance.pooledObjects.Keys)
                if (pooled != null && pooled.name == name) return Loaded[name] = pooled;
            if (Time.unscaledTime >= _nextScan)
            {
                _nextScan = Time.unscaledTime + ScanInterval;
                Scan();
                if (Loaded.TryGetValue(name, out prefab) && prefab != null) return prefab;
            }
            return Load(name);
        }

        // Prefabs are loaded objects that belong to no scene.
        private static void Scan()
        {
            Loaded.Clear();
            foreach (GameObject candidate in Resources.FindObjectsOfTypeAll<GameObject>())
                if (candidate.transform.parent == null && !candidate.scene.IsValid() && candidate.hideFlags == HideFlags.None)
                    Loaded[candidate.name] = candidate;
        }

        private static GameObject Load(string name)
        {
            if (!Requested.TryGetValue(name, out AsyncOperationHandle<GameObject> handle) || !handle.IsValid())
            {
                if (!Addresses.TryGetValue(name, out string address)) return null;
                handle = Addressables.LoadAssetAsync<GameObject>(address);
                Requested[name] = handle;
            }
            GameObject prefab = handle.WaitForCompletion();
            if (prefab != null) Loaded[name] = prefab;
            return prefab;
        }

        private static Dictionary<string, string> Addresses
        {
            get
            {
                if (_addresses != null) return _addresses;
                _addresses = new Dictionary<string, string>();
                foreach (IResourceLocator locator in Addressables.ResourceLocators)
                {
                    foreach (object key in locator.Keys)
                    {
                        if (!(key is string address) || !address.EndsWith(".prefab", StringComparison.Ordinal)) continue;
                        string name = Path.GetFileNameWithoutExtension(address);
                        // A few names exist twice; the living version is not the one in the archive folder.
                        if (!_addresses.ContainsKey(name) || !address.Contains("/_Archive/")) _addresses[name] = address;
                    }
                }
                return _addresses;
            }
        }

        // The room that needed them is gone.
        public static void Release()
        {
            foreach (AsyncOperationHandle<GameObject> handle in Requested.Values)
                if (handle.IsValid()) Addressables.Release(handle);
            Requested.Clear();
            Loaded.Clear();
        }
    }
}
