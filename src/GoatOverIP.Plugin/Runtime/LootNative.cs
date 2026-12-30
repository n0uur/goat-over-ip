using System;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.Tarot;
using MMBiomeGeneration;
using MMRoomGeneration;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    /// <summary>Access to the non-public members of pickups, chests, shops and relics the loot sync needs.</summary>
    internal static class LootNative
    {
        // The only item prefab loaded by address that is a pickup and not a structure.
        private const string SkullPrefab = "Assets/Prefabs/Structures/Buildings/Webber Skull.prefab";
        private const string SkullName = "Webber Skull";

        private static readonly AccessTools.FieldRef<ObjectPool, Dictionary<string, GameObject>> ResourcePrefabs =
            AccessTools.FieldRefAccess<ObjectPool, Dictionary<string, GameObject>>("loadedFromResources");
        private static readonly AccessTools.FieldRef<PickUp, float> PickUpAngle = AccessTools.FieldRefAccess<PickUp, float>("FacingAngle");
        private static readonly AccessTools.FieldRef<BlackSoul, float> SoulAngle = AccessTools.FieldRefAccess<BlackSoul, float>("Angle");
        private static readonly AccessTools.FieldRef<Interaction_BrokenWeapon, EquipmentType> BrokenWeapon =
            AccessTools.FieldRefAccess<Interaction_BrokenWeapon, EquipmentType>("weaponType");
        private static readonly Dictionary<GameObject, string> PathByPrefab = new Dictionary<GameObject, string>();

        // ---------------- PLACES ----------------

        internal static LootPlace Describe(Component item)
        {
            GenerateRoom room = item.GetComponentInParent<GenerateRoom>();
            Vector3 position = item.transform.position;
            return new LootPlace
            {
                Type = item.GetType().Name,
                Path = WeaponNative.DescribePath(item.transform, room != null ? room.transform : null),
                X = position.x,
                Y = position.y
            };
        }

        /// <summary>Unlike the names in a LootPlace this tells identical siblings apart, for dice that must match per object.</summary>
        internal static string UniquePath(Component item)
        {
            GenerateRoom room = item.GetComponentInParent<GenerateRoom>();
            Transform root = room != null ? room.transform : null;
            string path = string.Empty;
            for (Transform t = item.transform; t != null && t != root; t = t.parent) path = t.GetSiblingIndex() + "." + t.name + "/" + path;
            return path.Replace("(Clone)", string.Empty);
        }

        // ---------------- ITEMS ----------------

        /// <summary>The path another game can spawn this object from, or null when only this game can have it.</summary>
        internal static string PrefabPath(GameObject obj)
        {
            ObjectPool pool = ObjectPool.instance;
            if (!pool.spawnedObjects.TryGetValue(obj, out GameObject prefab) || prefab == null) return null;
            if (PathByPrefab.TryGetValue(prefab, out string path)) return path;
            foreach (KeyValuePair<string, GameObject> pair in ResourcePrefabs(pool))
            {
                if (pair.Value != prefab) continue;
                path = pair.Key;
                break;
            }
            if (path == null && prefab.name == SkullName) path = SkullPrefab;
            PathByPrefab[prefab] = path;
            return path;
        }

        internal static Transform ItemParent()
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            if (biome != null && biome.CurrentRoom != null && biome.CurrentRoom.GameObject != null) return biome.CurrentRoom.GameObject.transform;
            GameObject layer = GameObject.FindGameObjectWithTag("Unit Layer");
            return layer != null ? layer.transform : null;
        }

        internal static bool Spawn(in LootItem item, Action<GameObject> spawned)
        {
            Transform parent = ItemParent();
            if (parent == null) return false;
            Vector3 position = new Vector3(item.X, item.Y, item.Z);
            if (item.IsSoul)
            {
                BlackSoul soul = BiomeConstants.Instance.SpawnBlackSouls(position, parent, item.Angle, item.Has(LootFlags.Simulated));
                soul.SetAngle(item.Angle, new Vector2(item.Speed, item.Speed));
                soul.GiveXP = item.Has(LootFlags.GiveXp);
                soul.Delta = item.Quantity;
                soul.magnetiseDistance = item.MagnetDistance;
                spawned(soul.gameObject);
                return true;
            }
            // A path from the wire must not make the pool load something that is not an item.
            bool addressable = item.Prefab == SkullPrefab;
            if (!addressable && !item.Prefab.StartsWith("Prefabs/Resources/", StringComparison.Ordinal)) return false;
            ObjectPool.Spawn(item.Prefab, position, Quaternion.identity, parent, spawned, addressable);
            return true;
        }

        internal static LootItem Read(int id, BlackSoul soul)
        {
            Vector3 position = soul.transform.position;
            LootFlags flags = LootFlags.Soul;
            if (soul.GiveXP) flags |= LootFlags.GiveXp;
            if (soul.Simulated) flags |= LootFlags.Simulated;
            return new LootItem
            {
                Id = id,
                Flags = flags,
                Quantity = soul.Delta,
                X = position.x,
                Y = position.y,
                Z = position.z,
                Speed = soul.Speed,
                Angle = SoulAngle(soul),
                MagnetDistance = soul.magnetiseDistance
            };
        }

        internal static LootItem Read(int id, string prefab, PickUp body, Interaction interaction, bool fliesToPlayer)
        {
            Vector3 position = body.transform.position;
            LootFlags flags = LootFlags.None;
            if (body.MagnetToPlayer) flags |= LootFlags.MagnetToPlayer;
            if (body.CanStopFollowingPlayer) flags |= LootFlags.CanStopFollowing;
            if (body.AddToInventory) flags |= LootFlags.AddToInventory;
            if (body.DisableSeperation) flags |= LootFlags.DisableSeparation;
            if (!body.enabled) flags |= LootFlags.BodyDisabled;
            if (fliesToPlayer) flags |= LootFlags.FliesToPlayer;
            if (interaction != null)
            {
                flags |= LootFlags.HasInteraction;
                if (interaction.AutomaticallyInteract) flags |= LootFlags.AutoInteract;
            }
            LootItem item = new LootItem
            {
                Id = id,
                Flags = flags,
                Prefab = prefab,
                Type = (int)body.type,
                Quantity = body.Quantity,
                X = position.x,
                Y = position.y,
                Z = position.z,
                Speed = body.Speed,
                Angle = PickUpAngle(body),
                MagnetDistance = body.MagnetDistance
            };
            ReadExtras(interaction, ref item);
            return item;
        }

        private static void ReadExtras(Interaction interaction, ref LootItem item)
        {
            switch (interaction)
            {
                case FoundItemPickUp found:
                    item.Text = found.SkinToForce;
                    item.Extras = new[]
                    {
                        (int)found.clothingType, (int)found.DecorationType, (int)found.Location, (int)found.TypeOfRelic,
                        found.GiveRecruit ? 1 : 0, found.FollowerSkinForceSelection ? 1 : 0,
                        (int)found.TypeOfWeapon, (int)found.TypeOfCurse, found.WeaponLevel, found.DurabilityLevel
                    };
                    break;
                case RelicPickUp relic when relic.RelicData != null:
                    item.Extras = new[] { (int)relic.RelicData.RelicType };
                    break;
                case Interaction_TarotCard card:
                    item.Extras = new[] { (int)card.CardOverride, card.ForceAllow ? 1 : 0 };
                    break;
                case Interaction_BrokenWeapon broken:
                    item.Extras = new[] { (int)BrokenWeapon(broken) };
                    break;
                case LoreStone lore when lore.forceLore:
                    item.Extras = new[] { lore.forcedLore };
                    break;
            }
        }

        /// <summary>Gives a freshly spawned copy everything its native spawner configured on the original.</summary>
        internal static void Configure(PickUp body, Interaction interaction, in LootItem item)
        {
            body.type = (InventoryItem.ITEM_TYPE)item.Type;
            body.Quantity = item.Quantity;
            body.SetIgnoreBoundsCheck();
            body.SetInitialSpeedAndDiraction(item.Speed, item.Angle);
            body.MagnetDistance = item.MagnetDistance;
            body.MagnetToPlayer = item.Has(LootFlags.MagnetToPlayer);
            body.CanStopFollowingPlayer = item.Has(LootFlags.CanStopFollowing);
            body.AddToInventory = item.Has(LootFlags.AddToInventory);
            body.DisableSeperation = item.Has(LootFlags.DisableSeparation);
            // The owner's copy decides when an item left lying around ends up in the resource chest.
            body.AddToChestIfNotCollected = false;
            if (interaction != null)
            {
                interaction.AutomaticallyInteract = item.Has(LootFlags.AutoInteract);
                WriteExtras(interaction, item);
                if (item.Has(LootFlags.FliesToPlayer)) FlyToPlayer(interaction);
            }
            if (!item.Has(LootFlags.BodyDisabled)) return;
            // The spawner animates the item into its own player's hands. Only the first doctrine stone lies still for anyone.
            body.enabled = false;
            if (interaction != null && !(interaction is Interaction_DoctrineStone)) interaction.enabled = false;
        }

        private static void WriteExtras(Interaction interaction, in LootItem item)
        {
            int[] extras = item.Extras;
            if (extras == null) return;
            switch (interaction)
            {
                case FoundItemPickUp found when extras.Length >= 10:
                    found.SkinToForce = item.Text;
                    found.clothingType = (FollowerClothingType)extras[0];
                    found.DecorationType = (StructureBrain.TYPES)extras[1];
                    found.Location = (FollowerLocation)extras[2];
                    found.TypeOfRelic = (RelicType)extras[3];
                    found.GiveRecruit = extras[4] != 0;
                    found.FollowerSkinForceSelection = extras[5] != 0;
                    found.TypeOfWeapon = (EquipmentType)extras[6];
                    found.TypeOfCurse = (EquipmentType)extras[7];
                    found.StartingCurse = (EquipmentType)extras[7];
                    found.WeaponLevel = extras[8];
                    found.DurabilityLevel = extras[9];
                    // Keeps the native Start from rolling another weapon over it.
                    found.SpawnedOldCard = true;
                    break;
                case RelicPickUp relic when extras.Length >= 1:
                    RelicData data = EquipmentManager.GetRelicData((RelicType)extras[0]);
                    if (data != null) relic.Configure(data);
                    break;
                case Interaction_TarotCard card when extras.Length >= 2:
                    card.CardOverride = (TarotCards.Card)extras[0];
                    card.ForceAllow = extras[1] != 0;
                    break;
                case Interaction_BrokenWeapon broken when extras.Length >= 1:
                    broken.SetWeapon((EquipmentType)extras[0]);
                    broken.SetWeaponVisual();
                    break;
                case LoreStone lore when extras.Length >= 1:
                    lore.SetLore(extras[0]);
                    break;
            }
        }

        internal static void FlyToPlayer(Interaction interaction)
        {
            if (interaction is FoundItemPickUp found) found.MagnetToPlayer();
            else if (interaction is Interaction_DoctrineStone stone) stone.MagnetToPlayer();
        }

        // ---------------- SINGLE-USE PLACES ----------------

        /// <summary>One native interaction whose reward exists once.</summary>
        internal sealed class OneShot
        {
            /// <summary>False when the native call will only refuse, e.g. a heart at full health. It then runs without asking anybody.</summary>
            public Func<Interaction, PlayerFarming, bool> WillConsume = (item, player) => item.Interactable;
            /// <summary>Brings the partner's copy to the state the native call leaves behind, without a second reward.</summary>
            public Action<Interaction> Retire = Remove;
        }

        private static readonly Action<Interaction> SwitchOff = item =>
        {
            item.Interactable = false;
            item.HasChanged = true;
            item.enabled = false;
        };

        private static void Remove(Interaction item)
        {
            BiomeConstants.Instance.EmitPickUpVFX(item.transform.position);
            UnityEngine.Object.Destroy(item.gameObject);
        }

        private static readonly Func<Interaction_RedHeart, HealthPlayer, bool> IsFullHealth =
            AccessTools.MethodDelegate<Func<Interaction_RedHeart, HealthPlayer, bool>>(AccessTools.Method(typeof(Interaction_RedHeart), "IsPlayerFullHealth"));
        private static readonly Func<Interaction_FollowerInSpiderWeb, int> CaptiveCost =
            AccessTools.MethodDelegate<Func<Interaction_FollowerInSpiderWeb, int>>(AccessTools.Method(typeof(Interaction_FollowerInSpiderWeb), "GetCost"));
        private static readonly AccessTools.FieldRef<Interaction_HealingStatue, bool> StatueUsed =
            AccessTools.FieldRefAccess<Interaction_HealingStatue, bool>("Activated");
        private static readonly AccessTools.FieldRef<Interaction_HealingStatue, bool> StatueFire =
            AccessTools.FieldRefAccess<Interaction_HealingStatue, bool>("healingFire");
        private static readonly AccessTools.FieldRef<Interaction_HealingStatue, bool> StatueIce =
            AccessTools.FieldRefAccess<Interaction_HealingStatue, bool>("healingIce");
        private static readonly AccessTools.FieldRef<LoreStone, bool> LoreUsed = AccessTools.FieldRefAccess<LoreStone, bool>("Activated");
        private static readonly AccessTools.FieldRef<Interaction_ChestBossRoom, Interaction_ChestBossRoom.State> BossChestState =
            AccessTools.FieldRefAccess<Interaction_ChestBossRoom, Interaction_ChestBossRoom.State>("MyState");
        private static readonly AccessTools.FieldRef<SingleChoiceRewardOption, Interaction_PickUpLoot> ChoiceItem =
            AccessTools.FieldRefAccess<SingleChoiceRewardOption, Interaction_PickUpLoot>("interaction");
        private static readonly Action<SingleChoiceRewardOption, StateMachine> ChoiceMade =
            AccessTools.MethodDelegate<Action<SingleChoiceRewardOption, StateMachine>>(AccessTools.Method(typeof(SingleChoiceRewardOption), "OnInteraction"));

        internal static readonly Dictionary<Type, OneShot> OneShots = new Dictionary<Type, OneShot>
        {
            [typeof(Interaction_RedHeart)] = new OneShot
            {
                WillConsume = (item, player) => !IsFullHealth((Interaction_RedHeart)item, player.health)
            },
            [typeof(Interaction_BlueHeart)] = new OneShot(),
            [typeof(Interaction_BlackHeart)] = new OneShot(),
            [typeof(Interaction_FireHeart)] = new OneShot(),
            [typeof(Interaction_IceHeart)] = new OneShot(),
            [typeof(FoundItemPickUp)] = new OneShot(),
            [typeof(Interaction_KeyPiece)] = new OneShot(),
            [typeof(Interaction_KeyPieceDungeon)] = new OneShot(),
            [typeof(Interaction_DoctrineStone)] = new OneShot(),
            [typeof(LoreStone)] = new OneShot { WillConsume = (item, player) => !LoreUsed((LoreStone)item) },
            [typeof(Interaction_DivineCrystal)] = new OneShot(),
            [typeof(Interaction_SpecialWool)] = new OneShot(),
            [typeof(BeholderEye)] = new OneShot(),
            [typeof(RelicPickUp)] = new OneShot(),
            [typeof(Interaction_TarotCard)] = new OneShot { WillConsume = (item, player) => !((Interaction_TarotCard)item).Activated },
            [typeof(Interaction_TarotCardUnlock)] = new OneShot { WillConsume = (item, player) => !((Interaction_TarotCardUnlock)item).Activated },
            [typeof(Interaction_BrokenWeapon)] = new OneShot(),
            [typeof(Interaction_MonsterHeartPickUp)] = new OneShot(),
            [typeof(Interaction_FlockadePiece)] = new OneShot(),
            [typeof(Interaction_FlockadeMultiplePieces)] = new OneShot(),
            [typeof(Interaction_EventGift)] = new OneShot(),
            [typeof(Interaction_SmashIce)] = new OneShot(),
            [typeof(Interaction_PermanentHeart)] = new OneShot
            {
                // Vanilla raises every player's health with one heart; the stored bonus arrives with the shared save data.
                Retire = item =>
                {
                    HealthPlayer health = Plugin.Runtime.RemotePlayers.LocalPlayer.health;
                    health.totalHP++;
                    health.HP = health.totalHP;
                    Remove(item);
                }
            },
            [typeof(Interaction_DungeonKey)] = new OneShot
            {
                Retire = item =>
                {
                    if (BiomeGenerator.Instance != null) BiomeGenerator.Instance.HasKey = true;
                    Remove(item);
                }
            },
            [typeof(Interaction_Chest)] = new OneShot
            {
                WillConsume = (item, player) => ((Interaction_Chest)item).MyState == Interaction_Chest.State.Closed,
                // The native call spawns the contents on the host and phantoms on the client, whoever opened it.
                Retire = item => item.OnInteract(Plugin.Runtime.RemotePlayers.LocalPlayer.state)
            },
            [typeof(Interaction_ChestBossRoom)] = new OneShot
            {
                WillConsume = (item, player) => BossChestState((Interaction_ChestBossRoom)item) == Interaction_ChestBossRoom.State.Closed,
                Retire = item =>
                {
                    Interaction_ChestBossRoom chest = (Interaction_ChestBossRoom)item;
                    chest.Spine.gameObject.SetActive(true);
                    chest.Spine.AnimationState.SetAnimation(0, "open", false);
                    chest.Spine.AnimationState.AddAnimation(0, "opened", true, 0f);
                    BossChestState(chest) = Interaction_ChestBossRoom.State.Open;
                    chest.HasChanged = true;
                }
            },
            [typeof(Interaction_PickUpLoot)] = new OneShot { Retire = RetireChoice },
            [typeof(Interaction_Tarot)] = new OneShot
            {
                WillConsume = (item, player) => !((Interaction_Tarot)item).Activated,
                Retire = item =>
                {
                    Interaction_Tarot table = (Interaction_Tarot)item;
                    table.Activated = true;
                    table.simpleBarkBeforeCard.Close();
                    table.simpleBarkBeforeCard.enabled = false;
                    if (table.tarotcards != null) table.tarotcards.SetActive(false);
                    table.simpleBarkAfterCard.enabled = true;
                    table.HasChanged = true;
                }
            },
            [typeof(Interaction_HealingStatue)] = new OneShot
            {
                WillConsume = (item, player) =>
                    StatueFire((Interaction_HealingStatue)item) || StatueIce((Interaction_HealingStatue)item)
                    || player.health.HP < player.health.totalHP || player.health.SpiritHearts < player.health.TotalSpiritHearts,
                Retire = item =>
                {
                    StatueUsed((Interaction_HealingStatue)item) = true;
                    item.Interactable = false;
                    item.HasChanged = true;
                }
            },
            [typeof(Interaction_FollowerInSpiderWeb)] = new OneShot
            {
                WillConsume = (item, player) => CanPay(CaptiveCost((Interaction_FollowerInSpiderWeb)item)),
                Retire = item =>
                {
                    Interaction_FollowerInSpiderWeb captive = (Interaction_FollowerInSpiderWeb)item;
                    if (captive.normalBark != null) captive.normalBark.SetActive(false);
                    captive.gameObject.SetActive(false);
                }
            },
            [typeof(Interaction_FollowerInSpiderWebDailyShop)] = new OneShot
            {
                WillConsume = (item, player) => CanPay(((Interaction_FollowerInSpiderWebDailyShop)item).Cost),
                Retire = item => item.gameObject.SetActive(false)
            },
            [typeof(Interaction_DigGrave)] = new OneShot { Retire = SwitchOff },
            [typeof(Interaction_FakeHidingSpot)] = new OneShot { Retire = SwitchOff },
            [typeof(Interaction_BloodSacrafice)] = new OneShot { Retire = SwitchOff },
            [typeof(Interaction_DungeonChallenge)] = new OneShot { Retire = SwitchOff },
            [typeof(Interaction_RelicFish)] = new OneShot { Retire = SwitchOff },
            [typeof(Interaction_LegendarySword)] = new OneShot { Retire = item => item.gameObject.SetActive(false) }
        };

        /// <summary>Statues that can be paid several times: their counters are shared instead.</summary>
        internal static readonly Type[] Gambles =
        {
            typeof(Interaction_CoinGamble), typeof(Interaction_GambleStatue), typeof(Interaction_EntranceShrine)
        };

        private static bool CanPay(int coins) => Inventory.GetItemQuantity(InventoryItem.ITEM_TYPE.BLACK_GOLD) >= coins;

        /// <summary>What a claim costs, so the host can judge it against the purse. Zero for free rewards.</summary>
        internal static int Price(Interaction item)
        {
            if (item is Interaction_FollowerInSpiderWeb captive) return CaptiveCost(captive);
            if (item is Interaction_FollowerInSpiderWebDailyShop daily) return daily.Cost;
            return 0;
        }

        // Choosing one reward hides the others and runs whatever the room attached to the choice, e.g. opening the doors.
        private static void RetireChoice(Interaction item)
        {
            foreach (SingleChoiceRewardOption option in UnityEngine.Object.FindObjectsOfType<SingleChoiceRewardOption>())
            {
                if (ChoiceItem(option) != item) continue;
                ChoiceMade(option, Plugin.Runtime.RemotePlayers.RemotePlayer.state);
                break;
            }
            item.enabled = false;
        }

        // ---------------- GAMBLING ----------------

        private static readonly AccessTools.FieldRef<Interaction_CoinGamble, int> CoinRolls = AccessTools.FieldRefAccess<Interaction_CoinGamble, int>("rolls");
        private static readonly AccessTools.FieldRef<Interaction_CoinGamble, float> CoinMultiplier =
            AccessTools.FieldRefAccess<Interaction_CoinGamble, float>("costMultiplier");
        private static readonly AccessTools.FieldRef<Interaction_GambleStatue, bool> StatueBusy =
            AccessTools.FieldRefAccess<Interaction_GambleStatue, bool>("Activating");
        private static readonly AccessTools.FieldRef<Interaction_EntranceShrine, int> ShrineSouls =
            AccessTools.FieldRefAccess<Interaction_EntranceShrine, int>("SoulCount");
        private static readonly Action<Interaction_EntranceShrine> UpdateShrineBar =
            AccessTools.MethodDelegate<Action<Interaction_EntranceShrine>>(AccessTools.Method(typeof(Interaction_EntranceShrine), "UpdateBar"));

        internal static GambleState ReadGamble(Interaction item)
        {
            switch (item)
            {
                case Interaction_CoinGamble coins:
                    return new GambleState { Count = CoinRolls(coins), Multiplier = CoinMultiplier(coins), Flag = coins.Interactable };
                case Interaction_GambleStatue statue:
                    return new GambleState { Count = statue.Cost, Flag = StatueBusy(statue) };
                default:
                    return new GambleState { Count = ShrineSouls((Interaction_EntranceShrine)item), Flag = item.Interactable };
            }
        }

        internal static void WriteGamble(Interaction item, GambleState state)
        {
            switch (item)
            {
                case Interaction_CoinGamble coins:
                    CoinRolls(coins) = state.Count;
                    CoinMultiplier(coins) = state.Multiplier;
                    coins.Interactable = state.Flag;
                    break;
                case Interaction_GambleStatue statue:
                    statue.Cost = state.Count;
                    StatueBusy(statue) = state.Flag;
                    break;
                case Interaction_EntranceShrine shrine:
                    shrine.Interactable = state.Flag;
                    SetShrineSouls(shrine, state.Count);
                    break;
            }
            item.HasChanged = true;
        }

        internal static void SetShrineSouls(Interaction_EntranceShrine shrine, int souls)
        {
            ShrineSouls(shrine) = souls;
            UpdateShrineBar(shrine);
        }

        // ---------------- CHESTS ----------------

        private static readonly AccessTools.FieldRef<Interaction_Chest, bool> ChestGiven = AccessTools.FieldRefAccess<Interaction_Chest, bool>("givenReward");
        private static readonly AccessTools.FieldRef<Interaction_Chest, bool> ChestRoomDone = AccessTools.FieldRefAccess<Interaction_Chest, bool>("_roomCompleted");
        private static readonly AccessTools.FieldRef<Interaction_Chest, RewardsItem.ChestRewards> ChestReward =
            AccessTools.FieldRefAccess<Interaction_Chest, RewardsItem.ChestRewards>("pickedReward");
        private static readonly Action<Interaction_Chest, Interaction_Chest.State> SetChestState =
            AccessTools.MethodDelegate<Action<Interaction_Chest, Interaction_Chest.State>>(
                AccessTools.PropertySetter(typeof(Interaction_Chest), nameof(Interaction_Chest.MyState)));

        internal static bool IsRevealed(Interaction_Chest chest) => ChestGiven(chest) && chest.MyState == Interaction_Chest.State.Open;

        internal static bool IsRevealing(Interaction_Chest chest) => ChestGiven(chest);

        /// <summary>The frame in which a cleared room rolls whether a follower climbs out of its chest.</summary>
        internal static bool IsAboutToReveal(Interaction_Chest chest) =>
            !chest.BossChest && !ChestRoomDone(chest) && chest.MyState == Interaction_Chest.State.Hidden
            && chest.Enemies.Count > 0 && chest.DeathCount >= chest.Enemies.Count;

        internal static ChestContent ReadContent(Interaction_Chest chest)
        {
            BiomeGenerator biome = BiomeGenerator.Instance;
            if (!chest.BlockWeapons && biome != null && biome.CurrentRoom.HasWeapon && !biome.OnboardingDungeon5) return ChestContent.Weapons;
            return chest.Spine.gameObject.activeSelf ? ChestContent.Reward : ChestContent.Relic;
        }

        internal static int ReadReward(Interaction_Chest chest) => (int)ChestReward(chest);

        internal static void WriteReward(Interaction_Chest chest, int reward) => ChestReward(chest) = (RewardsItem.ChestRewards)reward;

        internal static void ShowOpened(Interaction_Chest chest)
        {
            ChestGiven(chest) = true;
            SetChestState(chest, Interaction_Chest.State.Open);
            chest.Shadow.SetActive(true);
            chest.Spine.AnimationState.SetAnimation(0, "opened", true);
        }

        /// <summary>The relic branch of Interaction_Chest.Reveal without its dice. The podium shows the relic WeaponSync announces.</summary>
        internal static void RevealRelic(Interaction_Chest chest)
        {
            ChestGiven(chest) = true;
            chest.RevealedGiveReward = true;
            UnityEngine.Object.Instantiate(chest.WeaponPodiumPrefab, chest.transform.position, Quaternion.identity, chest.transform.parent)
                .GetComponent<Interaction_WeaponChoiceChest>().Type = Interaction_WeaponSelectionPodium.Types.Relic;
            BiomeGenerator.Instance.HasSpawnedRelic = true;
            Interaction_Chest.OnChestRevealed?.Invoke();
            SetChestState(chest, Interaction_Chest.State.Open);
            chest.Spine.gameObject.SetActive(false);
        }

        // ---------------- SHOPS ----------------

        private static readonly AccessTools.FieldRef<Interaction_BuyItem, int> SaleRoll =
            AccessTools.FieldRefAccess<Interaction_BuyItem, int>("randomChanceOfSale");

        /// <summary>The next GetCost decides how large this item's discount is.</summary>
        internal static bool IsRollingDiscount(Interaction_BuyItem item) =>
            !item.CreatedDiscount && !item.DoublePrice && SaleRoll(item) <= item.chanceOfSale;

        internal static ShopSlotState ReadSlot(GameObject slot)
        {
            Interaction_BuyItem item = slot != null ? slot.GetComponent<Interaction_BuyItem>() : null;
            if (item == null || !slot.activeSelf || item.Activated || item.itemForSale == null) return default;
            BuyEntry entry = item.itemForSale;
            // Asking for the price is what rolls a pending discount.
            bool onSale = item.GetCost() != entry.itemCost && !item.DoublePrice;
            return new ShopSlotState
            {
                ForSale = true,
                Decoration = entry.Decoration,
                TarotCard = entry.TarotCard,
                Card = (int)entry.Card,
                DecorationType = (int)entry.decorationToBuy,
                Item = (int)entry.itemToBuy,
                CostType = (int)entry.costType,
                Cost = entry.itemCost,
                Quantity = entry.quantity,
                OnSale = onSale,
                SaleTenths = onSale ? Mathf.RoundToInt(item.saleAmountFloat * 10f) : 0,
                DoublePrice = item.DoublePrice
            };
        }

        internal static void WriteSlot(GameObject slot, ShopSlotState state)
        {
            Interaction_BuyItem item = slot != null ? slot.GetComponent<Interaction_BuyItem>() : null;
            if (item == null) return;
            if (!state.ForSale)
            {
                if (item.itemForSale != null) item.itemForSale.Bought = true;
                DestroyClones(item);
                BiomeConstants.Instance.EmitPickUpVFX(slot.transform.position);
                item.AlreadyBought();
                return;
            }

            bool sameStack = item.itemForSale != null && (int)item.itemForSale.itemToBuy == state.Item && item.itemForSale.quantity == state.Quantity;
            item.itemForSale = new BuyEntry((InventoryItem.ITEM_TYPE)state.Item, (InventoryItem.ITEM_TYPE)state.CostType, state.Cost, state.Quantity)
            {
                Decoration = state.Decoration,
                TarotCard = state.TarotCard,
                Card = (TarotCards.Card)state.Card,
                decorationToBuy = (StructureBrain.TYPES)state.DecorationType
            };
            item.DoublePrice = state.DoublePrice;
            item.SaleIsOn = state.OnSale;
            item.SaleAmount = state.SaleTenths;
            item.saleAmountFloat = state.SaleTenths * 0.1f;
            // The seller already rolled for a discount.
            item.CreatedDiscount = true;
            item.chanceOfSale = -1;
            item.Activated = false;
            item.Interactable = true;
            slot.SetActive(true);
            if (state.Decoration)
            {
                item.GetDecoration();
            }
            else if (!state.TarotCard)
            {
                InventoryItemDisplay display = slot.GetComponent<InventoryItemDisplay>();
                if (display != null) display.SetImage((InventoryItem.ITEM_TYPE)state.Item);
                if (!sameStack)
                {
                    DestroyClones(item);
                    item.updateQuantity();
                }
            }
            item.HasChanged = true;
        }

        private static void DestroyClones(Interaction_BuyItem item)
        {
            if (item.clones == null) return;
            for (int i = 0; i < item.clones.Count; i++) if (item.clones[i] != null) UnityEngine.Object.Destroy(item.clones[i]);
            item.clones.Clear();
        }

        // ---------------- TAROT ----------------

        // Field-like event: only its backing field can be raised from outside the class.
        private static readonly FieldInfo TrinketAdded = AccessTools.Field(typeof(TrinketManager), "OnTrinketAdded");

        internal static void ReadCards(List<TarotCards.TarotCard> cards, List<LootCard> into)
        {
            into.Clear();
            for (int i = 0; i < cards.Count; i++) if (cards[i] != null) into.Add(new LootCard((int)cards[i].CardType, cards[i].UpgradeIndex));
        }

        /// <summary>
        /// Puts a card on the partner's avatar. Hearts, fervour and shields reach it through the health sync;
        /// only effects that create something in the world, or guard the whole party, have to happen here as well.
        /// </summary>
        internal static void ShowCard(PlayerFarming avatar, LootCard card, bool seenLive)
        {
            TarotCards.TarotCard native = new TarotCards.TarotCard((TarotCards.Card)card.Card, card.Upgrade);
            DataManager.Instance.PlayerRunTrinketsAdd(native, avatar);
            TrinketManager.AllTrinkets.Add(native);
            // An avatar that was just created only gets the hand back, not its ghosts a second time.
            if (seenLive) switch (native.CardType)
            {
                case TarotCards.Card.SummonGhost:
                case TarotCards.Card.MutatedSpawnRotDemons:
                case TarotCards.Card.TheDeal:
                    TarotCards.ApplyInstantEffects(native, avatar);
                    break;
            }
            (TrinketAdded.GetValue(null) as TrinketManager.TrinketUpdated)?.Invoke(native.CardType, avatar);
        }

        // ---------------- RELICS ----------------

        private static readonly Action<PlayerRelic, VFXObject, int> SpawnRelicEnemy =
            AccessTools.MethodDelegate<Action<PlayerRelic, VFXObject, int>>(AccessTools.Method(typeof(PlayerRelic), "SpawnEnemy"));

        private static readonly Action<PlayerRelic, VFXObject, int> SpawnRelicAlly =
            AccessTools.MethodDelegate<Action<PlayerRelic, VFXObject, int>>(AccessTools.Method(typeof(PlayerRelic), "SpawnFriendlyEnemy"));

        /// <summary>Second half of the enemy gamble, played on the partner's avatar the way the relic plays it.</summary>
        internal static void SpawnGambledEnemy(PlayerFarming avatar, bool friendly)
        {
            VFXSequence sequence = EquipmentManager.GetRelicData(RelicType.SpawnCombatFollower).VFXData
                .PlayNewSequence(avatar.transform, new[] { avatar.transform }, null, true);
            Action<PlayerRelic, VFXObject, int> spawn = friendly ? SpawnRelicAlly : SpawnRelicEnemy;
            sequence.OnImpact = (Action<VFXObject, int>)Delegate.Combine(sequence.OnImpact,
                new Action<VFXObject, int>((effect, slot) => spawn(avatar.playerRelic, effect, slot)));
        }

        /// <summary>Everything these relics change belongs to their user and reaches the partner through other channels.</summary>
        internal static bool IsPersonal(RelicType relic)
        {
            switch (relic)
            {
                case RelicType.IncreaseDamageForDuration:
                case RelicType.IncreaseDamageForDuration_Blessed:
                case RelicType.IncreaseDamageForDuration_Dammed:
                case RelicType.DestroyTarotGainBuff:
                case RelicType.DestroyTarotGainBuff_Blessed:
                case RelicType.DestroyTarotGainBuff_Dammed:
                case RelicType.FiftyFiftyGamble:
                case RelicType.FiftyFiftyGamble_Blessed:
                case RelicType.FiftyFiftyGamble_Dammed:
                case RelicType.EnemyFiftyFifty_Corrupted:
                case RelicType.HeartConversion_Blessed:
                case RelicType.HeartConversion_Dammed:
                case RelicType.RerollWeapon:
                case RelicType.RerollCurse:
                case RelicType.HealPerFollower:
                case RelicType.HealPerFollower_Blessed:
                case RelicType.HealPerFollower_Dammed:
                case RelicType.FillUpFervour:
                case RelicType.UnlimitedFervour:
                case RelicType.Frozen_Corrupted:
                case RelicType.CashForHearts_Corrupted:
                case RelicType.FervourForResources_Corrupted:
                case RelicType.FieryBlood:
                case RelicType.IceyBlood:
                case RelicType.LoadoutSwap_Coop:
                    return true;
                default:
                    return false;
            }
        }

        internal static bool IsWrapper(RelicType relic) =>
            relic == RelicType.UseRandomRelic || relic == RelicType.UseRandomRelic_Blessed || relic == RelicType.UseRandomRelic_Dammed;

        internal static void ShowRelicEffect(PlayerFarming avatar, RelicData relic)
        {
            if (relic.VFXData != null) relic.VFXData.PlayNewSequence(avatar.transform, new[] { avatar.transform });
            avatar.playerRelic.ConsumeRelic(relic.RelicType, false);
        }

        // ---------------- FIELDS OF PICKUPS THE PARTNER TOOK ----------------

        /// <summary>Pooled objects keep their settings, so whatever a fly-away changes is put back afterwards.</summary>
        internal struct PickUpSettings
        {
            private bool _magnet;
            private bool _collectable;

            public static PickUpSettings Of(PickUp body) => new PickUpSettings { _magnet = body.MagnetToPlayer, _collectable = body.CanBePickedUp };

            public void Restore(PickUp body)
            {
                body.MagnetToPlayer = _magnet;
                body.CanBePickedUp = _collectable;
                body.PlayerOverride = false;
                body.Player = null;
            }
        }
    }
}
