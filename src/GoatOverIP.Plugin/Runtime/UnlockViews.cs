using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DG.Tweening;
using HarmonyLib;
using Lamb.UI;
using Lamb.UI.Rituals;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Menus read what is unlocked when they open. The partner may unlock, buy or put on something while one is open here, their own copy
    // of the same menu or this player's own. Then the menu is drawn again, by its own means.
    internal static class UnlockViews
    {
        private static readonly MethodInfo CultInit = AccessTools.Method(typeof(UICultUpgradesMenuController), "Init");
        private static readonly FieldInfo CultMain = AccessTools.Field(typeof(UICultUpgradesMenuController), "_cultUpgradeItem");
        private static readonly FieldInfo CultLevel = AccessTools.Field(typeof(UICultUpgradesMenuController), "_cultUpgradeItemLevel");
        private static readonly FieldInfo DecorationsShown = AccessTools.Field(typeof(TempleDecorationsManager), "LAST_DECORATION_LEVEL");
        private static readonly FieldInfo DecorationParts = AccessTools.Field(typeof(TempleDecorationsManager), "individualDecorationsToAnimate");
        private static readonly FieldInfo DecorationFlash = AccessTools.Field(typeof(TempleDecorationsManager), "spawnAnimationFx");
        private static readonly FieldInfo DecorationRoot = AccessTools.Field(typeof(TempleDecorationsManager), "container");
        private static readonly MethodInfo FindDecorationParts = AccessTools.Method(typeof(TempleDecorationsManager), "RecursivelyFindChildDecorationParts");
        private static readonly FieldInfo FleeceUnlocked = AccessTools.Field(typeof(FleeceItemBuyable), "_unlocked");
        private static readonly FieldInfo CrownUnlocked = AccessTools.Field(typeof(CrownAbilityItemBuyable), "_unlocked");
        private static readonly FieldInfo TreeNodes = AccessTools.Field(typeof(UIUpgradeTreeMenuController), "_treeNodes");
        private static readonly MethodInfo TreePoints = AccessTools.Method(typeof(UIUpgradeTreeMenuController), "UpdatePointsText");
        private static readonly FieldInfo WindowNode = AccessTools.Field(typeof(UIUpgradeUnlockOverlayControllerBase), "_node");
        private static readonly FieldInfo WindowDone = AccessTools.Field(typeof(UIUpgradeUnlockOverlayControllerBase), "_tooLateToCancel");
        private static readonly string[] Weights = { "_lockedWeight", "_unavailableWeight", "_availableWeight", "_unlockedWeight", "_hiddenWeight" };

        private static readonly Dictionary<UIMenuBase, int> Drawn = new Dictionary<UIMenuBase, int>();
        private static readonly List<UIMenuBase> Closed = new List<UIMenuBase>();

        /// <summary>How often a menu had to be drawn again, for the trial.</summary>
        internal static int Redrawn { get; private set; }

        internal static void Tick()
        {
            if (UIMenuBase.ActiveMenus.Count == 0)
            {
                Drawn.Clear();
                return;
            }
            Closed.Clear();
            foreach (UIMenuBase menu in Drawn.Keys) if (menu == null || !UIMenuBase.ActiveMenus.Contains(menu)) Closed.Add(menu);
            foreach (UIMenuBase menu in Closed) Drawn.Remove(menu);
            for (int i = UIMenuBase.ActiveMenus.Count - 1; i >= 0; i--)
            {
                UIMenuBase menu = UIMenuBase.ActiveMenus[i];
                if (menu == null || menu.IsShowing || menu.IsHiding || !TryGetState(menu, out int state)) continue;
                // It may have opened just before the news came, so the first look counts as well.
                if (Drawn.TryGetValue(menu, out int drawn) && drawn == state) continue;
                // A purchase of its own is being played.
                if (menu.CanvasGroup != null && !menu.CanvasGroup.interactable && !WindowOpen(menu)) continue;
                bool first = !Drawn.ContainsKey(menu);
                Drawn[menu] = state;
                Draw(menu, first);
                if (menu is UICultUpgradesMenuController temple) FlashIcon(temple, first);
                if (!first) Redrawn++;
            }
        }

        private static int _look;

        // Choosing another look lights up the big icon, and it comes back wearing it.
        private static void FlashIcon(UICultUpgradesMenuController temple, bool first)
        {
            int look = DataManager.Instance.TempleBorder;
            bool changed = !first && look != _look;
            _look = look;
            if (!changed) return;
            var icon = (CultUpgradeItem)CultMain.GetValue(temple);
            icon.StartCoroutine(icon.DoUnlock((CultUpgradeData.TYPE)(1 + Mathf.Max(0, DataManager.Instance.TempleLevel)), 0.01f));
        }

        // Not through the event the menu raises: that also begins the scene around it, for which this player would walk to the altar.
        // The scene is the partner's, and is shown here as theirs. Only the decorations have to appear here as well.
        internal static void DecorateTemple()
        {
            TempleDecorationsManager temple = TempleDecorationsManager.Instance;
            if (temple != null && temple.isActiveAndEnabled)
            {
                int before = (int)DecorationsShown.GetValue(temple), now = DataManager.Instance.TempleLevel;
                DecorationsShown.SetValue(temple, now);
                bool watching = Plugin.Runtime?.CutsceneSync != null && Plugin.Runtime.CutsceneSync.IsMirroring;
                if (watching && before != 0 && before < now) temple.SpawnDecorations(added => GameManager.GetInstance().StartCoroutine(RevealDecorations(temple, added)));
                else temple.RefreshDecorationsAfterCultUpgrade();
            }
            foreach (TempleEmblem emblem in Object.FindObjectsOfType<TempleEmblem>())
            {
                foreach (string shown in new[] { "LAST_EMBLEM_LEVEL_ANIMATED", "LAST_BORDER_LEVEL_ANIMATED" }) AccessTools.Field(typeof(TempleEmblem), shown).SetValue(emblem, 0);
                AccessTools.Method(typeof(TempleEmblem), "SetImages").Invoke(emblem, null);
            }
        }

        private const float LongestWalk = 8f;

        // As TempleDecorationsManager.AnimateIndividualDecorations, without what the partner does in it.
        private static IEnumerator RevealDecorations(TempleDecorationsManager temple, GameObject added)
        {
            var all = (List<GameObject>)DecorationParts.GetValue(temple);
            all.Clear();
            FindDecorationParts.Invoke(temple, new object[] { added, 2, 0 });
            GameObject[] parts = all.ToArray();
            // It begins when the partner has walked to the middle and raises their arms.
            for (float end = Time.unscaledTime + LongestWalk; Time.unscaledTime < end && !PartnerPreaches();) yield return null;
            yield return new WaitForSeconds(0.25f);
            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == null || temple == null) continue;
                yield return new WaitForSeconds(0.3f);
                if (parts[i] == null || temple == null) continue;
                Vector3 place = parts[i].transform.position;
                Grow(parts[i], 1f);
                GameObject flash = Object.Instantiate((GameObject)DecorationFlash.GetValue(temple), (Transform)DecorationRoot.GetValue(temple));
                flash.transform.position = place;
                flash.SetActive(true);
                Object.Destroy(flash, 3f);
                AudioManager.Instance.PlayOneShot("event:/relics/lightning/lightning_impact", place);
                CameraManager.shakeCamera(3f, Utils.GetAngle(temple.transform.position, place));
                // Two in the same place come together.
                if (i + 1 < parts.Length && parts[i + 1] != null && Vector3.Magnitude(parts[i + 1].transform.position - place) < 0.125f) Grow(parts[++i], 1.5f);
            }
        }

        private static void Grow(GameObject part, float seconds)
        {
            Vector3 size = part.transform.localScale;
            part.transform.localScale = Vector3.zero;
            part.SetActive(true);
            part.transform.DOScale(size, seconds).SetEase(Ease.InOutBounce);
        }

        private static bool PartnerPreaches()
        {
            PlayerFarming partner = Plugin.Runtime?.RemotePlayers?.RemotePlayer;
            string pose = partner != null && partner.Spine != null ? partner.Spine.AnimationState?.GetCurrent(0)?.Animation?.Name : null;
            return pose == "sermons/sermon-start" || pose == "sermons/sermon-loop";
        }

        private static bool WindowOpen(UIMenuBase menu) => menu is UIUpgradeTreeMenuController && FindWindow() != null;

        private static UIUpgradeUnlockOverlayControllerBase FindWindow()
        {
            foreach (UIMenuBase menu in UIMenuBase.ActiveMenus)
                if (menu is UIUpgradeUnlockOverlayControllerBase window && window != null && !window.IsHiding) return window;
            return null;
        }

        private static bool TryGetState(UIMenuBase menu, out int state)
        {
            DataManager cult = DataManager.Instance;
            unchecked
            {
                switch (menu)
                {
                    case UIPlayerUpgradesMenuController _:
                        state = ((cult.UnlockedUpgrades.Count * 397 + cult.UnlockedFleeces.Count) * 397 + cult.PlayerFleece) * 397 + Belongings();
                        return true;
                    case UICultUpgradesMenuController _:
                        state = (cult.TempleLevel * 397 + cult.TempleBorder) * 397 + Belongings();
                        return true;
                    case UIUpgradeTreeMenuController _:
                        state = (cult.UnlockedUpgrades.Count * 397 + UpgradeSystem.AbilityPoints) * 397 + (int)cult.CurrentUpgradeTreeTier;
                        return true;
                }
            }
            state = 0;
            return false;
        }

        // Prices are shown in another colour once they can be paid.
        private static int Belongings()
        {
            int sum = 17;
            unchecked { foreach (InventoryItem item in Inventory.items) if (item != null) sum += item.type * 486187739 ^ item.quantity; }
            return sum;
        }

        private static void Draw(UIMenuBase menu, bool first)
        {
            switch (menu)
            {
                case UIPlayerUpgradesMenuController crown:
                    foreach (string row in new[] { "_upgradeShopItems", "_upgradeDLCShopItems" })
                        foreach (CrownAbilityItemBuyable item in (CrownAbilityItemBuyable[])AccessTools.Field(typeof(UIPlayerUpgradesMenuController), row).GetValue(crown))
                        {
                            if (item == null || item.Cost == null) continue;
                            CrownUnlocked.SetValue(item, UpgradeSystem.GetUnlocked(item.Type));
                            item.UpdateState();
                        }
                    foreach (FleeceItemBuyable item in (FleeceItemBuyable[])AccessTools.Field(typeof(UIPlayerUpgradesMenuController), "_fleeceItems").GetValue(crown))
                    {
                        if (item == null) continue;
                        FleeceUnlocked.SetValue(item, DataManager.Instance.UnlockedFleeces.Contains(item.Fleece));
                        item.UpdateState();
                    }
                    Count(crown);
                    break;
                case UICultUpgradesMenuController temple:
                    // Beginning, it has drawn itself correctly from the same numbers, unless they came later.
                    if (first && temple.templeLevel == DataManager.Instance.TempleLevel) break;
                    temple.templeLevel = DataManager.Instance.TempleLevel;
                    CultInit.Invoke(temple, null);
                    var next = (CultUpgradeData.TYPE)(1 + Mathf.Max(0, temple.templeLevel));
                    ((CultUpgradeItem)CultMain.GetValue(temple)).Init(next, faded: true);
                    ((TMPro.TMP_Text)CultLevel.GetValue(temple)).text =
                        CultUpgradeData.IsUpgradeMaxed() ? temple.templeLevel.ToNumeral() : Mathf.Max(1, temple.templeLevel + 1).ToNumeral();
                    break;
                case UIUpgradeTreeMenuController tree:
                    if (!first) DrawTree(tree);
                    break;
            }
        }

        // As the menu counts when it opens.
        private static void Count(UIPlayerUpgradesMenuController crown)
        {
            T Of<T>(string name) => (T)AccessTools.Field(typeof(UIPlayerUpgradesMenuController), name).GetValue(crown);
            var abilities = Of<UpgradeSystem.Type[]>("_crownUpgrades");
            int have = 0, own = 0, all = 0;
            foreach (UpgradeSystem.Type ability in abilities) if (UpgradeSystem.GetUnlocked(ability)) have++;
            if (DataManager.Instance.BeatenYngya)
                foreach (UpgradeSystem.Type ability in Of<UpgradeSystem.Type[]>("_crownDLCUpgrades")) if (UpgradeSystem.GetUnlocked(ability)) have++;
            foreach (FleeceItemBuyable fleece in Of<FleeceItemBuyable[]>("_fleeceItems"))
            {
                if (fleece == null || !fleece.gameObject.activeSelf) continue;
                all++;
                if (fleece.Unlocked) own++;
            }
            Of<TMPro.TextMeshProUGUI>("_crownAbilityCount").text = LocalizeIntegration.FormatCurrentMax(have.ToString(), abilities.Length.ToString());
            Of<TMPro.TextMeshProUGUI>("_fleeceCount").text = LocalizeIntegration.FormatCurrentMax(own.ToString(), all.ToString());
        }

        private static void DrawTree(UIUpgradeTreeMenuController tree)
        {
            // Nobody pays for what the partner has just unlocked.
            UIUpgradeUnlockOverlayControllerBase window = FindWindow();
            if (window != null && WindowNode.GetValue(window) is UpgradeTreeNode asked && UpgradeSystem.GetUnlocked(asked.Upgrade) && !(bool)WindowDone.GetValue(window)) window.Hide();
            foreach (UpgradeTreeNode node in (List<UpgradeTreeNode>)TreeNodes.GetValue(tree))
                foreach (string weight in Weights) AccessTools.Field(typeof(UpgradeTreeNode), weight).SetValue(node, 0f);
            tree.Configure();
            foreach (NodeConnectionLine line in tree.NodeConnections) if (line.IsDirty) line.PerformLineAnimation();
            TreePoints.Invoke(tree, null);
        }
    }
}
