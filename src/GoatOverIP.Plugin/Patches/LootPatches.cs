using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using GoatOverIP.Plugin.Runtime;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.DeathScreen;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Patches
{
    /// <summary>Finds native methods by what they do, including the bodies of coroutines and callbacks the compiler hides in nested types.</summary>
    internal static class NativeScan
    {
        internal static IEnumerable<MethodBase> MethodsUsing(Type type, Func<OpCode, object, bool> match, bool nestedOnly = false)
        {
            if (!nestedOnly)
            {
                foreach (MethodInfo method in AccessTools.GetDeclaredMethods(type)) if (Uses(method, match)) yield return method;
            }
            foreach (Type nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                foreach (MethodBase method in MethodsUsing(nested, match)) yield return method;
            }
        }

        private static bool Uses(MethodInfo method, Func<OpCode, object, bool> match)
        {
            if (method.IsAbstract || method.ContainsGenericParameters || method.GetMethodBody() == null) return false;
            foreach (KeyValuePair<OpCode, object> instruction in PatchProcessor.ReadMethodBody(method))
            {
                if (match(instruction.Key, instruction.Value)) return true;
            }
            return false;
        }

        internal static bool SpawnsItem(OpCode code, object operand) =>
            operand is MethodInfo called && called.DeclaringType == typeof(InventoryItem)
            && (called.Name == nameof(InventoryItem.Spawn) || called.Name == nameof(InventoryItem.SpawnBlackSoul));

        internal static bool KillsFollower(OpCode code, object operand) =>
            operand is MethodInfo called && called.DeclaringType == typeof(FollowerBrain) && called.Name == nameof(FollowerBrain.Die);

        internal static bool WritesSaveData(OpCode code, object operand) =>
            code == OpCodes.Stfld && operand is FieldInfo field && field.DeclaringType == typeof(DataManager)
            || operand is MethodInfo called && called.Name == "Insert" && called.DeclaringType == typeof(List<FollowerInfo>);
    }

    // ---------------- PICKUPS ----------------

    [HarmonyPatch]
    internal static class LootPatches
    {
        private static LootSyncService Sync => Plugin.Runtime?.LootSync;

        internal static IEnumerator Nothing()
        {
            yield break;
        }

        private static IEnumerator Finish(Action callback)
        {
            callback?.Invoke();
            yield break;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(PickUp), "OnEnable")]
        private static void PickUp_OnEnable(PickUp __instance) => Sync?.OnPickUpEnabled(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(PickUp), "OnDisable")]
        private static void PickUp_OnDisable(PickUp __instance) => Sync?.OnItemDisabled(__instance.gameObject);

        [HarmonyPostfix, HarmonyPatch(typeof(BlackSoul), "OnEnable")]
        private static void BlackSoul_OnEnable(BlackSoul __instance) => Sync?.OnSoulEnabled(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(BlackSoul), "OnDisable")]
        private static void BlackSoul_OnDisable(BlackSoul __instance) => Sync?.OnItemDisabled(__instance.gameObject);

        [HarmonyPrefix, HarmonyPatch(typeof(BlackSoul), "CollectMe")]
        private static bool BlackSoul_CollectMe(BlackSoul __instance, PlayerFarming playerFarming) =>
            Sync?.BeforeCollectSoul(__instance, playerFarming) ?? true;

        // An avatar whose player is somewhere else stands still and switched off, but native code measures distances to it.
        [HarmonyPostfix, HarmonyPatch(typeof(BlackSoul), "UpdateCanPickUp")]
        private static void BlackSoul_UpdateCanPickUp()
        {
            PlayerFarming avatar = Plugin.Runtime?.RemotePlayers?.RemotePlayer;
            if (avatar != null && !avatar.gameObject.activeInHierarchy) avatar.CanPickupBlackSoul = false;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(PlayerFarming), nameof(PlayerFarming.FindClosestPlayer))]
        private static void FindClosestPlayer(ref PlayerFarming __result, bool ignoreKnockOut)
        {
            if (__result == null || __result.gameObject.activeInHierarchy) return;
            RemotePlayerController players = Plugin.Runtime?.RemotePlayers;
            if (players == null || !players.IsRemotePlayer(__result)) return;
            PlayerFarming local = players.LocalPlayer;
            if (local != null && (ignoreKnockOut || !local.IsKnockedOut)) __result = local;
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(InventoryItem), nameof(InventoryItem.Spawn), typeof(InventoryItem.ITEM_TYPE), typeof(int), typeof(Vector3), typeof(float), typeof(Action<PickUp>))]
        private static void InventoryItem_Spawn(InventoryItem.ITEM_TYPE type) => Sync?.BeginItemSpawn(type);

        [HarmonyFinalizer]
        [HarmonyPatch(typeof(InventoryItem), nameof(InventoryItem.Spawn), typeof(InventoryItem.ITEM_TYPE), typeof(int), typeof(Vector3), typeof(float), typeof(Action<PickUp>))]
        private static void InventoryItem_SpawnEnd() => Sync?.EndItemSpawn();

        // Vanilla returns null here by itself whenever fervour is disabled, so every caller copes with it.
        [HarmonyPrefix, HarmonyPatch(typeof(InventoryItem), nameof(InventoryItem.SpawnBlackSoul))]
        private static bool InventoryItem_SpawnBlackSoul(ref BlackSoul __result)
        {
            if (Sync?.PartnerSpawnsThis != true) return true;
            __result = null;
            return false;
        }

        // First, so that whatever another patch does with the hit still happens inside its scope.
        [HarmonyPrefix, HarmonyPriority(Priority.First), HarmonyPatch(typeof(Health), nameof(Health.DealDamage))]
        private static void Health_DealDamage(Health __instance, GameObject Attacker, out bool __state)
        {
            LootSyncService sync = Sync;
            __state = sync != null;
            sync?.BeginDamage(__instance, Attacker);
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(Health), nameof(Health.DealDamage))]
        private static void Health_DealDamageEnd(bool __state)
        {
            if (__state) Sync?.EndDamage();
        }

        [HarmonyPrefix]
        [HarmonyPatch(typeof(SoulCustomTarget), nameof(SoulCustomTarget.Create), typeof(GameObject), typeof(Vector3), typeof(Color), typeof(Action), typeof(float),
            typeof(float), typeof(bool), typeof(bool), typeof(bool), typeof(string), typeof(string), typeof(bool))]
        private static void SoulCustomTarget_Create(ref Action Callback)
        {
            if (Sync?.PartnerPaysThisBreak == true) Callback = null;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_EntranceShrine), nameof(Interaction_EntranceShrine.Die))]
        private static bool EntranceShrine_Die(Interaction_EntranceShrine __instance) => Sync?.BeforeShrineBreaks(__instance) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(BonusStatueBlackSoulDamage), "GiveBlackSoulsRoutine")]
        private static bool BlackSoulStatue(GameObject Target, ref IEnumerator __result) => PaysLocalPlayer(Target, ref __result);

        [HarmonyPrefix, HarmonyPatch(typeof(BonusStatueDevotionDamage), "GiveDevotionRoutine")]
        private static bool DevotionStatue(GameObject Target, ref IEnumerator __result) => PaysLocalPlayer(Target, ref __result);

        private static bool PaysLocalPlayer(GameObject target, ref IEnumerator result)
        {
            PlayerFarming player = target != null ? target.GetComponent<PlayerFarming>() : null;
            if (player == null || Plugin.Runtime?.RemotePlayers?.IsRemotePlayer(player) != true) return true;
            result = Nothing();
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(StealDevotionShrine), "FindLegendaryWeapon")]
        private static bool StealDevotionShrine_FindLegendaryWeapon(Action callback, ref IEnumerator __result)
        {
            if (Sync?.PartnerFindsShrineWeapon != true) return true;
            __result = Finish(callback);
            return false;
        }

        [HarmonyPostfix, HarmonyPatch(typeof(FoundItemPickUp), nameof(FoundItemPickUp.MagnetToPlayer))]
        private static void FoundItem_Magnet(FoundItemPickUp __instance) => Sync?.OnMagnetCalled(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_DoctrineStone), nameof(Interaction_DoctrineStone.MagnetToPlayer))]
        private static void DoctrineStone_Magnet(Interaction_DoctrineStone __instance) => Sync?.OnMagnetCalled(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(LoreStone), nameof(LoreStone.MagnetToPlayer))]
        private static void LoreStone_Magnet(LoreStone __instance) => Sync?.OnLoreStarted(__instance);

        // ---------------- CHESTS AND SHOPS ----------------

        [HarmonyPrefix, HarmonyPatch(typeof(Interaction_Chest), nameof(Interaction_Chest.Reveal))]
        private static bool Chest_Reveal(Interaction_Chest __instance) => Sync?.BeforeChestReveal(__instance) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(Interaction_Chest), nameof(Interaction_Chest.RevealBossReward))]
        private static void Chest_RevealBossReward(Interaction_Chest __instance) => Sync?.OnBossChest(__instance);

        [HarmonyPostfix, HarmonyPatch(typeof(shopKeeperManager), "Start")]
        private static void Shop_Start(shopKeeperManager __instance) => Sync?.OnShopStarted(__instance);

        // ---------------- TAROT ----------------

        [HarmonyPrefix, HarmonyPatch(typeof(TrinketManager), nameof(TrinketManager.AddTrinket))]
        private static bool TrinketManager_AddTrinket(TarotCards.TarotCard card, PlayerFarming playerFarming) =>
            Sync?.BeforeAddTrinket(card, playerFarming) ?? true;

        [HarmonyPostfix, HarmonyPatch(typeof(DataManager), nameof(DataManager.ResetRunData))]
        private static void DataManager_ResetRunData() => Sync?.OnRunReset();

        // Free cards, traded hearts and the ghosts' master belong to the player themselves; their own game applies them.
        [HarmonyPrefix, HarmonyPatch(typeof(BiomeGenerator), nameof(BiomeGenerator.ApplyCurrentFleeceModifiersIE))]
        private static bool ApplyFleece(PlayerFarming playerFarming, ref IEnumerator __result)
        {
            if (Plugin.Runtime?.RemotePlayers?.IsRemotePlayer(playerFarming) != true) return true;
            Sync.ShowFleeceGhosts(playerFarming);
            __result = Nothing();
            return false;
        }

        [HarmonyPrefix, HarmonyPatch(typeof(BiomeGenerator), "ApplyCurrentDungeonModifiersIE")]
        private static bool ApplyDungeonModifiers(PlayerFarming playerFarming, ref IEnumerator __result)
        {
            if (Plugin.Runtime?.RemotePlayers?.IsRemotePlayer(playerFarming) != true) return true;
            __result = Nothing();
            return false;
        }

        // ---------------- RELICS ----------------

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerRelic), "Update")]
        private static bool PlayerRelic_Update(PlayerRelic __instance) =>
            Plugin.Runtime?.RemotePlayers?.IsRemotePlayer(__instance.GetComponent<PlayerFarming>()) != true;

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerRelic), nameof(PlayerRelic.UseRelic))]
        private static bool PlayerRelic_UseRelic(PlayerRelic __instance, RelicType relicType, out bool __state)
        {
            __state = false;
            LootSyncService sync = Sync;
            return sync == null || sync.BeginRelic(__instance, relicType, out __state);
        }

        [HarmonyFinalizer, HarmonyPatch(typeof(PlayerRelic), nameof(PlayerRelic.UseRelic))]
        private static void PlayerRelic_UseRelicEnd(bool __state)
        {
            if (__state) Sync?.EndRelic();
        }

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerRelic), nameof(PlayerRelic.ConsumeRelic))]
        private static void PlayerRelic_ConsumeRelic(RelicType relicType) => Sync?.OnRelicConsumed(relicType);

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerRelic), "SpawnEnemy")]
        private static bool PlayerRelic_SpawnEnemy(PlayerRelic __instance) => Sync?.BeforeRelicEnemy(__instance, friendly: false) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(PlayerRelic), "SpawnFriendlyEnemy")]
        private static bool PlayerRelic_SpawnFriendlyEnemy(PlayerRelic __instance) => Sync?.BeforeRelicEnemy(__instance, friendly: true) ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(GenerateRoom), nameof(GenerateRoom.TurnEnemyIntoCritter))]
        private static bool GenerateRoom_TurnEnemyIntoCritter() => Sync?.MayTurnEnemyIntoCritter ?? true;

        [HarmonyPrefix, HarmonyPatch(typeof(FollowerBrain), nameof(FollowerBrain.Die))]
        private static bool FollowerBrain_Die() => !RelicSacrificePatch.HostDecides;

        // ---------------- RUN RESULTS ----------------

        // The host's game banks the run; the client's plays the same counters and waits for the host's numbers.
        [HarmonyPrefix, HarmonyPatch(typeof(Inventory), nameof(Inventory.AddItem), typeof(int), typeof(int), typeof(bool))]
        private static bool Inventory_AddItem(ref int quantity)
        {
            if (!RunResultsPatch.IsReplaying) return true;
            quantity = 0;
            return false;
        }

        // The host may already have emptied the bag this screen still counts.
        [HarmonyPrefix, HarmonyPatch(typeof(UIDeathScreenOverlayController), "SetLootPenaltyDisplay")]
        private static bool SetLootPenaltyDisplay(DeathScreenInventoryItem inventoryItem) => IsInBag(inventoryItem);

        [HarmonyPrefix, HarmonyPatch(typeof(UIDeathScreenOverlayController), "SetFragileLootDisplay")]
        private static bool SetFragileLootDisplay(DeathScreenInventoryItem inventoryItem) => IsInBag(inventoryItem);

        private static bool IsInBag(DeathScreenInventoryItem item) => Inventory.GetDungeonItemByType((int)item.Type) != null;
    }

    [HarmonyPatch]
    internal static class PickUpCollectPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(PickUp), nameof(PickUp.PickMeUp));
            yield return AccessTools.DeclaredMethod(typeof(PickUpMenticideMushroom), nameof(PickUp.PickMeUp));
            yield return AccessTools.DeclaredMethod(typeof(PickUpSoulFragment), nameof(PickUp.PickMeUp));
        }

        // showOnly: the partner's game pays, so the native effects run here without the item.
        private static bool Prefix(PickUp __instance, out bool __state)
        {
            __state = false;
            LootSyncService sync = Plugin.Runtime?.LootSync;
            if (sync == null) return true;
            bool run = sync.BeforeCollect(__instance, out __state);
            if (__state) __instance.AddToInventory = false;
            sync.Paying++;
            return run;
        }

        private static void Finalizer(PickUp __instance, bool __state)
        {
            LootSyncService sync = Plugin.Runtime?.LootSync;
            if (sync != null && sync.Paying > 0) sync.Paying--;
            if (__state) __instance.AddToInventory = true;
        }
    }

    // Rewards of the room itself. Both games run the same boss death or chest; only the host's items are real.
    [HarmonyPatch]
    internal static class WorldSpawnPatch
    {
        private static readonly Type[] Spawners =
        {
            typeof(Interaction_Chest), typeof(EnemyDeathCatEye), typeof(EnemyGuardian1), typeof(EnemyGuardian2), typeof(MiniBossManager),
            typeof(WarriorTrioMinibossController), typeof(Interaction_TempleBossDoor), typeof(YngyaChunk), typeof(Demon_Collector),
            typeof(CapturedFollowerChain), typeof(UnitObject), typeof(MidasBaseController)
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type spawner in Spawners)
            {
                foreach (MethodBase method in NativeScan.MethodsUsing(spawner, NativeScan.SpawnsItem)) yield return method;
            }
        }

        private static void Prefix(out bool __state)
        {
            LootSyncService sync = Plugin.Runtime?.LootSync;
            __state = sync != null;
            sync?.BeginWorldSpawn();
        }

        private static void Finalizer(bool __state)
        {
            if (__state) Plugin.Runtime.LootSync.EndWorldSpawn();
        }
    }

    // Trophies these scenes fly into the player's hands. Each game animates its own and pays through the shared save data.
    [HarmonyPatch]
    internal static class CosmeticSpawnPatch
    {
        private static readonly Type[] Spawners =
        {
            typeof(EnemyBruteBoss), typeof(EnemyWolfBoss), typeof(EnemyYngyaBoss), typeof(LambTownExecutionerQuestManager)
        };

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type spawner in Spawners)
            {
                foreach (MethodBase method in NativeScan.MethodsUsing(spawner, NativeScan.SpawnsItem)) yield return method;
            }
        }

        private static void Prefix(out bool __state)
        {
            LootSyncService sync = Plugin.Runtime?.LootSync;
            __state = sync != null;
            sync?.BeginCosmeticSpawn();
        }

        private static void Finalizer(bool __state)
        {
            if (__state) Plugin.Runtime.LootSync.EndCosmeticSpawn();
        }
    }

    [HarmonyPatch]
    internal static class RelicLootPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() => NativeScan.MethodsUsing(typeof(PlayerRelic), NativeScan.SpawnsItem);

        private static void Prefix(out bool __state)
        {
            LootSyncService sync = Plugin.Runtime?.LootSync;
            __state = sync != null;
            sync?.BeginRelicLoot();
        }

        private static void Finalizer(bool __state)
        {
            if (__state) Plugin.Runtime.LootSync.EndRelicLoot();
        }
    }

    // DeathForLife picks its victim half a second later, inside a callback.
    [HarmonyPatch]
    internal static class RelicSacrificePatch
    {
        internal static bool HostDecides { get; private set; }

        private static IEnumerable<MethodBase> TargetMethods() => NativeScan.MethodsUsing(typeof(PlayerRelic), NativeScan.KillsFollower, nestedOnly: true);

        private static void Prefix() => HostDecides = Plugin.Runtime?.LootSync?.HostKillsRelicFollower == true;

        private static void Finalizer() => HostDecides = false;
    }

    // ---------------- INTERACTIONS ----------------

    [HarmonyPatch]
    internal static class LootInteractPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (Type type in LootNative.OneShots.Keys) yield return Interact(type);
            foreach (Type type in LootNative.Gambles) yield return Interact(type);
            yield return Interact(typeof(Interaction_BuyItem));
        }

        private static MethodBase Interact(Type type) => AccessTools.DeclaredMethod(type, nameof(Interaction.OnInteract), new[] { typeof(StateMachine) });

        private static bool Prefix(Interaction __instance, StateMachine state) => Plugin.Runtime?.LootSync?.BeforeInteract(__instance, state) ?? true;
    }

    // ---------------- SHARED DICE ----------------

    [HarmonyPatch]
    internal static class SharedRollPatch
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(SingleChoiceRewardOption), "Start");
            yield return AccessTools.DeclaredMethod(typeof(shopKeeperManager), "Start");
            yield return AccessTools.DeclaredMethod(typeof(Interaction_BuyItem), nameof(Interaction_BuyItem.OnEnableInteraction));
            yield return AccessTools.DeclaredMethod(typeof(Interaction_GambleStatue), "Start");
            yield return AccessTools.DeclaredMethod(typeof(spiderShop), "Start");
            yield return AccessTools.DeclaredMethod(typeof(Interaction_FollowerInSpiderWeb), "Start");
            yield return AccessTools.DeclaredMethod(typeof(Interaction_FollowerInSpiderWebDailyShop), "CreateNewFollower");
            yield return AccessTools.DeclaredMethod(typeof(AnimalMarketplaceManager), "Awake");
            yield return AccessTools.DeclaredMethod(typeof(RelicPickUp), "Start");
            yield return AccessTools.DeclaredMethod(typeof(Interaction_Chest), "SetTypeOfChest");
        }

        private static void Prefix(Component __instance, MethodBase __originalMethod, out LootSyncService.Roll __state) =>
            __state = Plugin.Runtime?.LootSync?.BeginRoll(__instance, __originalMethod.Name) ?? default;

        private static void Finalizer(LootSyncService.Roll __state) => Plugin.Runtime?.LootSync?.EndRoll(__state);
    }

    // The captive's discount is rolled one frame after Start.
    [HarmonyPatch]
    internal static class CaptiveSaleRollPatch
    {
        private static MethodBase TargetMethod() =>
            AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(Interaction_FollowerInSpiderWeb), "CheckSaleRoutine"));

        private static void Prefix(object __instance, out LootSyncService.Roll __state)
        {
            Component owner = Traverse.Create(__instance).Field("<>4__this").GetValue<Component>();
            __state = owner == null ? default : Plugin.Runtime?.LootSync?.BeginRoll(owner, "Sale") ?? default;
        }

        private static void Finalizer(LootSyncService.Roll __state) => Plugin.Runtime?.LootSync?.EndRoll(__state);
    }

    // Runs with every label, so the dice are only fixed for the one call that throws them.
    [HarmonyPatch(typeof(Interaction_BuyItem), nameof(Interaction_BuyItem.GetCost))]
    internal static class DiscountRollPatch
    {
        private static void Prefix(Interaction_BuyItem __instance, out LootSyncService.Roll __state) =>
            __state = LootNative.IsRollingDiscount(__instance)
                ? Plugin.Runtime?.LootSync?.BeginRoll(__instance, "Discount") ?? default
                : default;

        private static void Finalizer(LootSyncService.Roll __state) => Plugin.Runtime?.LootSync?.EndRoll(__state);
    }

    // Every frame, but only the one that clears the room decides whether somebody hides in the chest.
    [HarmonyPatch(typeof(Interaction_Chest), "Update")]
    internal static class ChestRollPatch
    {
        private static void Prefix(Interaction_Chest __instance, out LootSyncService.Roll __state) =>
            __state = LootNative.IsAboutToReveal(__instance)
                ? Plugin.Runtime?.LootSync?.BeginRoll(__instance, "Hidden") ?? default
                : default;

        private static void Finalizer(LootSyncService.Roll __state) => Plugin.Runtime?.LootSync?.EndRoll(__state);
    }

    // ---------------- BOOKKEEPING THE HOST DOES FOR BOTH ----------------

    [HarmonyPatch]
    internal static class ChestSaveDataPatch
    {
        private static IEnumerable<MethodBase> TargetMethods() =>
            NativeScan.MethodsUsing(typeof(Interaction_Chest), NativeScan.WritesSaveData, nestedOnly: true);

        private static void Prefix(out IDisposable __state) => __state = Plugin.Runtime?.CultState?.Quiet();

        private static void Finalizer(IDisposable __state) => __state?.Dispose();
    }

    // Loss of the bag, challenge XP and god tears are counted by both screens; the client's sums are thrown away.
    [HarmonyPatch]
    internal static class RunResultsPatch
    {
        private static int _depth;

        internal static bool IsReplaying => _depth > 0;

        private static IEnumerable<MethodBase> TargetMethods()
        {
            Type screen = typeof(UIDeathScreenOverlayController);
            yield return AccessTools.DeclaredMethod(screen, nameof(UIDeathScreenOverlayController.Show),
                new[] { typeof(UIDeathScreenOverlayController.Results), typeof(int), typeof(bool) });
            foreach (string routine in new[] { "DoShowAnimation", "DoHide", "UpdateSandboxXpBarRoutine", "CheckXP", "ShowPenaltyRoutine" })
            {
                yield return AccessTools.EnumeratorMoveNext(AccessTools.DeclaredMethod(screen, routine));
            }
        }

        private static void Prefix(out IDisposable __state)
        {
            __state = Plugin.Runtime?.CultState?.Quiet();
            if (__state != null) _depth++;
        }

        private static void Finalizer(IDisposable __state)
        {
            if (__state == null) return;
            _depth--;
            __state.Dispose();
        }
    }
}
