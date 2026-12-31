using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// GOIP_COOP_ONLY=decor with seed 383036849: does the doorway to the tarot room look the same before and after the visit?
public sealed partial class CoopTrial
{
    private static Dictionary<string, string> Look(Vector3 around, float reach)
    {
        var seen = new Dictionary<string, string>();
        foreach (Renderer part in Resources.FindObjectsOfTypeAll<Renderer>())
        {
            if (part == null || !part.gameObject.scene.IsValid() || part.GetComponentInParent<PlayerFarming>() != null || part.GetType().Name == "ParticleSystemRenderer") continue;
            Vector3 at = part.transform.position;
            if (Vector2.Distance(at, around) > reach) continue;
            var path = new List<string>();
            string off = null;
            for (Transform node = part.transform; node != null; node = node.parent)
            {
                path.Insert(0, node.name);
                if (!node.gameObject.activeSelf) off = node.name;
            }
            string sprite = part is SpriteRenderer s ? $" sprite={(s.sprite == null ? "none" : s.sprite.name)} a={s.color.a:F1}" : string.Empty;
            string key = $"{string.Join("/", path.Skip(Math.Max(0, path.Count - 4)))}@{at.x:F1},{at.y:F1}";
            seen[key] = $"{(off == null ? "on" : "off by " + off)}{(part.enabled ? "" : " disabled")}{sprite}";
        }
        return seen;
    }

    // GOIP_COOP_VANILLA=1 builds the rooms the way the game does without the mod. The two machines then differ from each other.
    private static bool WithoutLayout => Environment.GetEnvironmentVariable("GOIP_COOP_VANILLA") == "1";
    private static bool No(ref bool __result) => __result = false;

    private static void Vanilla(bool on)
    {
        var harmony = new HarmonyLib.Harmony("com.n0uur.goatoverip.trial.vanilla");
        if (!on) harmony.UnpatchSelf();
        else foreach (string name in new[] { "Active", "IsDrawing" })
            harmony.Patch(HarmonyLib.AccessTools.PropertyGetter(HarmonyLib.AccessTools.TypeByName("GoatOverIP.Plugin.Runtime.RoomLayout"), name),
                new HarmonyLib.HarmonyMethod(typeof(CoopTrial), nameof(No)));
    }

    private IEnumerator Decor(BiomeGenerator biome)
    {
        yield return Travel(biome, 1, Door.Direction.North);
        yield return Clear(biome, 1);
        yield return new WaitForSecondsRealtime(1.5f);
        Door door = Exit(Door.Direction.East);
        MP.Log.Info($"[trial] room {biome.CurrentX}:{biome.CurrentY}, east door is {door.ConnectionType}, parent {door.transform.parent?.name}");
        Vector3 doorway = door.transform.position, step = door.PlayerPosition.position;
        Local.transform.position = step + new Vector3(_host ? -2f : -3f, 0f);
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return new WaitForSecondsRealtime(2.5f);
        Dictionary<string, string> before = Look(doorway, 14f);
        ScreenCapture.CaptureScreenshot(FileName(_role, "decor-before.png"));
        yield return new WaitForSecondsRealtime(1f);
        yield return Travel(biome, 2, Door.Direction.East);
        MP.Log.Info($"[trial] inside {biome.CurrentX}:{biome.CurrentY}");
        yield return Travel(biome, 3, Door.Direction.West);
        door = Exit(Door.Direction.East);
        Local.transform.position = door.PlayerPosition.position + new Vector3(_host ? -2f : -3f, 0f);
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return new WaitForSecondsRealtime(2.5f);
        Dictionary<string, string> after = Look(door.transform.position, 14f);
        ScreenCapture.CaptureScreenshot(FileName(_role, "decor-after.png"));
        yield return new WaitForSecondsRealtime(1f);
        var lines = new List<string>();
        foreach (string key in before.Keys.Union(after.Keys).OrderBy(k => k))
        {
            before.TryGetValue(key, out string was);
            after.TryGetValue(key, out string now);
            if (was != now) lines.Add($"{key}: {was ?? "missing"} -> {now ?? "missing"}");
        }
        // What hangs and stands at the doorway itself, without the forest around it.
        bool Belongs(string key) => System.Text.RegularExpressions.Regex.IsMatch(key, "tarot|star|moon|hang|door", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        MP.Log.Info($"[trial] doorway: {before.Count} parts before, {after.Count} after, {lines.Count} differ, {lines.Count(Belongs)} at the door\n" + string.Join("\n", lines.Where(Belongs).Take(90)));
        MP.Log.Info($"[trial] visible at the door before: {string.Join(" | ", before.Where(p => Belongs(p.Key) && p.Value.StartsWith("on")).Select(p => p.Key).Take(40))}");
        MP.Log.Info($"[trial] visible at the door after: {string.Join(" | ", after.Where(p => Belongs(p.Key) && p.Value.StartsWith("on")).Select(p => p.Key).Take(40))}");
        // The stars above the doorway and the marks on the ground in front of every door.
        string[] unseen = before.Where(p => (p.Key.Contains("Hanging Symbols") || p.Key.Contains("RoomLockGoop")) && p.Value.StartsWith("on disabled")).Select(p => p.Key).ToArray();
        int stars = before.Count(p => p.Key.Contains("Hanging Symbols") && p.Value.StartsWith("on sprite=TarotHanging"));
        MP.Log.Info($"[trial] on the first visit: {stars} stars, {unseen.Length} parts of doors unseen");
        Vanilla(false);
        if (stars == 0 || unseen.Length > 0) throw new Exception($"On the first visit there are {stars} stars, and {unseen.Length} parts of doors cannot be seen: {string.Join(" | ", unseen.Take(5))}");
        Mark("pass");
    }
}
