using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BepInEx;
using GoatOverIP.Core.Session;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.DeathScreen;
using MMBiomeGeneration;
using MMTools;
using Rewired;
using UnityEngine;
using MP = GoatOverIP.Plugin.Plugin;

// Installed only for the duration of scripts/test-coop.ps1. The marker files are test
// barriers and observations, not a transport: all game state must arrive through the mod.
[BepInPlugin("com.n0uur.goatoverip.trial", "Goat over IP regression trial", "1.0.0")]
[BepInDependency(MP.PluginGuid)]
public sealed class CoopTrial : BaseUnityPlugin
{
    private string _dir, _role, _partner;
    private bool _host;
    private static PlayerFarming Local => MP.Runtime.RemotePlayers.LocalPlayer;
    private static PlayerFarming Remote => MP.Runtime.RemotePlayers.RemotePlayer;
    private void Awake()
    {
        _dir = Environment.GetEnvironmentVariable("GOIP_COOP_TRIAL");
        if (string.IsNullOrEmpty(_dir) || MP.Options.AutoRole == SessionRole.None) return;
        _host = MP.Options.AutoRole == SessionRole.Host;
        if (_host && (!MP.Options.QuickStartBase || MP.Options.AutoLoadSaveSlot >= 0)) return;
        _role = _host ? "Host" : "Client";
        _partner = _host ? "Client" : "Host";
        // Plays the same dungeon again.
        if (int.TryParse(Environment.GetEnvironmentVariable("GOIP_COOP_SEED"), out _replay))
            foreach (string method in new[] { "PrepareSeed", "SendStart" })
                new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(CrusadeSyncService), method), new HarmonyMethod(typeof(CoopTrial), nameof(ReplaySeed)));
        MP.Runtime.StartCoroutine(IgnoreInput());
        new Harmony("com.n0uur.goatoverip.trial").Patch(AccessTools.Method(typeof(RewiredGameplayInputSource), nameof(RewiredGameplayInputSource.GetAdvanceDialogueButtonDown)),
            postfix: new HarmonyMethod(typeof(CoopTrial), nameof(PressAdvance)));
        MP.Runtime.StartCoroutine(Run());
    }

    // Reads through story dialogue met on the way, a press every two seconds, each player in turn.
    private static int _replay;
    private static void ReplaySeed(ref int seed)
    {
        if (BiomeGenerator.Instance == null) seed = _replay;
    }

    private static bool _reading;
    private static float _nextPress;
    private static void PressAdvance(ref bool __result)
    {
        if (!_reading || Time.unscaledTime < _nextPress) return;
        _nextPress = Time.unscaledTime + (MP.Options.AutoRole == SessionRole.Host ? 2f : 2.7f);
        __result = true;
    }

    // Someone may be working on this computer while the two windows are open.
    private static IEnumerator IgnoreInput()
    {
        while (true)
        {
            if (ReInput.isReady) foreach (Controller controller in ReInput.controllers.Controllers) controller.enabled = false;
            yield return null;
        }
    }

    private string FileName(string role, string key) => Path.Combine(_dir, role + "." + key);
    private float _lastStep, _nextTrace;
    private readonly Queue<string> _trace = new Queue<string>();
    private string _lastKey = "start";
    // Waiting forever would only leave two idle windows on the screen.
    // With open doors the game lifts everybody up every five seconds. In a fight it does not.
    private bool _fighting;
    private static readonly AccessTools.FieldRef<CoopManager, float> LastLift = AccessTools.FieldRefAccess<CoopManager, float>("AutoReviveBuffer");
    private void Update()
    {
        if (Local != null && Time.unscaledTime >= _nextTrace)
        {
            _nextTrace = Time.unscaledTime + 0.15f;
            _trace.Enqueue($"{Local.transform.position.x:F1},{Local.transform.position.y:F1}/{Local.state.CURRENT_STATE}/{(Local.GoToAndStopping ? "walk" : "")}{(LetterBox.IsPlaying ? "+box" : "")}{(MP.Runtime.CutsceneSync.IsPlaying ? "+scene" : "")}");
            if (_trace.Count > 45) _trace.Dequeue();
        }
        if (_fighting && CoopManager.Instance != null) LastLift(CoopManager.Instance) = Time.time;
        if (_lastStep <= 0f || _lastKey == "pass" || _lastKey == "error" || Time.realtimeSinceStartup - _lastStep < 75f) return;
        Mark("error", $"Nothing happened for 75 s after '{_lastKey}'. Local: {Describe(Local)}. Partner: {Describe(Remote)}.");
    }
    private static string Describe(PlayerFarming p) => p == null ? "none" : $"{p.state.CURRENT_STATE} hp={p.health.HP} down={p.IsKnockedOut}";

    private void Mark(string key, string value = "ok")
    {
        string path = FileName(_role, key);
        _lastStep = Time.realtimeSinceStartup;
        _lastKey = key;
        File.WriteAllText(path + ".tmp", value);
        File.Move(path + ".tmp", path);
        MP.Log.Info($"[trial] {key}: {value}");
    }
    private bool Partner(string key) => File.Exists(FileName(_partner, key));
    // The other game may still hold the file it just wrote.
    private static string Read(string path)
    {
        using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var text = new StreamReader(file)) return text.ReadToEnd();
    }

    private string ReadPartner(string key) => Read(FileName(_partner, key));
    private static string Offers() => string.Join(";", Interaction_WeaponSelectionPodium.Podiums
        .Where(p => p != null && p.isActiveAndEnabled && p.Interactable && p.TypeOfWeapon != EquipmentType.None)
        .Select(p => $"{p.transform.position:F1}:{p.Type}:{p.TypeOfWeapon}:{p.LambOnly}:{p.GoatOnly}").OrderBy(x => x));

    private IEnumerator Run()
    {
        // Nested steps run on this stack, so that a failure anywhere is reported.
        var steps = new Stack<IEnumerator>();
        steps.Push(Steps());
        while (steps.Count > 0)
        {
            object next;
            try
            {
                if (!steps.Peek().MoveNext())
                {
                    steps.Pop();
                    continue;
                }
                next = steps.Peek().Current;
                if (next is IEnumerator nested && !(next is CustomYieldInstruction))
                {
                    steps.Push(nested);
                    continue;
                }
            }
            catch (Exception ex)
            {
                Mark("error", ex.ToString());
                yield break;
            }
            yield return next;
        }
    }

    private IEnumerator Steps()
    {
        yield return Base();
        if (_host) MP.Runtime.CrusadeSync.HostLaunchAuthorizedCrusade(FollowerLocation.Dungeon1_1, "Dungeon1");
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && MP.Runtime.Session.HasRemotePlayers &&
            BiomeGenerator.Instance != null && BiomeGenerator.Instance.CurrentRoom != null && !MMTransition.IsPlaying && Local != null && Remote != null);
        yield return new WaitForSecondsRealtime(2);
        if (!MP.Runtime.SaveSync.IsTemporaryCult) throw new Exception("Not an isolated test cult");
        var biome = BiomeGenerator.Instance;
        Mark("room", $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}");
        yield return new WaitUntil(() => Partner("room"));
        Mark("start", $"{Local.state.CURRENT_STATE} scale={Time.timeScale} offers={Offers()} doors={Door.Doors.Count}");
        yield return new WaitUntil(() => MMRoomGeneration.GenerateRoom.Instance.GeneratedDecorations && !MMTransition.IsPlaying);
        yield return new WaitForSecondsRealtime(2f);
        yield return CompareLayout("layout");
        yield return Settled();
        int initial = Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG);
        Mark("initial", initial.ToString());
        yield return new WaitUntil(() => Partner("initial"));
        if (!_host) Inventory.ChangeItemQuantity(InventoryItem.ITEM_TYPE.LOG, 3);
        yield return new WaitUntil(() => Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG) >= initial + 3);
        yield return new WaitForSecondsRealtime(0.4f);
        if (Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG) != initial + 3) throw new Exception("Duplicated change");
        Mark("quantity", (initial + 3).ToString());
        yield return new WaitUntil(() => Partner("quantity"));
        if (!_host)
        {
            Inventory.items.RemoveAll(item => item.type == (int)InventoryItem.ITEM_TYPE.LOG);
            MP.Runtime.RequestResyncFromHost();
            yield return new WaitUntil(() => Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG) == initial + 3);
        }
        Mark("resynced", Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG).ToString());
        yield return new WaitUntil(() => Partner("resynced"));
        yield return new WaitUntil(() => !MP.Runtime.NativeSequencePlaying && Time.timeScale > 0 && Offers().Length > 0);
        yield return new WaitForSecondsRealtime(1);
        Mark("offers", Offers());
        yield return new WaitUntil(() => Partner("offers"));
        if (Offers() != ReadPartner("offers")) throw new Exception("Different podiums");

        if (_host)
        {
            var scene = new SimpleCutscene.CutsceneScene("CoopTrial");
            scene.Scene.Add(new SimpleCutscene.CutsceneObject(SimpleCutscene.CutsceneObject.TypeOfScene.Conversation)
            {
                Entries = new List<ConversationEntry> { new ConversationEntry(Local.gameObject, "Conversation_NPC/FollowerSpawn/Line1", "") }
            });
            var sequence = Local.gameObject.AddComponent<SimpleCutscene>();
            sequence.Cutscene.Add(scene);
            sequence.Play();
        }
        yield return new WaitUntil(() => MMConversation.isPlaying && LetterBox.IsPlaying && Local.state.CURRENT_STATE == StateMachine.State.InActive);
        Mark("dialogue", MMConversation.CURRENT_CONVERSATION.Entries[0].TermToSpeak);
        yield return new WaitUntil(() => Partner("dialogue"));
        yield return new WaitForSecondsRealtime(1.2f);
        if (_host) MMConversation.mmConversation.CloseImmediately();
        yield return new WaitUntil(() => !MMConversation.isPlaying && !LetterBox.IsPlaying && Local.state.CURRENT_STATE != StateMachine.State.InActive);
        Mark("released");
        yield return new WaitUntil(() => Partner("released"));

        var door = Door.Doors.Where(d => d != null && d.isActiveAndEnabled && d.RoomLockController != null &&
            d.RoomLockController.isActiveAndEnabled).OrderBy(d => d.direction).First().RoomLockController;
        if (_host) { door.ForcedLocked = true; door.DoorUp(); }
        yield return new WaitUntil(() => !door.Open && door.ForcedLocked && door.BlockingCollider.activeSelf);
        if (_host)
        {
            var closedExit = Door.Doors.First(d => d.RoomLockController == door);
            AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(closedExit, new object[] { Local.circleCollider2D });
            if (MP.Runtime.CrusadeSync.ActiveRoomCountdown.Active || MMTransition.IsPlaying)
                throw new Exception("Locked door accepted a traversal");
        }
        Mark("closed");
        yield return new WaitUntil(() => Partner("closed"));
        if (_host) { door.ForcedLocked = false; door.DoorDown(true); }
        yield return new WaitUntil(() => door.Open && !door.ForcedLocked && !door.BlockingCollider.activeSelf);
        Mark("opened");
        yield return new WaitUntil(() => Partner("opened"));
        if (_host) door.DoorUp();
        yield return new WaitUntil(() => !door.Open);
        Mark("relocked");
        yield return new WaitUntil(() => Partner("relocked"));

        foreach (bool curse in new[] { false, true })
        foreach (bool lamb in new[] { true, false })
        {
            string who = (lamb ? "lamb" : "goat") + (curse ? "Curse" : "");
            var kind = curse ? Interaction_WeaponSelectionPodium.Types.Curse : Interaction_WeaponSelectionPodium.Types.Weapon;
            if (lamb == _host)
            {
                var podium = Interaction_WeaponSelectionPodium.Podiums.First(p => p != null && p.isActiveAndEnabled && p.Interactable &&
                    p.Type == kind && p.TypeOfWeapon != EquipmentType.None && !(lamb ? p.GoatOnly : p.LambOnly));
                Vector3 target = podium.transform.position + podium.ActivatorOffset;
                Local.transform.position = target;
                CameraFollowTarget.Instance.SnapTo(target);
                Mark(who + "Target", podium.TypeOfWeapon.ToString());
                yield return new WaitUntil(() => Local.interactor.CurrentInteraction == podium);
                yield return new WaitUntil(() => Partner(who + "Focus"));
                Mark(who + "Dispatch", $"native={podium.GetType().Name} position={Local.transform.position:F1}");
                AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { podium });
            }
            else
            {
                yield return new WaitUntil(() => Partner(who + "Target"));
                yield return new WaitUntil(() => Remote.interactor.CurrentInteraction is Interaction_WeaponSelectionPodium focus && focus.Type == kind);
                Mark(who + "Focus");
            }
            PlayerFarming wearer = lamb == _host ? Local : Remote;
            yield return new WaitUntil(() => (curse ? wearer.currentCurse : wearer.currentWeapon) != EquipmentType.None && !wearer.GoToAndStopping);
            yield return new WaitForSecondsRealtime(1.5f);
            if (lamb == _host) Local.transform.position = new Vector3(lamb ? -2f : 2f, -3f, 0f);
            Mark(who, (curse ? wearer.currentCurse : wearer.currentWeapon).ToString());
            yield return new WaitUntil(() => Partner(who));
        }
        if (!_host) MP.Runtime.RequestResyncFromHost();
        yield return new WaitForSecondsRealtime(1);
        if (Local.currentWeapon == EquipmentType.None || Remote.currentWeapon == EquipmentType.None)
            throw new Exception("Resync lost a loadout");
        Mark("loadouts", string.Join(";", PlayerFarming.players.OrderBy(p => p.playerID)
            .Select(p => $"{p.playerID}:{p.currentWeapon}:{p.currentWeaponLevel}:{p.currentCurse}:{p.currentCurseLevel}")));
        yield return new WaitUntil(() => Partner("loadouts") && RoomLockController.DoorsOpen);
        var previous = biome.CurrentRoom;
        var exit = Door.Doors.First(d => d != null && d.isActiveAndEnabled && d.RoomLockController != null &&
            d.RoomLockController.Open && !d.RequiresUnlocking && d.ConnectionType != MMRoomGeneration.GenerateRoom.ConnectionTypes.Entrance);
        Mark("exit", $"{exit.direction}:{exit.ConnectionType}");
        yield return new WaitUntil(() => Partner("exit"));
        if (!_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomCountdown.Active);
        Mark("countdown");
        yield return new WaitUntil(() => Partner("countdown"));
        if (!_host) MP.Runtime.CrusadeSync.CancelLocalRoomReady();
        yield return new WaitUntil(() => !MP.Runtime.CrusadeSync.ActiveRoomCountdown.Active);
        if (MMTransition.IsPlaying || biome.CurrentRoom != previous) throw new Exception("Cancellation left the room");
        Mark("cancelled");
        yield return new WaitUntil(() => Partner("cancelled"));
        if (_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        else
        {
            yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomCountdown.Active);
            MP.Runtime.CrusadeSync.ConfirmLocalReadyForPendingRoom();
        }
        yield return new WaitUntil(() => biome.CurrentRoom != null && biome.CurrentRoom != previous && !MMTransition.IsPlaying);
        Mark("next", $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}");
        yield return new WaitUntil(() => Partner("next"));
        yield return Arrive(biome, 0);
        _reading = true;
        yield return Clear(biome, 0);
        _fighting = true;
        yield return Revive();
        _fighting = false;
        yield return WalkTo(biome, room => room.N_Room?.ConnectionType == MMRoomGeneration.GenerateRoom.ConnectionTypes.NextLayer);
        yield return ChooseBossFloor(biome);
        yield return Rejoin();
        biome = BiomeGenerator.Instance;
        yield return WalkTo(biome, room => room.IsBoss);
        yield return Boss(biome);
        _fighting = true;
        yield return Fall();
        Mark("pass");
    }

    private static T Field<T>(object owner, string name) => (T)AccessTools.Field(owner.GetType(), name).GetValue(owner);
    private static List<FollowerRecruit> Newcomers() => UnityEngine.Object.FindObjectsOfType<FollowerRecruit>()
        .Where(r => r.Follower?.Brain?.Info != null).OrderBy(r => r.Follower.Brain.Info.ID).ToList();
    private static string Roster() => string.Join(";", DataManager.Instance.Followers.OrderBy(f => f.ID)
        .Select(f => $"{f.ID}:{f.Name}:{f.SkinName}:{f.SkinColour}:{f.SkinVariation}:{string.Join(",", f.Traits.OrderBy(x => x))}"));

    // Both players indoctrinate a different newcomer at the same time, and one builds while the other's menu is open.
    private IEnumerator Base()
    {
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && MP.Runtime.Session.HasRemotePlayers &&
            PlayerFarming.Location == FollowerLocation.Base && !MMTransition.IsPlaying && Local != null && Remote != null);
        yield return new WaitForSecondsRealtime(3);
        if (!MP.Runtime.SaveSync.IsTemporaryCult) throw new Exception("Not an isolated test cult");
        Mark("base");
        yield return new WaitUntil(() => Partner("base"));

        // A new cult asks the host, and only the host, how hard it should be.
        if (_host)
        {
            UIDifficultySelectorOverlayController prompt = null;
            yield return new WaitUntil(() => (prompt = UnityEngine.Object.FindObjectOfType<UIDifficultySelectorOverlayController>()) != null);
            yield return new WaitForSecondsRealtime(1.5f);
            AccessTools.Method(prompt.GetType(), "SelectDifficulty").Invoke(prompt, new object[] { 2 });
        }
        yield return new WaitUntil(() =>
        {
            if (!_host && UnityEngine.Object.FindObjectOfType<UIDifficultySelectorOverlayController>() != null) throw new Exception("The client was asked too");
            return DataManager.Instance.MetaData.Difficulty == 2 && !LetterBox.IsPlaying;
        });
        if (DifficultyManager.PrimaryDifficulty != DifficultyManager.Difficulty.Hard) throw new Exception("Difficulty is " + DifficultyManager.PrimaryDifficulty);
        Mark("difficulty", DifficultyManager.PrimaryDifficulty.ToString());
        yield return new WaitUntil(() => Partner("difficulty"));

        if (_host)
        {
            DataManager.Instance.InTutorial = true;
            for (int i = 0; i < 2; i++)
                FollowerManager.CreateNewRecruit(FollowerInfo.NewCharacter(FollowerLocation.Base), NotificationCentre.NotificationType.NewRecruit);
        }
        Vector3 portal = BiomeBaseManager.Instance.RecruitSpawnLocation.transform.position;
        Local.transform.position = portal + new Vector3(_host ? -3f : 3f, -2f);
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return new WaitUntil(() => Newcomers().Count == 2 && Newcomers().All(r => r.Interactable));
        List<FollowerRecruit> waiting = Newcomers();
        Mark("newcomers", string.Join(",", waiting.Select(r => r.Follower.Brain.Info.ID)));
        yield return new WaitUntil(() => Partner("newcomers"));

        // The client reaches for the host's newcomer first and must not get it.
        if (!_host)
        {
            yield return new WaitUntil(() => Partner("menu"));
            Local.transform.position = waiting[0].transform.position;
            yield return new WaitForSecondsRealtime(1.5f);
            if (Local.interactor.CurrentInteraction == waiting[0]) throw new Exception("Both players can take the same newcomer");
        }
        FollowerRecruit mine = waiting[_host ? 0 : 1];
        int id = mine.Follower.Brain.Info.ID;
        Local.transform.position = mine.transform.position + new Vector3(0f, -0.5f);
        CameraFollowTarget.Instance.SnapTo(Local.transform.position);
        yield return new WaitUntil(() => Local.interactor.CurrentInteraction == mine);
        AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { mine });
        float started = Time.realtimeSinceStartup;
        UIFollowerIndoctrinationMenuController menu = null;
        while (menu == null)
        {
            if (MMConversation.isPlaying && Time.realtimeSinceStartup - started > 2f) MMConversation.mmConversation.CloseImmediately();
            menu = UnityEngine.Object.FindObjectOfType<UIFollowerIndoctrinationMenuController>();
            yield return new WaitForSecondsRealtime(0.2f);
        }
        Mark("menu", id.ToString());
        yield return new WaitUntil(() => Partner("menu"));
        yield return new WaitForSecondsRealtime(1.5f);
        if (menu == null) throw new Exception("The partner's menu closed this one");
        if (Time.timeScale == 0f) throw new Exception("A private menu stopped the world");
        Mark("together");
        yield return new WaitUntil(() => Partner("together"));

        var input = Field<MMInputField>(menu, "_nameInputField");
        input.text = _host ? "Hostling" : "Goatling";
        AccessTools.Method(menu.GetType(), "OnNameEndedEditing").Invoke(menu, new object[] { input.text });
        if (!_host)
        {
            Field<MMButton>(menu, "_acceptButton").onClick.Invoke();
            yield return new WaitUntil(() => DataManager.Instance.Followers.Any(f => f.ID == id));
            Mark("goatDone", id.ToString());
        }
        else
        {
            // The host's menu stays open while the client finishes, so nothing may depend on both closing together.
            yield return new WaitUntil(() => Partner("goatDone") && DataManager.Instance.Followers.Any(f => f.Name == "Goatling"));
            if (menu == null) throw new Exception("The client's indoctrination closed the host's menu");
            Field<MMButton>(menu, "_acceptButton").onClick.Invoke();
        }
        yield return new WaitUntil(() => DataManager.Instance.Followers.Count == 2 && DataManager.Instance.Followers_Recruit.Count == 0);
        yield return CloseMenus();
        yield return new WaitForSecondsRealtime(3f);
        yield return CloseMenus();
        foreach (FollowerInfo info in DataManager.Instance.Followers)
            if (FollowerManager.FindFollowerByID(info.ID) == null) throw new Exception($"No body for follower {info.Name}");
        if (Newcomers().Count != 0) throw new Exception("A newcomer is still waiting");
        Mark("roster", Roster());
        yield return new WaitUntil(() => Partner("roster"));

        // Client builds; the building must exist once, under the same ID.
        int before = DataManager.Instance.BaseStructures.Count(s => s.Type == StructureBrain.TYPES.DECORATION_TREE);
        if (!_host)
            StructureManager.BuildStructure(FollowerLocation.Base, StructuresData.GetInfoByType(StructureBrain.TYPES.DECORATION_TREE, 0),
                portal + new Vector3(4f, -4f), Vector2Int.one);
        yield return new WaitUntil(() => DataManager.Instance.BaseStructures.Count(s => s.Type == StructureBrain.TYPES.DECORATION_TREE) > before);
        yield return new WaitForSecondsRealtime(2f);
        Mark("built", string.Join(",", DataManager.Instance.BaseStructures.Where(s => s.Type == StructureBrain.TYPES.DECORATION_TREE).Select(s => s.ID).OrderBy(x => x)));
        yield return new WaitUntil(() => Partner("built"));

        // Story flags and counters changed on both sides at once.
        DataManager.Instance.STATS_Sacrifices += _host ? 2 : 3;
        if (_host) DataManager.Instance.SozoIntro = true; else DataManager.Instance.MidasIntro = true;
        yield return new WaitUntil(() => DataManager.Instance.STATS_Sacrifices == 5 && DataManager.Instance.SozoIntro && DataManager.Instance.MidasIntro);
        yield return new WaitForSecondsRealtime(1.5f);
        Mark("cult", $"{DataManager.Instance.STATS_Sacrifices}:{Roster()}:{DataManager.Instance.CurrentDayIndex}");
        yield return new WaitUntil(() => Partner("cult"));
    }

    private static IEnumerator CloseMenus()
    {
        for (float end = Time.realtimeSinceStartup + 6f; UIMenuBase.ActiveMenus.Count > 0 && Time.realtimeSinceStartup < end;)
        {
            UIMenuBase top = UIMenuBase.ActiveMenus[UIMenuBase.ActiveMenus.Count - 1];
            top.Hide(true);
            yield return new WaitForSecondsRealtime(0.5f);
        }
    }

    private static List<Health> Enemies() => Health.team2.Where(h => h != null && h.gameObject.activeInHierarchy && h.HP > 0f &&
        h.GetComponent<UnitObject>() != null).ToList();

    // Entry walks and story scenes end by themselves; a client that never gets its own actions back is a bug.
    private static IEnumerator Settled()
    {
        for (float end = Time.realtimeSinceStartup + 20f; MP.Runtime.CutsceneSync.SuppressClientWorldEffects;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("Client actions stay suppressed");
            yield return null;
        }
    }

    private static bool Nudged(string a, string b)
    {
        string[] x = a.Split('@', ','), y = b.Split('@', ',');
        return x.Length == 3 && y.Length == 3 && x[0] == y[0] && Vector2.Distance(
            new Vector2(float.Parse(x[1], CultureInfo.InvariantCulture), float.Parse(x[2], CultureInfo.InvariantCulture)),
            new Vector2(float.Parse(y[1], CultureInfo.InvariantCulture), float.Parse(y[2], CultureInfo.InvariantCulture))) < 1f;
    }

    // Floor pieces, encounters, plants, props and breakables, by name and place.
    private IEnumerator CompareLayout(string key)
    {
        var room = MMRoomGeneration.GenerateRoom.Instance;
        // Crumbs of a broken prop fall at random and mean nothing.
        IEnumerable<string> parts = room.GetComponentsInChildren<Transform>(false)
            .Where(t => !t.name.StartsWith("Rubble") && (t.parent == room.SceneryTransform.transform || t.GetComponent<MMRoomGeneration.IslandPiece>() != null ||
                t.CompareTag("BreakableDecoration") || t.GetComponent<LongGrass>() != null))
            .Select(t => $"{t.name}@{t.position.x:F1},{t.position.y:F1}").OrderBy(x => x, StringComparer.Ordinal);
        File.WriteAllLines(FileName(_role, key + ".parts"), parts);
        Mark(key, parts.Count().ToString());
        yield return new WaitUntil(() => Partner(key));
        string[] mine = Read(FileName(_role, key + ".parts")).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries), other = Read(FileName(_partner, key + ".parts")).Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
        // Players brush against props on their way in, which moves them a little.
        var theirs = other.Except(mine).ToList();
        var only = new List<string>();
        foreach (string part in mine.Except(other))
        {
            int near = theirs.FindIndex(p => Nudged(part, p));
            if (near >= 0) theirs.RemoveAt(near);
            else only.Add(part);
        }
        only = only.Take(8).ToList();
        if (only.Count > 0 || mine.Length != other.Length)
            throw new Exception($"Different room: {mine.Length} against {other.Length} parts, only here: {string.Join(" | ", only)}");
    }

    private IEnumerator Travel(BiomeGenerator biome, int step, Door.Direction side)
    {
        Local.health.HP = Local.health.totalHP;
        yield return new WaitUntil(() => Exit(side) != null && !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying);
        yield return new WaitForSecondsRealtime(1f);
        var previous = biome.CurrentRoom;
        Door exit = Exit(side);
        Mark("ready" + step);
        yield return new WaitUntil(() => Partner("ready" + step));
        if (_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        else
        {
            yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomCountdown.Active);
            MP.Runtime.CrusadeSync.ConfirmLocalReadyForPendingRoom();
        }
        yield return new WaitUntil(() => biome.CurrentRoom != null && biome.CurrentRoom != previous && !MMTransition.IsPlaying);
        yield return Arrive(biome, step);
    }

    private IEnumerator Arrive(BiomeGenerator biome, int step)
    {
        Local.health.HP = Local.health.totalHP;
        Local.health.BlueHearts = 20f;
        yield return new WaitForSecondsRealtime(2.5f);
        Mark("room" + step, $"{biome.CurrentX}:{biome.CurrentY}");
        yield return new WaitUntil(() => Partner("room" + step));
        if (ReadPartner("room" + step) != $"{biome.CurrentX}:{biome.CurrentY}") throw new Exception("Players are in different rooms");
        // Both walk in from the same door, inside the room.
        Vector3 entry = Local.transform.position;
        // The game stops just inside the door of a room that was cleared before.
        bool inside = BiomeGenerator.PointWithinIsland(entry, out _, false) ||
            Door.Doors.Any(d => d != null && d.isActiveAndEnabled && Vector3.Distance(d.PlayerPosition.position, entry) < 2.5f);
        if (Vector3.Distance(entry, Remote.transform.position) > 4f || !inside)
            throw new Exception($"Entered at {entry:F1}, partner at {Remote.transform.position:F1}. {string.Join(" ", _trace)}");
        // A boss introduces itself first.
        if (!biome.CurrentRoom.IsBoss && (Local.GoToAndStopping || Local.state.CURRENT_STATE == StateMachine.State.InActive))
            throw new Exception($"No control after entering: {Local.state.CURRENT_STATE}");
        yield return CompareLayout("layout" + step);
        yield return Settled();
    }

    private static Door Exit(Door.Direction side) => Door.Doors.FirstOrDefault(d => d != null && d.isActiveAndEnabled && d.direction == side &&
        d.RoomLockController != null && d.RoomLockController.Open);

    private static IEnumerable<(Door.Direction Side, RoomConnection To)> Ways(BiomeRoom room)
    {
        yield return (Door.Direction.North, room.N_Room);
        yield return (Door.Direction.East, room.E_Room);
        yield return (Door.Direction.South, room.S_Room);
        yield return (Door.Direction.West, room.W_Room);
    }

    // Through every door on the shortest way, fighting whatever is met.
    private int _step;
    private IEnumerator WalkTo(BiomeGenerator biome, Func<BiomeRoom, bool> goal)
    {
        var from = new Dictionary<BiomeRoom, (BiomeRoom Room, Door.Direction Side)>();
        var open = new Queue<BiomeRoom>(new[] { biome.CurrentRoom });
        BiomeRoom end = goal(biome.CurrentRoom) ? biome.CurrentRoom : null;
        while (end == null && open.Count > 0)
        {
            BiomeRoom room = open.Dequeue();
            foreach (var way in Ways(room))
            {
                if (way.To?.Room == null || !way.To.Connected || way.To.Room == biome.CurrentRoom || from.ContainsKey(way.To.Room)) continue;
                from[way.To.Room] = (room, way.Side);
                if (goal(way.To.Room)) end = way.To.Room;
                open.Enqueue(way.To.Room);
            }
        }
        if (end == null) throw new Exception("No way to the wanted room");
        var route = new Stack<Door.Direction>();
        for (BiomeRoom room = end; room != biome.CurrentRoom; room = from[room].Room) route.Push(from[room].Side);
        while (route.Count > 0)
        {
            yield return Travel(biome, ++_step, route.Pop());
            if (!biome.CurrentRoom.IsBoss) yield return Clear(biome, _step);
        }
    }

    private IEnumerator Clear(BiomeGenerator biome, int step)
    {
        yield return new WaitForSecondsRealtime(1f);
        Mark("scan" + step, Enemies().Count.ToString());
        yield return new WaitUntil(() => Partner("scan" + step));
        if (int.Parse(Read(FileName("Host", "scan" + step))) > 0) yield return Fight(biome, step);
    }

    private static string RouteMap()
    {
        var map = Map.MapManager.Instance.CurrentMap;
        return string.Join(";", map.nodes.Select(n => $"{n.point}{n.nodeType}/{n.blueprint.name}/{n.Hidden}>{string.Join("", n.outgoing)}")) + "|" + string.Join("", map.path);
    }

    // The door at the end of a floor opens the adventure map. The host picks, both go.
    private IEnumerator ChooseBossFloor(BiomeGenerator biome)
    {
        yield return new WaitUntil(() => Exit(Door.Direction.North) != null && !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying);
        yield return new WaitForSecondsRealtime(1f);
        Door exit = Exit(Door.Direction.North);
        int floor = GameManager.CurrentDungeonFloor;
        Mark("floorEnd");
        yield return new WaitUntil(() => Partner("floorEnd"));
        if (_host) AccessTools.Method(typeof(Door), "OnTriggerEnter2D").Invoke(exit, new object[] { Local.circleCollider2D });
        else
        {
            yield return new WaitUntil(() => MP.Runtime.CrusadeSync.ActiveRoomCountdown.Active);
            MP.Runtime.CrusadeSync.ConfirmLocalReadyForPendingRoom();
        }
        UIAdventureMapOverlayController overlay = null;
        yield return new WaitUntil(() => (overlay = UnityEngine.Object.FindObjectOfType<UIAdventureMapOverlayController>()) != null &&
            overlay.isActiveAndEnabled && !overlay.IsShowing && Map.MapManager.Instance.CurrentNode != null);
        yield return new WaitForSecondsRealtime(2f);
        Mark("map", RouteMap());
        yield return new WaitUntil(() => Partner("map"));
        if (ReadPartner("map") != Read(FileName(_role, "map"))) throw new Exception("Different adventure maps");
        // A shortcut past the floors in between.
        var boss = Map.MapManager.Instance.CurrentMap.GetBossNode();
        // Every other run the client's map lacks it, as after an event that redrew both maps, and the host's has to win.
        bool known = _host || (biome.Seed & 1) == 0;
        if (known)
        {
            Map.MapManager.Instance.CurrentNode.AddOutgoing(boss.point);
            boss.AddIncoming(Map.MapManager.Instance.CurrentNode.point);
        }
        MP.Log.Info($"[trial] shortcut known: {known}");
        Mark("shortcut");
        yield return new WaitUntil(() => Partner("shortcut"));
        if (_host) overlay.OnNodeChosen(overlay.NodeFromPoint(boss.point));
        yield return new WaitUntil(() => GameManager.CurrentDungeonFloor == floor + 1 && biome.CurrentRoom != null && biome.Rooms.Any(r => r.IsBoss) &&
            !MMTransition.IsPlaying && !MP.Runtime.NativeSequencePlaying && Local != null && !Local.GoToAndStopping && Local.state.CURRENT_STATE != StateMachine.State.InActive);
        yield return Arrive(biome, ++_step);
        Mark("floor", $"{GameManager.CurrentDungeonFloor}:{string.Join(",", biome.Rooms.Select(r => $"{r.x}/{r.y}/{r.IsBoss}"))}");
        yield return new WaitUntil(() => Partner("floor"));
        if (ReadPartner("floor") != Read(FileName(_role, "floor"))) throw new Exception("Different boss floors");
    }

    private static string Loot() => string.Join(",", Inventory.items.Concat(Inventory.itemsDungeon).Where(i => i.quantity > 0)
        .GroupBy(i => i.type).OrderBy(g => g.Key).Select(g => $"{(InventoryItem.ITEM_TYPE)g.Key}={g.Sum(i => i.quantity)}"));

    // Intro, fight, the client frees the boss as a follower, chest, and the same result on both sides.
    private IEnumerator Boss(BiomeGenerator biome)
    {
        MiniBossManager manager = null;
        // It wakes when somebody comes close. Here that is the client.
        if (!_host)
            for (float t = 0f; t < 6f && !LetterBox.IsPlaying; t += Time.deltaTime)
            {
                Local.transform.position = Vector3.MoveTowards(Local.transform.position, new Vector3(0f, -0.5f), 2f * Time.deltaTime);
                yield return null;
            }
        Mark("approached");
        yield return new WaitUntil(() => (manager = UnityEngine.Object.FindObjectOfType<MiniBossManager>()) != null &&
            !LetterBox.IsPlaying && !RoomLockController.DoorsOpen && Enemies().Count > 0);
        yield return new WaitForSecondsRealtime(1f);
        string name = Field<MiniBossController>(manager, "CurrentMiniBoss").name;
        Mark("boss", $"{name}:{string.Join(",", Enemies().Select(h => $"{h.name}:{h.totalHP:F1}").OrderBy(x => x))}");
        yield return new WaitUntil(() => Partner("boss"));
        if (ReadPartner("boss") != Read(FileName(_role, "boss"))) throw new Exception("Different bosses");
        string before = Loot();
        for (float end = Time.realtimeSinceStartup + 70f; !manager.Completed;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception("The boss does not die: " + string.Join(",", Enemies().Select(h => $"{h.name}:{h.HP}")));
            Local.health.HP = Local.health.totalHP;
            foreach (Health target in Enemies().Take(3))
            {
                Local.transform.position = target.transform.position + new Vector3(_host ? -1.2f : 1.2f, 0f);
                target.DealDamage(6f, Local.gameObject, target.transform.position);
            }
            yield return new WaitForSecondsRealtime(0.3f);
        }
        Mark("bossDown", name);
        yield return new WaitUntil(() => Partner("bossDown"));

        Interaction_FollowerSpawn freed = null;
        yield return new WaitUntil(() => (freed = UnityEngine.Object.FindObjectOfType<Interaction_FollowerSpawn>()) != null && freed.Interactable && !LetterBox.IsPlaying);
        Mark("freed");
        yield return new WaitUntil(() => Partner("freed"));
        if (!_host)
        {
            Local.transform.position = freed.transform.position + new Vector3(0f, -0.7f);
            yield return new WaitUntil(() => Local.interactor.CurrentInteraction == freed);
            AccessTools.Method(typeof(Interactor), "Interact").Invoke(Local.interactor, new object[] { freed });
        }
        yield return new WaitUntil(() => freed == null);
        Mark("converted");
        yield return new WaitUntil(() => DataManager.Instance.CheckKilledBosses(name));
        // Coins fly out of the chest and to whoever is close.
        Local.transform.position = manager.Chest.transform.position + new Vector3(_host ? -1f : 1f, -1f);
        yield return new WaitForSecondsRealtime(10f);
        string after = Loot();
        if (after == before) throw new Exception("The boss gave nothing");
        Mark("reward", $"{after}|{string.Join(",", DataManager.Instance.Followers_Recruit.Select(f => $"{f.ID}:{f.Name}:{f.SkinName}"))}|{DataManager.Instance.BeatenFirstMiniBoss}|{DataManager.Instance.KillsInGame}");
        yield return new WaitUntil(() => Partner("reward"));
        if (ReadPartner("reward") != Read(FileName(_role, "reward"))) throw new Exception("Different rewards");
    }

    private IEnumerator Fight(BiomeGenerator biome, int step)
    {
        yield return new WaitForSecondsRealtime(1.5f);
        Mark("enemies" + step, string.Join(",", Enemies().Select(h => $"{h.name}:{h.totalHP:F1}").OrderBy(x => x)));
        yield return new WaitUntil(() => Partner("enemies" + step));
        if (ReadPartner("enemies" + step) != Read(FileName(_role, "enemies" + step))) throw new Exception("Different enemies");

        int kills = DataManager.Instance.KillsInGame, fallen = 0;
        Local.health.enabled = true;
        // Each player strikes through the native damage call until the room is clear.
        for (float end = Time.realtimeSinceStartup + 120f; !RoomLockController.DoorsOpen;)
        {
            if (Time.realtimeSinceStartup > end) throw new Exception($"Room never cleared, {Enemies().Count} enemies left");
            List<Health> alive = Enemies();
            if (alive.Count > 0 && !Local.IsKnockedOut)
            {
                Health target = alive[_host ? 0 : alive.Count - 1];
                Local.transform.position = target.transform.position + new Vector3(_host ? -0.8f : 0.8f, 0f);
                Local.health.HP = Local.health.totalHP;
                target.DealDamage(4f, Local.gameObject, target.transform.position);
                fallen++;
            }
            yield return new WaitForSecondsRealtime(0.3f);
        }
        if (fallen == 0) throw new Exception("Never struck an enemy");
        yield return new WaitForSecondsRealtime(3f);
        if (Enemies().Count != 0) throw new Exception("Enemies outlived the room");
        Mark("cleared" + step, $"{biome.CurrentX}:{biome.CurrentY}:{DataManager.Instance.KillsInGame}");
        yield return new WaitUntil(() => Partner("cleared" + step));
        if (ReadPartner("cleared" + step) != Read(FileName(_role, "cleared" + step))) throw new Exception("Different results");
        if (DataManager.Instance.KillsInGame == kills) throw new Exception("Kills were not counted");
    }

    private IEnumerator Revive()
    {
        // The game wakes everyone twice after a room is cleared.
        yield return new WaitForSecondsRealtime(7f);
        if (!_host)
        {
            Local.health.BlueHearts = 0f;
            Local.health.HP = 0f;
            CoopManager.KnockOutPlayer(Local);
        }
        yield return new WaitUntil(() => (_host ? Remote : Local).IsKnockedOut);
        Mark("knockedOut");
        yield return new WaitUntil(() => Partner("knockedOut"));
        yield return new WaitForSecondsRealtime(3f);
        if (!(_host ? Remote : Local).IsKnockedOut) throw new Exception("Stood up without help");
        if (_host)
        {
            Local.health.HP = Local.health.totalHP;
            Local.transform.position = Remote.transform.position + Vector3.right * 0.5f;
            var help = Remote.GetComponent<Interaction_CoopRevive>();
            yield return new WaitForSecondsRealtime(1f);
            help.OnInteract(Local.state);
        }
        yield return new WaitUntil(() => !(_host ? Remote : Local).IsKnockedOut);
        yield return new WaitForSecondsRealtime(2f);
        if ((_host ? Remote : Local).health.HP <= 0f) throw new Exception("Revived without health");
        Mark("revived");
        yield return new WaitUntil(() => Partner("revived"));
    }

    // Both go down, see the results of the run together and come home to the same cult.
    private IEnumerator Fall()
    {
        // The game wakes everyone twice after a room becomes active.
        yield return new WaitForSecondsRealtime(8f);
        foreach (bool host in new[] { false, true })
        {
            PlayerFarming victim = host == _host ? Local : Remote;
            if (host == _host)
            {
                // A first hit only shows how to dodge.
                for (int hit = 0; !Local.IsKnockedOut && Local.health.HP > 0f; hit++)
                {
                    if (hit > 20) throw new Exception("Cannot be hurt");
                    Local.health.enabled = true;
                    Local.health.invincible = Local.health.untouchable = false;
                    Local.health.BlueHearts = Local.health.BlackHearts = Local.health.SpiritHearts = 0f;
                    Local.health.HP = 1f;
                    Local.health.DealDamage(5f, Local.gameObject, Local.transform.position, false, Health.AttackTypes.Melee, true);
                    yield return new WaitForSecondsRealtime(0.3f);
                }
            }
            if (!host) yield return new WaitUntil(() => victim.IsKnockedOut);
            if (host && !(_host ? Remote : Local).IsKnockedOut) throw new Exception("The first one stood up again");
            Mark(host ? "hostFell" : "clientFell");
            yield return new WaitUntil(() => Partner(host ? "hostFell" : "clientFell"));
            yield return new WaitForSecondsRealtime(2f);
        }
        UIDeathScreenOverlayController results = null;
        yield return new WaitUntil(() => (results = UnityEngine.Object.FindObjectOfType<UIDeathScreenOverlayController>()) != null);
        _fighting = false;
        Mark("results");
        yield return new WaitUntil(() => Partner("results"));
        if (_host)
        {
            var next = Field<MMButton>(results, "_continueButton");
            yield return new WaitUntil(() => next.interactable && next.enabled);
            yield return new WaitForSecondsRealtime(1f);
            next.onClick.Invoke();
        }
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && PlayerFarming.Location == FollowerLocation.Base &&
            BiomeBaseManager.Instance != null && !MMTransition.IsPlaying && Local != null && Remote != null && !LetterBox.IsPlaying);
        yield return new WaitForSecondsRealtime(5f);
        if (Local.IsKnockedOut || Local.health.HP <= 0f || Local.state.CURRENT_STATE == StateMachine.State.InActive)
            throw new Exception($"Came home {Local.state.CURRENT_STATE} with {Local.health.HP} hearts");
        int bodies = FollowerManager.FollowersAtLocation(FollowerLocation.Base).Count;
        Mark("home", $"{Roster()}|{Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.LOG)}|{DataManager.Instance.KillsInGame}|{DataManager.Instance.playerDeaths}|{bodies}");
        yield return new WaitUntil(() => Partner("home"));
        if (ReadPartner("home") != Read(FileName(_role, "home"))) throw new Exception("Different cults after the run");
    }

    private IEnumerator Rejoin()
    {
        var biome = BiomeGenerator.Instance;
        string place = $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}";
        if (!_host)
        {
            MP.Runtime.Disconnect("Trial");
            yield return new WaitForSecondsRealtime(2f);
            MP.Runtime.StartClient(MP.Options.AutoIp, MP.Options.AutoPort);
        }
        else yield return new WaitUntil(() => !MP.Runtime.Session.HasRemotePlayers);
        yield return new WaitUntil(() => MP.Runtime.Session.Phase == ConnectionPhase.InGame && MP.Runtime.Session.HasRemotePlayers &&
            Local != null && Remote != null && !MMTransition.IsPlaying && BiomeGenerator.Instance?.CurrentRoom != null);
        yield return new WaitForSecondsRealtime(4f);
        biome = BiomeGenerator.Instance;
        if (LetterBox.IsPlaying || MP.Runtime.CutsceneSync.IsPlaying || Local.GoToAndStopping || Local.state.CURRENT_STATE == StateMachine.State.InActive)
            throw new Exception($"No control after rejoining: {Local.state.CURRENT_STATE}");
        string map = string.Join(",", biome.Rooms.Where(r => r.Visited || r.Completed).OrderBy(r => r.x).ThenBy(r => r.y).Select(r => $"{r.x}/{r.y}/{r.Completed}"));
        Mark("rejoined", $"{biome.Seed}:{biome.CurrentX}:{biome.CurrentY}:{map}:{RouteMap()}:{Roster()}");
        yield return new WaitUntil(() => Partner("rejoined"));
        if (_host && !Read(FileName(_role, "rejoined")).StartsWith(place)) throw new Exception("The host moved");
    }
}
