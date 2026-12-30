using System;
using System.Reflection;
using GoatOverIP.Core.Net;
using HarmonyLib;
using Lamb.UI;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    /// <summary>Access to the non-public podium, pickup and player equipment members the weapon sync needs.</summary>
    internal static class WeaponNative
    {
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, bool> ActivatedRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, bool>("activated");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, int> LevelRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, int>("WeaponLevel");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, bool> AllowRerollRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, bool>("AllowResummonWeapon");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, int> RerollCostRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, int>("ResummonCost");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, SpriteRenderer> LockedIconRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, SpriteRenderer>("LockedIcon");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, GameObject> BlessedRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, GameObject>("ps_relicsBlessed");
        private static readonly AccessTools.FieldRef<Interaction_WeaponSelectionPodium, GameObject> DammedRef =
            AccessTools.FieldRefAccess<Interaction_WeaponSelectionPodium, GameObject>("ps_relicsDammed");
        private static readonly AccessTools.FieldRef<PickUp, float> PickUpAngleRef =
            AccessTools.FieldRefAccess<PickUp, float>("FacingAngle");
        private static readonly AccessTools.FieldRef<PlayerRelic, PlayerFarming> RelicOwnerRef =
            AccessTools.FieldRefAccess<PlayerRelic, PlayerFarming>("playerFarming");

        private static readonly Action<Interaction_WeaponSelectionPodium, EquipmentType> SetEquipment =
            Setter<EquipmentType>(nameof(Interaction_WeaponSelectionPodium.TypeOfWeapon));
        private static readonly Action<Interaction_WeaponSelectionPodium, RelicType> SetRelic =
            Setter<RelicType>(nameof(Interaction_WeaponSelectionPodium.TypeOfRelic));
        private static readonly Action<Interaction_WeaponSelectionPodium> CheckWeaponLevel =
            AccessTools.MethodDelegate<Action<Interaction_WeaponSelectionPodium>>(
                AccessTools.Method(typeof(Interaction_WeaponSelectionPodium), "CheckWeaponLevel"));
        internal static readonly Action<Interaction_WeaponSelectionPodium> TryToOpenDoors =
            AccessTools.MethodDelegate<Action<Interaction_WeaponSelectionPodium>>(
                AccessTools.Method(typeof(Interaction_WeaponSelectionPodium), "TryToOpenDoors"));

        // Field-like event: only its backing field can be raised from outside the class.
        private static readonly FieldInfo RelicEquippedEvent = AccessTools.Field(typeof(PlayerRelic), "OnRelicEquipped");
        private static readonly FieldInfo GoopField = AccessTools.Field(typeof(Interaction_WeaponSelectionPodium), "AvailableGoop");

        private static Action<Interaction_WeaponSelectionPodium, T> Setter<T>(string property) =>
            AccessTools.MethodDelegate<Action<Interaction_WeaponSelectionPodium, T>>(
                AccessTools.PropertySetter(typeof(Interaction_WeaponSelectionPodium), property));

        // Both games build a room from the same prefabs, so names below the room root identify an object in it.
        internal static string DescribePath(Transform item, Transform root)
        {
            string path = item.name;
            for (Transform parent = item.parent; parent != null && parent != root; parent = parent.parent) path = parent.name + "/" + path;
            return path.Replace("(Clone)", string.Empty);
        }

        // ---------------- PODIUMS ----------------

        internal static bool IsActivated(Interaction_WeaponSelectionPodium podium) => ActivatedRef(podium);
        internal static bool CanReroll(Interaction_WeaponSelectionPodium podium) => AllowRerollRef(podium);
        internal static int RerollCost(Interaction_WeaponSelectionPodium podium) => RerollCostRef(podium);

        internal static bool HasOffer(Interaction_WeaponSelectionPodium podium) =>
            podium.Type == Interaction_WeaponSelectionPodium.Types.Relic
                ? podium.TypeOfRelic != RelicType.None
                : podium.TypeOfWeapon != EquipmentType.None && podium.Type != Interaction_WeaponSelectionPodium.Types.Random;

        internal static WeaponOffer ReadOffer(Interaction_WeaponSelectionPodium podium, int id, string path, Vector3 position)
        {
            bool relic = podium.Type == Interaction_WeaponSelectionPodium.Types.Relic;
            WeaponOfferStatus status = podium.podiumOff.activeSelf ? WeaponOfferStatus.Spent
                : ActivatedRef(podium) || podium.WeaponTaken ? WeaponOfferStatus.Busy
                : WeaponOfferStatus.Available;
            return new WeaponOffer
            {
                Id = id,
                Path = path,
                X = position.x,
                Y = position.y,
                Kind = (WeaponOfferKind)podium.Type,
                Item = relic ? (int)podium.TypeOfRelic : (int)podium.TypeOfWeapon,
                Level = relic ? 0 : LevelRef(podium),
                RelicCharged = podium.RelicStartCharged,
                Status = status,
                TakenBy = WeaponOffer.NotTaken,
                LambOnly = podium.LambOnly,
                GoatOnly = podium.GoatOnly,
                CanReroll = AllowRerollRef(podium)
            };
        }

        /// <summary>Shows the host's offer the way SetItem would have shown a locally rolled one.</summary>
        internal static void ShowOffer(Interaction_WeaponSelectionPodium podium, in WeaponOffer offer)
        {
            LockedIconRef(podium).gameObject.SetActive(false);
            podium.LambOnly = offer.LambOnly;
            podium.GoatOnly = offer.GoatOnly;
            podium.RelicStartCharged = offer.RelicCharged;
            AllowRerollRef(podium) = offer.CanReroll;
            LevelRef(podium) = offer.Level;

            if (offer.Kind == WeaponOfferKind.Relic)
            {
                RelicType relic = (RelicType)offer.Item;
                podium.ForceSetRelic(relic);
                SetRelic(podium, relic);
                string name = relic.ToString();
                if (BlessedRef(podium) != null) BlessedRef(podium).SetActive(name.Contains("Blessed"));
                if (DammedRef(podium) != null) DammedRef(podium).SetActive(name.Contains("Dammed"));
                podium.IconSpriteRenderer.sprite = EquipmentManager.GetRelicData(relic).Sprite;
                if (!DataManager.Instance.SpawnedRelicsThisRun.Contains(relic)) DataManager.Instance.SpawnedRelicsThisRun.Add(relic);
            }
            else
            {
                EquipmentType equipment = (EquipmentType)offer.Item;
                podium.Type = (Interaction_WeaponSelectionPodium.Types)offer.Kind;
                podium.IconSpriteRenderer.material = offer.Kind == WeaponOfferKind.Curse ? podium.CurseMaterial : podium.WeaponMaterial;
                SetEquipment(podium, equipment);
                podium.IconSpriteRenderer.sprite = EquipmentManager.GetEquipmentData(equipment).WorldSprite;
            }

            podium.IconSpriteRenderer.enabled = offer.IsOpen;
            CheckWeaponLevel(podium);
            podium.HasChanged = true;
        }

        internal static void ShowReroll(Interaction_WeaponSelectionPodium podium)
        {
            GameObject vfx = podium.Type == Interaction_WeaponSelectionPodium.Types.Curse ? podium.VFXRerollCurse : podium.VFXRerollWeapon;
            if (vfx != null) vfx.SetActive(true);
        }

        /// <summary>End state of a used podium, without anyone receiving its item.</summary>
        internal static void ShowSpent(Interaction_WeaponSelectionPodium podium)
        {
            ActivatedRef(podium) = true;
            podium.SetWeaponInactive();
            podium.weaponBetterIcon.enabled = false;
            if (BlessedRef(podium) != null) BlessedRef(podium).SetActive(false);
            if (DammedRef(podium) != null) DammedRef(podium).SetActive(false);
            HideGoop(podium);
            podium.HasChanged = true;
        }

        // Reflection keeps UnityEngine.AnimationModule out of the plugin's references for one call.
        internal static void HideGoop(Interaction_WeaponSelectionPodium podium)
        {
            object goop = GoopField.GetValue(podium);
            if (podium.gameObject.activeInHierarchy) Traverse.Create(goop).Method("Play", new[] { typeof(string) }).GetValue("Hide");
        }

        // ---------------- DROPPED EQUIPMENT ----------------

        internal static WeaponDrop ReadDrop(Interaction_WeaponPickUp pickup, int id, int clientToken)
        {
            PickUp body = pickup.GetComponent<PickUp>();
            Vector3 position = pickup.transform.position;
            return new WeaponDrop
            {
                Id = id,
                ClientToken = clientToken,
                Kind = pickup.Type == Interaction_WeaponPickUp.Types.Curse ? WeaponOfferKind.Curse : WeaponOfferKind.Weapon,
                Item = (int)pickup.TypeOfWeapon,
                Level = pickup.WeaponLevel,
                X = position.x,
                Y = position.y,
                Speed = body.Speed,
                Angle = PickUpAngleRef(body)
            };
        }

        internal static Interaction_WeaponPickUp SpawnDrop(in WeaponDrop drop, Transform parent)
        {
            GameObject obj = (GameObject)UnityEngine.Object.Instantiate(
                Resources.Load("Prefabs/Resources/WeaponPickUp"), new Vector3(drop.X, drop.Y, 0f), Quaternion.identity, parent);
            PickUp body = obj.GetComponent<PickUp>();
            body.SetIgnoreBoundsCheck();
            body.SetInitialSpeedAndDiraction(drop.Speed, drop.Angle);
            Interaction_WeaponPickUp pickup = obj.GetComponent<Interaction_WeaponPickUp>();
            pickup.SetWeapon((EquipmentType)drop.Item, drop.Level,
                drop.Kind == WeaponOfferKind.Curse ? Interaction_WeaponPickUp.Types.Curse : Interaction_WeaponPickUp.Types.Weapon);
            return pickup;
        }

        // ---------------- PLAYER EQUIPMENT ----------------

        // PlayerRelic finds its owner in Start, the last of the equipment components to be usable.
        internal static bool IsReady(PlayerFarming player) =>
            player != null && player.gameObject.activeInHierarchy && player.Spine != null && player.Spine.AnimationState != null
            && RelicOwnerRef(player.playerRelic) != null;

        internal static WeaponLoadout ReadLoadout(PlayerFarming player)
        {
            bool hasRelic = player.currentRelicType != RelicType.None;
            return new WeaponLoadout
            {
                Weapon = (int)player.currentWeapon,
                WeaponLevel = player.currentWeaponLevel,
                Curse = (int)player.currentCurse,
                CurseLevel = player.currentCurseLevel,
                Relic = (int)player.currentRelicType,
                RelicCharged = hasRelic && player.playerRelic.IsFullyCharged
            };
        }

        internal static void Equip(PlayerFarming player, WeaponOfferKind kind, int item, int level)
        {
            switch (kind)
            {
                case WeaponOfferKind.Weapon:
                    player.playerWeapon.SetWeapon((EquipmentType)item, level);
                    break;
                case WeaponOfferKind.Curse:
                    player.playerSpells.SetSpell((EquipmentType)item, level);
                    break;
                case WeaponOfferKind.Relic:
                    player.playerRelic.EquipRelic(EquipmentManager.GetRelicData((RelicType)item), fullyCharge: true, initialEquip: true);
                    break;
            }
        }

        /// <summary>Makes the partner's avatar carry what the partner carries. Native change events still fire, so doors and HUD follow.</summary>
        internal static void ShowLoadout(PlayerFarming avatar, PlayerFarming local, in WeaponLoadout loadout)
        {
            EquipmentType weapon = (EquipmentType)loadout.Weapon;
            if (avatar.currentWeapon != weapon || (weapon != EquipmentType.None && avatar.currentWeaponLevel != loadout.WeaponLevel))
            {
                if (weapon == EquipmentType.None)
                {
                    avatar.currentWeapon = EquipmentType.None;
                    avatar.currentWeaponLevel = loadout.WeaponLevel;
                    avatar.SetSkin();
                }
                else
                {
                    avatar.playerWeapon.SetWeapon(weapon, loadout.WeaponLevel);
                    RestoreLocalCursor(local);
                }
            }

            EquipmentType curse = (EquipmentType)loadout.Curse;
            if (avatar.currentCurse != curse || (curse != EquipmentType.None && avatar.currentCurseLevel != loadout.CurseLevel))
            {
                avatar.playerSpells.SetSpell(curse, loadout.CurseLevel);
            }

            ShowRelic(avatar, (RelicType)loadout.Relic, loadout.RelicCharged);
        }

        // Not EquipRelic: that opens the relic tutorial here and fires Instant relics a second time.
        private static void ShowRelic(PlayerFarming avatar, RelicType relic, bool charged)
        {
            PlayerRelic holder = avatar.playerRelic;
            if (avatar.currentRelicType != relic)
            {
                RelicData data = relic == RelicType.None ? null : EquipmentManager.GetRelicData(relic);
                holder.CurrentRelic = data;
                avatar.currentRelicType = relic;
                (RelicEquippedEvent.GetValue(holder) as PlayerRelic.RelicEvent)?.Invoke(data, avatar);
                PlayerRelic.OnRelicChanged?.Invoke(data, avatar);
            }
            if (relic != RelicType.None && holder.IsFullyCharged != charged)
            {
                holder.ChargedAmount = charged ? float.MaxValue : 0f;
            }
        }

        // SetWeapon on an avatar without a keyboard resets the shared cursor, even while we aim a blunderbuss.
        private static void RestoreLocalCursor(PlayerFarming local)
        {
            if (local == null || !local.canUseKeyboard || local.currentWeapon == EquipmentType.None) return;
            WeaponData data = EquipmentManager.GetWeaponData(local.currentWeapon);
            if (data != null && data.PrimaryEquipmentType == EquipmentType.Blunderbuss)
            {
                MonoSingleton<UIManager>.Instance.SetCurrentCursor(1);
            }
        }
    }
}
