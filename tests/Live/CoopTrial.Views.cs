using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using MMBiomeGeneration;
using MMTools;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

internal sealed class TrapStandIn : MonoBehaviour
{
    internal int Heard;
    private void Awake()
    {
        DontDestroyOnLoad(gameObject);
        RoomLockController.OnRoomCleared += Off;
        Interaction_Chest.OnChestRevealed = (Interaction_Chest.ChestEvent)Delegate.Combine(Interaction_Chest.OnChestRevealed, new Interaction_Chest.ChestEvent(Leave));
    }
    private void OnDestroy()
    {
        RoomLockController.OnRoomCleared -= Off;
        Interaction_Chest.OnChestRevealed = (Interaction_Chest.ChestEvent)Delegate.Remove(Interaction_Chest.OnChestRevealed, new Interaction_Chest.ChestEvent(Leave));
    }
    private void Off() => Heard++;
    // The head that drops on players waits for this instead.
    internal int Left;
    private void Leave() => Left++;
}

// What one player does and the other should see. GOIP_COOP_ONLY=views at home and at the shore, GOIP_COOP_ONLY=arms in a dungeon.
public sealed partial class CoopTrial
{
    // Names of the game's members are looked up when a class is first used. A wrong one otherwise shows only when somebody casts a curse.
    private static void LoadEveryClass()
    {
        var broken = new List<string>();
        foreach (Type type in typeof(MP).Assembly.GetTypes())
        {
            if (type.ContainsGenericParameters) continue;
            try { RuntimeHelpers.RunClassConstructor(type.TypeHandle); }
            catch (Exception e) { broken.Add($"{type.Name}: {(e.InnerException ?? e).Message}"); }
        }
        if (broken.Count > 0) throw new Exception("Broken classes: " + string.Join("; ", broken));
    }

    private static object ViewsField(string name) => AccessTools.Property(typeof(PartnerViews), name).GetValue(MP.Runtime.Views);

    private IEnumerator Both(string key, string text = "")
    {
        Mark(key, text);
        yield return new WaitUntil(() => Partner(key));
    }

    private void Shot(string name) => ScreenCapture.CaptureScreenshot(FileName(_role, name + ".png"));

    private static bool _press, _hold, _cancel;
    private static bool PressScript(PlayerFarming __0, ref bool __result) => Script(__0, ref _press, ref __result);
    private static bool CancelScript(PlayerFarming __0, ref bool __result) => Script(__0, ref _cancel, ref __result);
    private static bool HoldScript(PlayerFarming __0, ref bool __result)
    {
        __result = _hold && __0 == Local;
        return false;
    }
    private static bool Script(PlayerFarming who, ref bool flag, ref bool result)
    {
        result = flag && who == Local;
        if (result) flag = false;
        return false;
    }

    private IEnumerator WatchViews()
    {
        yield return Within(20f, () => MP.Runtime.Arrival.Over && !LetterBox.IsPlaying, "The Goat never arrived");
        yield return Both("viewsBegin");

        // Two followers fight.
        var where = new Vector3(10f, -14f, 0f);
        if (_host) HUD_Manager.Instance.SetFightingTarget(new HUD_Manager.FightingTarget(where));
        yield return Within(4f, () => ViewsField("Fight") is Vector3 at && Vector3.Distance(at, where) < 0.1f, "The fight is not known here");
        yield return new WaitForSecondsRealtime(1.5f);
        var widget = Field<UnityEngine.UI.Image>(HUD_Manager.Instance, "_fightingWidget");
        MP.Log.Info($"[trial] fight pointer shown={widget.gameObject.activeInHierarchy}");
        Shot("fight");
        if (!widget.gameObject.activeInHierarchy) throw new Exception("No pointer to the fight");
        yield return Both("fightSeen");
        // The Goat goes there, and then only the Lamb still needs to be told where it is.
        Vector3 stood = Local.transform.position;
        if (!_host)
        {
            Local.transform.position = where + new Vector3(1.5f, 0f);
            CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        }
        yield return new WaitForSecondsRealtime(2f);
        MP.Log.Info($"[trial] fight pointer with the Goat next to it: {widget.gameObject.activeInHierarchy}");
        Shot("fight-near");
        if (widget.gameObject.activeInHierarchy != _host) throw new Exception(_host ? "No pointer to the fight once the Goat is there" : "Still points to a fight next to this player");
        yield return Both("fightNear");
        if (!_host)
        {
            Local.transform.position = stood;
            CameraFollowTarget.Instance.SnapTo(stood);
        }
        yield return new WaitForSecondsRealtime(1f);
        if (_host) HUD_Manager.Instance.ClearFightingTarget();
        yield return Within(4f, () => ViewsField("Fight") == null, "The fight never ends here");
        yield return Both("fightOver");

        // Lightning is about to strike somewhere else.
        if (_host) HUD_Manager.Instance.SetLightningTarget(new SeasonsManager.LightningTarget(where));
        yield return Within(4f, () => ViewsField("Lightning") is Vector3 at && Vector3.Distance(at, where) < 0.1f, "The lightning is not known here");
        yield return new WaitForSecondsRealtime(1.5f);
        var bolt = Field<UnityEngine.UI.Image>(HUD_Manager.Instance, "_lightningWidget");
        MP.Log.Info($"[trial] lightning pointer shown={bolt.gameObject.activeInHierarchy}");
        Shot("lightning");
        if (!bolt.gameObject.activeInHierarchy) throw new Exception("No pointer to the lightning");
        yield return Both("lightningSeen");
        if (_host) HUD_Manager.Instance.ClearLightningTarget();
        yield return Within(4f, () => ViewsField("Lightning") == null, "The lightning never ends here");
        yield return Both("lightningOver");

        // A blueprint found by one opens for both, and each closes their own.
        for (int turn = 0; turn < 2; turn++)
        {
            if (_host == (turn == 0))
            {
                GameObject dropped = InventoryItem.Spawn(InventoryItem.ITEM_TYPE.FOUND_ITEM_DECORATION, 1, Local.transform.position).gameObject;
                yield return new WaitForSecondsRealtime(1f);
                FoundItemPickUp find = dropped.GetComponent<FoundItemPickUp>();
                find.DecorationType = StructureBrain.TYPES.DECORATION_TORCH;
                find.OnInteract(Local.state);
            }
            yield return Within(12f, () => UIMenuBase.ActiveMenus.Any(m => m is UINewItemOverlayController), $"The find of turn {turn} is not shown here");
            yield return new WaitForSecondsRealtime(1.5f);
            Shot("found" + turn);
            int building = (int)((UINewItemOverlayController)UIMenuBase.ActiveMenus.First(m => m is UINewItemOverlayController)).pickedBuilding;
            yield return Both("found" + turn, building.ToString());
            if (ReadPartner("found" + turn) != building.ToString()) throw new Exception("Each sees another blueprint");
            foreach (UINewItemOverlayController overlay in FindObjectsOfType<UINewItemOverlayController>())
            {
                overlay.StopAllCoroutines();
                overlay.Hide(immediate: true);
            }
            Time.timeScale = 1f;
            GameManager.GetInstance().CameraSetOffset(Vector3.zero);
            Local.SpineUseDeltaTime(true);
            PlayerFarming.SetStateForAllPlayers();
            HUD_Manager.Instance.Show(0);
            foreach (FoundItemPickUp left in FindObjectsOfType<FoundItemPickUp>()) Destroy(left.gameObject);
            yield return new WaitForSecondsRealtime(1f);
            yield return Both("foundDone" + turn);
        }

        // The mystic seller's red light.
        Interaction_MysticShop shop = FindObjectsOfType<Interaction_MysticShop>(true).FirstOrDefault();
        MP.Log.Info($"[trial] mystic seller here: {shop != null}, active {shop != null && shop.isActiveAndEnabled}");
        if (shop != null)
        {
            MP.Runtime.Views.GetType().GetMethod("Watch", BindingFlags.NonPublic | BindingFlags.Instance).Invoke(MP.Runtime.Views, new object[] { shop });
            yield return Both("shop");
            if (!_host) shop.LightingOverrideAngry.SetActive(true);
            yield return Within(4f, () => shop.LightingOverrideAngry.activeSelf, "It does not turn red here");
            yield return Both("red");
            if (!_host) shop.LightingOverrideAngry.SetActive(false);
            yield return Within(4f, () => !shop.LightingOverrideAngry.activeSelf, "It stays red here");
            yield return Both("notRed");
        }
        yield return BreakAtTheDoors();
        yield return GoFishing();
    }

    // The partner's body breaks nothing here, but what the partner breaks breaks here too.
    private IEnumerator BreakAtTheDoors()
    {
        EnterBuilding way = FindObjectsOfType<EnterBuilding>(true).First(d => d.Destination == FollowerLocation.DoorRoom);
        AccessTools.Method(way.GetType(), "OnTriggerEnter2D").Invoke(way, new object[] { Local.circleCollider2D });
        yield return Within(20f, () => PlayerFarming.Location == FollowerLocation.DoorRoom && !MMTransition.IsPlaying && Remote != null && Remote.gameObject.activeInHierarchy, "Not both at the doors");
        yield return new WaitForSecondsRealtime(2f);
        List<Health> Plants() => FindObjectsOfType<LongGrass>().Select(g => g.GetComponent<Health>()).Where(h => h != null && h.enabled && h.HP > 0f && h.team == Health.Team.Neutral)
            .OrderBy(h => h.transform.position.x).ThenBy(h => h.transform.position.y).ToList();
        List<Health> plants = Plants();
        yield return Both("plants", plants.Count.ToString());
        MP.Log.Info($"[trial] plants at the doors: {plants.Count}, there {ReadPartner("plants")}");
        if (plants.Count < 2) throw new Exception("Nothing to break at the doors");
        plants[0].DealDamage(100f, Remote.gameObject, plants[0].transform.position);
        yield return new WaitForSecondsRealtime(0.5f);
        if (plants[0] == null || plants[0].HP <= 0f) throw new Exception("The partner's picture breaks things");
        yield return Both("unbroken");
        Vector3 where = plants[1].transform.position;
        yield return Both("plant", $"{where.x:F1},{where.y:F1}");
        if (ReadPartner("plant") != Read(FileName(_role, "plant"))) throw new Exception("Different plants");
        if (_host) plants[1].DealDamage(100f, Local.gameObject, where);
        yield return Within(4f, () => plants[1] == null || plants[1].HP <= 0f || !plants[1].isActiveAndEnabled, "What the host broke still stands here");
        yield return Both("broken");
    }

    private bool _onHook;
    private IEnumerator KeepOnHook(Interaction_Fishing spot)
    {
        while (_onHook && spot != null)
        {
            if (spot.States[0] == StateMachine.State.Attacking) spot.ReeledAmount[0] = 0.5f;
            yield return null;
        }
    }

    private IEnumerator GoFishing()
    {
        var input = new Harmony("com.n0uur.goatoverip.trial.fishing");
        Type gameplay = InputManager.Gameplay.GetType();
        void Patch(string method, string script) => input.Patch(AccessTools.Method(gameplay, method), new HarmonyMethod(typeof(CoopTrial), script));
        Patch("GetInteractButtonDown", nameof(PressScript));
        Patch("GetInteractButtonHeld", nameof(HoldScript));
        Patch("GetCancelFishingButtonDown", nameof(CancelScript));
        MMTransition.Play(MMTransition.TransitionType.ChangeRoomWaitToResume, MMTransition.Effect.BlackFade, "Hub-Shore", 1f, string.Empty, null);
        yield return Within(60f, () => Interaction_Fishing.Instance != null && !MMTransition.IsPlaying && Local != null && Remote != null && Remote.gameObject.activeInHierarchy, "Not both at the shore");
        yield return Within(30f, () => !LetterBox.IsPlaying && !MP.Runtime.NativeSequencePlaying && Local.state.CURRENT_STATE == StateMachine.State.Idle, "The shore keeps talking");
        yield return new WaitForSecondsRealtime(2f);
        Interaction_Fishing spot = Interaction_Fishing.Instance;
        var fish = Field<List<Fishable>>(spot, "fishables");
        Local.transform.position = spot.transform.position + new Vector3(_host ? -1f : 2.5f, 1f);
        // On a first visit the fishermen introduce themselves to whoever comes near.
        float calm = 0f, patience = Time.realtimeSinceStartup + 45f;
        while (calm < 3f)
        {
            if (Time.realtimeSinceStartup > patience) throw new Exception($"The shore never gets quiet: {Local.state.CURRENT_STATE}");
            calm = !LetterBox.IsPlaying && !MP.Runtime.NativeSequencePlaying && !Local.GoToAndStopping && Local.state.CURRENT_STATE == StateMachine.State.Idle ? calm + Time.unscaledDeltaTime : 0f;
            yield return null;
        }
        yield return Both("shore");
        MP.Log.Info($"[trial] fish here: {fish.Count}");
        // One right after the other: the second one must not find it taken.
        if (!_host) yield return new WaitForSecondsRealtime(2f);
        AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { spot });
        yield return Within(12f, () => spot.States[0] == StateMachine.State.Aiming, "This player cannot begin to fish");
        yield return new WaitForSecondsRealtime(1f);
        Shot("rod");
        _press = _hold = true;
        yield return Within(12f, () => spot.States[0] == StateMachine.State.Reeling || spot.States[0] == StateMachine.State.Attacking, $"The line is never cast: {spot.States[0]}");
        _hold = false;
        // Nobody plays the reeling here, and a fish that is not reeled in gets away.
        _onHook = true;
        MP.Runtime.StartCoroutine(KeepOnHook(spot));
        yield return Both("cast");
        yield return Within(4f, () => (bool)ViewsField("PartnerLineShown"), "The partner's line is not shown");
        yield return new WaitForSecondsRealtime(0.5f);
        Shot("line");
        MP.Log.Info($"[trial] partner plays {Playing(Remote)}, line shown");
        if (Playing(Remote) == null || !Playing(Remote).StartsWith("Fishing/")) throw new Exception($"The partner plays {Playing(Remote)} instead of fishing");
        yield return Both("lineSeen");
        if (_host)
        {
            int before = DataManager.Instance.FishCaughtTotal;
            Fishable caught = fish.First(f => f != null);
            if (spot.States[0] != StateMachine.State.Attacking) AccessTools.Method(typeof(Fishable), "TargetedHook").Invoke(caught, new object[] { 0 });
            if (spot.States[0] != StateMachine.State.Attacking) AccessTools.Method(typeof(Fishable), "Hooked").Invoke(caught, null);
            _onHook = false;
            yield return null;
            spot.ReeledAmount[0] = 1.01f;
            yield return Within(20f, () => DataManager.Instance.FishCaughtTotal > before, "The fish is never landed");
        }
        else
        {
            _onHook = false;
            _cancel = true;
        }
        yield return Within(12f, () => spot.States[0] == StateMachine.State.Idle && Local.state.CURRENT_STATE == StateMachine.State.Idle && !LetterBox.IsPlaying,
            $"No control after fishing: {Local.state.CURRENT_STATE}");
        yield return Both("fished");
        yield return Within(4f, () => !(bool)ViewsField("PartnerLineShown"), "The partner's line stays");
        if (PlayerFarming.players.Count != 2 || PlayerFarming.playersCount != 2) throw new Exception("The game lost a player");
        input.UnpatchSelf();
        yield return Both("viewsEnd");
    }

    private readonly List<string> _played = new List<string>();
    private bool _notePlayed;
    private string _playedLast;
    private float _playedAt;

    // Every animation the partner's body begins, also the same one again.
    private void NotePlayed()
    {
        if (!_notePlayed || Remote == null || Remote.Spine == null) return;
        var track = Remote.Spine.AnimationState?.GetCurrent(0);
        string name = track?.Animation?.Name;
        if (name == null) return;
        if (name != _playedLast || track.TrackTime < _playedAt && !track.Loop) _played.Add(name);
        _playedLast = name;
        _playedAt = track.TrackTime;
    }

    private IEnumerator Arms(BiomeGenerator biome)
    {
        // A room with spikes, as far as the rooms are built already. Otherwise the first fight will do.
        bool Spiked(BiomeRoom room) => room.GameObject != null && room.GameObject.GetComponentsInChildren<TrapSpikes>(true).Length > 0;
        MP.Log.Info($"[trial] rooms with spikes: {string.Join(" ", biome.Rooms.Where(Spiked).Select(r => $"{r.x}:{r.y}"))} of {biome.Rooms.Count(r => r.GameObject != null)} built");
        MP.Log.Info($"[trial] traps: {string.Join("; ", biome.Rooms.Where(r => r.GameObject != null).Select(r => $"{r.x}:{r.y} {string.Join(",", r.GameObject.GetComponentsInChildren<MonoBehaviour>(true).Where(b => b != null && (b.GetType().Name.StartsWith("Trap") || b.GetType().Name.StartsWith("Hazard"))).Select(b => b.GetType().Name).Distinct())}"))}");
        if (biome.Rooms.Any(Spiked)) yield return WalkTo(biome, Spiked);
        else if (RoomLook().IndexOf("chest", StringComparison.Ordinal) < 0) yield return WalkTo(biome, room => !room.Completed && room != biome.CurrentRoom);
        yield return new WaitForSecondsRealtime(2f);
        foreach (bool hostActs in new[] { true, false })
        {
            string turn = hostActs ? "host" : "guest";
            bool acts = _host == hostActs;
            if (acts)
            {
                Local.playerWeapon.SetWeapon(EquipmentType.Blunderbuss, 1);
                Local.playerSpells.SetSpell(EquipmentType.MegaSlash, 1);
            }
            yield return Within(8f, () => (acts ? Local : Remote).currentWeapon == EquipmentType.Blunderbuss && (acts ? Local : Remote).currentCurse == EquipmentType.MegaSlash, "The gun is not known here");
            yield return new WaitForSecondsRealtime(1.5f);
            _played.Clear();
            _notePlayed = !acts;
            yield return Both("armed" + turn);
            int shots = 0, empty = 0;
            var shoot = AccessTools.Method(typeof(PlayerWeapon), "DoBlunderbussAttack");
            if (acts)
            {
                for (; shots < 8; shots++)
                {
                    Local.state.facingAngle = 0f;
                    Local.state.CURRENT_STATE = StateMachine.State.Attacking;
                    // The last three find it empty.
                    if (shots >= 5) Local.playerWeapon.blunderAmmo.blunderAmmo = 0f;
                    if (!(bool)shoot.Invoke(Local.playerWeapon, new object[] { 1f, Vector3.one, Health.AttackTypes.Melee, false })) empty++;
                    if (shots == 0) yield return new WaitForSecondsRealtime(0.08f);
                    if (shots == 0) Mark("shot" + turn);
                    yield return new WaitForSecondsRealtime(0.35f);
                }
                Local.state.CURRENT_STATE = StateMachine.State.Idle;
            }
            else
            {
                yield return new WaitUntil(() => Partner("shot" + turn));
                Shot("gun-" + turn);
            }
            if (acts && empty != 3) throw new Exception($"{empty} empty shots instead of 3");
            yield return Both("shots" + turn, empty.ToString());
            yield return new WaitForSecondsRealtime(0.6f);
            if (!acts)
            {
                int clicks = _played.Count(a => a == "weapons/blunderbuss/no-ammo"), shown = (int)AccessTools.Property(typeof(CombatSyncService), "ShotsShown").GetValue(MP.Runtime.CombatSync);
                MP.Log.Info($"[trial] {turn} shot, here {shown}, empty there {ReadPartner("shots" + turn)}, here {clicks}: {string.Join(" ", _played)}");
                if (shown != 8) throw new Exception($"{shown} of 8 shots are shown");
                if (ReadPartner("shots" + turn) != clicks.ToString()) throw new Exception($"The empty gun clicked {ReadPartner("shots" + turn)} times, here {clicks}");
            }
            yield return Both("gunDone" + turn);

            _played.Clear();
            for (int cast = 0; cast < 4; cast++)
            {
                if (acts)
                {
                    Local.playerSpells.faithAmmo.Ammo = Local.playerSpells.faithAmmo.Total;
                    // As when the button is let go: first aiming, then the cast.
                    Local.state.CURRENT_STATE = StateMachine.State.Aiming;
                    Local.ShowProjectileChargeBars();
                    Local.SetAimingRecticuleScaleAndRotation(0, new Vector3(1.4f, 1f, 1f), new Vector3(0f, 0f, 30f));
                    yield return new WaitForSecondsRealtime(0.5f);
                    if (cast == 0) Mark("aimed" + turn);
                    if (cast == 0) yield return new WaitUntil(() => Partner("aimSeen" + turn));
                    Local.HideProjectileChargeBars();
                    // Without a target the game asks which controller was used last, and the trial has switched them all off.
                    AccessTools.Field(typeof(PlayerSpells), "AimTarget").SetValue(Local.playerSpells, Remote.health);
                    AccessTools.Method(typeof(PlayerSpells), "CastCurrentSpell").Invoke(Local.playerSpells, new object[] { false, true, true });
                    yield return new WaitForSecondsRealtime(2.6f);
                    if (Local.state.CURRENT_STATE != StateMachine.State.Idle) throw new Exception($"Stuck after a curse: {Local.state.CURRENT_STATE}");
                }
                else if (cast == 0)
                {
                    yield return new WaitUntil(() => Partner("aimed" + turn));
                    yield return Within(3f, () => Remote.CurseChargeBars[0].gameObject.activeSelf, "The partner's aim is not shown");
                    Shot("aim-" + turn);
                    Mark("aimSeen" + turn);
                }
            }
            yield return Both("cast" + turn);
            _notePlayed = false;
            if (!acts)
            {
                int slashes = _played.Count(a => a == "Curses/attack-slash-curse");
                MP.Log.Info($"[trial] {turn} cast 4 times, here {slashes}, arrow left {Remote.CurseChargeBars[0].gameObject.activeSelf}: {string.Join(" ", _played)}");
                if (slashes != 4) throw new Exception($"{slashes} of 4 slashes are shown");
            }
            yield return Both("curseDone" + turn);
        }
        yield return LateToACleared(biome);
    }

    private static string RoomLook() => string.Join(";", FindObjectsOfType<MonoBehaviour>()
        .Where(b => b.GetType().Name.StartsWith("Trap") || b is Interaction_Chest)
        .Select(b => b is Interaction_Chest chest
            ? $"chest {chest.transform.position:F1} {chest.MyState} {chest.Spine?.AnimationState?.GetCurrent(0)?.Animation?.Name} skin {chest.Spine?.Skeleton?.Skin?.Name} shown {chest.Spine != null && chest.Spine.gameObject.activeInHierarchy}"
            : $"{b.GetType().Name} {b.transform.position:F1} {b.enabled}").OrderBy(x => x));

    private static string HudLook() => string.Join(";", PlayerFarming.players.Select(p => p.hudHearts == null ? $"{p.isLamb} none"
        : $"{(p.isLamb ? "Lamb" : "Goat")} {p.hudHearts.gameObject.activeInHierarchy} at {((RectTransform)p.hudHearts.transform).anchoredPosition:F0} scale {p.hudHearts.transform.lossyScale.x:F2} icon {p.hudHearts.coopIndicatorIcon?.gameObject.activeInHierarchy}"));

    // The guest comes back into a room that is over: the same traps, the same chest and the same hearts as before.
    private IEnumerator LateToACleared(BiomeGenerator biome)
    {
        yield return new WaitForSecondsRealtime(1f);
        MP.Log.Info($"[trial] room before: {RoomLook()}");
        MP.Log.Info($"[trial] hud before: {HudLook()}");
        Shot("before");
        yield return Both("beforeLeaving");
        // Stands in for spikes, which few rooms have: it hears of a cleared room the way they do.
        TrapStandIn trap = null;
        if (!_host) trap = new GameObject("trial trap").AddComponent<TrapStandIn>();
        yield return Rejoin();
        if (!_host)
        {
            MP.Log.Info($"[trial] the trap was switched off {trap.Heard} times and left {trap.Left} times");
            if (trap.Heard == 0 || trap.Left == 0) throw new Exception("Traps stay on for somebody who comes later");
            Destroy(trap.gameObject);
        }
        yield return new WaitForSecondsRealtime(3f);
        string room = RoomLook();
        MP.Log.Info($"[trial] room after: {room}");
        MP.Log.Info($"[trial] hud after: {HudLook()}");
        Shot("after");
        foreach (PlayerFarming player in PlayerFarming.players)
        {
            // Where its frame is on the screen, not where it is within a parent that may be somewhere else.
            Vector3 frame = player.hudHearts.coopIndicatorIcon.transform.position;
            MP.Log.Info($"[trial] hearts of {(player.isLamb ? "Lamb" : "Goat")} at {frame:F0} of {Screen.width}x{Screen.height}");
            if (frame.x < 5f || frame.x > Screen.width || frame.y < 0f || frame.y > Screen.height) throw new Exception($"Hearts are off the screen after rejoining: {frame:F0}");
        }

        yield return Both("late", room);
        if (ReadPartner("late") != room) throw new Exception($"The room differs. Here: {room} There: {ReadPartner("late")}");
    }
}
