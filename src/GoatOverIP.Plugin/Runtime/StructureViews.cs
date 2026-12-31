using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Makes the objects in the scene show structure data the partner changed. Everything here goes through the
    // game's own events and refresh methods, and none of it may write cult data of its own accord.
    internal static class StructureViews
    {
        // Private methods of scene scripts that redraw from the record. Fields limits a rule to changes that matter to it.
        private readonly struct Rule
        {
            public readonly Type Component;
            public readonly Action<object, StructureBrain> Refresh;
            public readonly string[] Fields;

            public Rule(Type component, Action<object, StructureBrain> refresh, string[] fields)
            {
                Component = component;
                Refresh = refresh;
                Fields = fields;
            }
        }

        private static readonly List<Rule> Rules = new List<Rule>
        {
            Redraw<Interaction_Bed>("UpdateBed"),
            Redraw<Dwelling>("InitImages"),
            Redraw<Interaction_Outhouse>("UpdateGauge"),
            Redraw<Grave>("SetGameObjects"),
            Redraw<Grave>("UpdateBar"),
            Redraw<Interaction_Crypt>("UpdateGauge"),
            Redraw<Interaction_Crypt>("SetGameObjects"),
            Redraw<Interaction_Crypt>("UpdateBar"),
            Redraw<Interaction_Morgue>("UpdateGauge"),
            Redraw<Interaction_Hatchery>("UpdateEgg"),
            Redraw<Interaction_MatingTent>("OnBrainAssigned", "MultipleFollowerIDs", "EggInfo", "EggReady"),
            Redraw<Interaction_DLCFurnace>("UpdateVisuals", "Fuel", "MaxFuel", "FullyFueled"),
            Redraw<Interaction_SiloSeeder>("UpdateCapacityIndicators", "Inventory"),
            Redraw<Interaction_SiloFertilizer>("UpdateCapacityIndicators", "Inventory"),
            Redraw<Interaction_Toolshed>("UpdateCapacityIndicators", "Inventory"),
            Redraw<Interaction_Medic>("UpdateCapacityIndicators", "Inventory"),
            Redraw<Interaction_RanchTrough>("UpdateCapacityIndicators", "Inventory"),
            Redraw<Interaction_OfferingShrine>("ShowItem", "Inventory"),
            Redraw<LumberjackStation>("UpdateChest", "Inventory"),
            Redraw<Interaction_CollectResourceChest>("UpdateChest", "Inventory"),
            Redraw<Interaction_CollectedResources>("UpdateImage", "Inventory"),
            Redraw<Interaction_FireDancePit>("SetImages"),
            Redraw<Interaction_FarmPlotSign>("OnBrainAssigned", "SignPostItem"),
            Redraw<Interaction_CompostBin>("UpdateImages"),
            Redraw<Interaction_CompostBinDeadBody>("UpdateImages"),
            Redraw<Interaction_DemonSummoner>("OnBrainAssigned", "MultipleFollowerIDs"),
            Redraw<Interaction_Missionaries>("UpdateSlots", "MultipleFollowerIDs"),
            Redraw<Interaction_WolfTrap>("UpdateVisuals", "Inventory", "HasBird"),
            Redraw<Interaction_IceSculpture>("UpdateState", "Progress"),
            Redraw<Interaction_IceSculpture>("UpdateVisuals", "Progress"),
            Redraw<Interaction_Snowman>("OnBrainAssigned", "VariantIndex"),
            Redraw<Interaction_ShrinePleasure>("UpdateBar"),
            Redraw<Interaction_Refinery>("CheckPhase", "QueuedResources"),
            Redraw<Interaction_Refinery>("OnCompleteRefining", "QueuedResources"),
            Redraw<Interaction_Daycare>("UpdatePoopStates", "Inventory"),
            On<Interaction_Daycare>((daycare, brain) => daycare.itemGauge.SetPosition(
                brain.Data.MultipleFollowerIDs.Count / (float)((Structures_Daycare)brain).Capacity), "MultipleFollowerIDs"),
            On<Interaction_RacingGate>(ShowGate, "GateType"),
            On<Interaction_TraitManipulator>(ShowManipulator, "FollowerID"),
            On<Scarecrow>(ShowScarecrow, "HasBird"),
            On<Interaction_EggFollower>((egg, brain) => { if (brain.Data.Rotten) Call(egg, "OnRotten"); }, "Rotten"),
            On<DeadWorshipper>((body, brain) => { if (brain.Data.Rotten) Call(body, "SetRotten"); }, "Rotten"),
            On<DeadWorshipper>((body, brain) => { if (brain.Data.BodyWrapped) body.WrapBody(); }, "BodyWrapped"),
            On<LumberjackStation>((station, brain) => { if (brain.Data.Exhausted) Call(station, "OnExhausted"); }, "Exhausted"),
            On<Interaction_FollowerKitchen>(ShowKitchen, "QueuedMeals", "QueuedResources", "CurrentCookingMeal"),
            On<Interaction_Pub>(ShowPub, "QueuedMeals", "QueuedResources", "CurrentCookingMeal", "ReservedFollowers"),
            On<FarmPlot>(ShowPlot, "Inventory", "GrowthStage", "Withered", "BenefitedFromFertilizer", "DefrostedCrop", "Watered", "HasBird"),
        };

        private static readonly Dictionary<Type, List<Rule>> RulesByType = new Dictionary<Type, List<Rule>>();
        private static readonly Dictionary<int, int> Stock = new Dictionary<int, int>();
        private static readonly List<MonoBehaviour> Scripts = new List<MonoBehaviour>();

        private static readonly AccessTools.FieldRef<Interaction_Ranchable, StructuresData.Ranchable_Animal> AnimalOf =
            AccessTools.FieldRefAccess<Interaction_Ranchable, StructuresData.Ranchable_Animal>("animal");
        private static readonly AccessTools.FieldRef<FarmPlot, Coroutine> BirdRoutine = AccessTools.FieldRefAccess<FarmPlot, Coroutine>("cBirdRoutine");
        private static readonly AccessTools.FieldRef<FarmPlot, GameObject> BirdObject = AccessTools.FieldRefAccess<FarmPlot, GameObject>("g");
        private static readonly AccessTools.FieldRef<FarmPlot, bool> BirdIsPlaying = AccessTools.FieldRefAccess<FarmPlot, bool>("BirdIsPlaying");
        private static readonly MethodInfo SetActiveCrop = AccessTools.PropertySetter(typeof(FarmPlot), nameof(FarmPlot._activeCropController));
        private static readonly MethodInfo SetTile = AccessTools.Method(typeof(PathTileManager), "SetTile", new[] { typeof(Vector3), typeof(int) });
        private static readonly MethodInfo UpdateTilemaps = AccessTools.Method(typeof(PathTileManager), "UpdateTilemapState");

        private static Rule Redraw<T>(string method, params string[] fields) where T : MonoBehaviour
        {
            MethodInfo target = AccessTools.Method(typeof(T), method, Type.EmptyTypes);
            return new Rule(typeof(T), (script, brain) => target.Invoke(script, null), fields);
        }

        private static Rule On<T>(Action<T, StructureBrain> refresh, params string[] fields) where T : MonoBehaviour =>
            new Rule(typeof(T), (script, brain) => refresh((T)script, brain), fields);

        internal static void Call(object target, string method, params object[] arguments) =>
            AccessTools.Method(target.GetType(), method, Array.ConvertAll(arguments, a => a.GetType())).Invoke(target, arguments);

        internal static Structure Find(StructureBrain brain)
        {
            foreach (Structure structure in Structure.Structures)
                if (structure != null && structure.Brain == brain) return structure;
            return null;
        }

        // An object that is switched off, as the whole cult is for a player who is elsewhere, does not hear of its removal. It would
        // stand there until something switches it on and it notices.
        internal static int DropUnseen(StructuresData gone)
        {
            int dropped = 0;
            foreach (Structure view in Resources.FindObjectsOfTypeAll<Structure>())
            {
                if (view == null || !view.gameObject.scene.IsValid() || view.isActiveAndEnabled || !ReferenceEquals(view.Structure_Info, gone)) continue;
                dropped++;
                UnityEngine.Object.Destroy(view.gameObject);
            }
            return dropped;
        }

        // Fields is null when the whole record was replaced.
        internal static void Refresh(StructureBrain brain, HashSet<string> fields, bool host)
        {
            StructuresData data = brain.Data;
            Structure view = Find(brain);
            // Without a scene object only destroyed ones still listen to the brain.
            if (view != null)
            {
                Guard(() => ShowDamage(brain, view, fields, host));
                Guard(() => RaiseEvents(brain, fields));
            }
            if (Has(fields, "Animals")) Guard(() => ShowAnimals(brain));
            if (data.Type == StructureBrain.TYPES.PLACEMENT_REGION && Has(fields, "pathData")) Guard(() => ShowPaths(data));
            if (view == null) return;

            Scripts.Clear();
            view.GetComponentsInChildren(true, Scripts);
            foreach (MonoBehaviour script in Scripts.ToArray())
            {
                if (script == null) continue;
                foreach (Rule rule in RulesFor(script.GetType()))
                    if (rule.Fields.Length == 0 || Array.Exists(rule.Fields, f => Has(fields, f))) Guard(() => rule.Refresh(script, brain));
                if (script is Interaction interaction) interaction.HasChanged = true;
            }
        }

        private static bool Has(HashSet<string> fields, string name) => fields == null || fields.Contains(name);

        private static List<Rule> RulesFor(Type type)
        {
            if (!RulesByType.TryGetValue(type, out List<Rule> rules))
                RulesByType[type] = rules = Rules.FindAll(rule => rule.Component.IsAssignableFrom(type));
            return rules;
        }

        // One script that dislikes the new data must not keep the others from showing it.
        internal static void Guard(Action action)
        {
            try { action(); }
            catch (Exception ex) { Plugin.Log.Warn($"[STRUCTURE] {(ex is TargetInvocationException ? ex.InnerException : ex)}"); }
        }

        // ---------------- COMMON STATE ----------------

        // The native methods refuse to run when the flag is already set, and the data arrives before this.
        private static void ShowDamage(StructureBrain brain, Structure view, HashSet<string> fields, bool host)
        {
            if (fields == null) return; // A new object reads its state itself.
            StructuresData data = brain.Data;
            bool collapsed = data.IsCollapsed, snowed = data.IsSnowedUnder, aflame = data.IsAflame;
            float target = data.AflameCollapseTarget;
            if (fields.Contains("IsAflame"))
            {
                if (!aflame) brain.SetExtinguished();
                else if (!collapsed && !snowed)
                {
                    data.IsAflame = false;
                    brain.SetAflame(PlayerFarming.Location != FollowerLocation.Base);
                }
            }
            if (fields.Contains("IsCollapsed") && collapsed)
            {
                // The charcoal belongs to the machine where it burned down.
                if (aflame) brain.OnExtinguished?.Invoke();
                data.IsAflame = data.IsCollapsed = data.IsSnowedUnder = false;
                brain.Collapse(true, host);
            }
            else if (fields.Contains("IsSnowedUnder") && snowed)
            {
                data.IsCollapsed = data.IsSnowedUnder = false;
                brain.SnowedUnder(true, host);
            }
            else if (fields.Contains("IsSnowedUnder") && !collapsed)
            {
                Interaction_RepairStructure repair = view != null ? view.GetComponentInChildren<Interaction_RepairStructure>(true) : null;
                if (repair != null) Call(repair, "Defrost");
                else brain.Defrost();
            }
            else if ((fields.Contains("IsCollapsed") && !snowed) || (fields.Contains("Exhausted") && !data.Exhausted)) brain.Repaired();
            data.IsCollapsed = collapsed;
            data.IsSnowedUnder = snowed;
            data.IsAflame = aflame;
            data.AflameCollapseTarget = target;
        }

        private static void RaiseEvents(StructureBrain brain, HashSet<string> fields)
        {
            StructuresData data = brain.Data;
            if (Has(fields, "SoulCount")) brain.OnSoulsGained?.Invoke(0);
            if (Has(fields, "Fuel") || Has(fields, "FullyFueled"))
            {
                brain.OnFuelModified?.Invoke(data.MaxFuel > 0 ? (float)data.Fuel / data.MaxFuel : 0f);
                if (brain is Structures_Furnace) WarmthBar.ForceCountUpdate();
            }
            if (Has(fields, "Inventory"))
            {
                int now = 0;
                foreach (InventoryItem item in data.Inventory) if (item != null) now += item.quantity;
                bool less = Stock.TryGetValue(data.ID, out int before) && now < before;
                Stock[data.ID] = now;
                if (less) brain.OnItemRemoved?.Invoke();
                else brain.OnItemDeposited?.Invoke();
            }
            if (Has(fields, "Progress")) ShowProgress(brain);
            if (Has(fields, "GrowthStage") && brain is Structures_Tree sapling && data.IsSapling) sapling.OnRegrowTreeProgressChanged?.Invoke();
            if (Has(fields, "IsSapling") && fields != null && brain is Structures_Tree tree && !data.IsSapling) tree.OnRegrowTree?.Invoke();
        }

        // Shows a bar for hits by the partner and by followers. Never completes anything.
        internal static void ShowProgress(StructureBrain brain)
        {
            if (brain.Data.Progress <= 0f) return;
            switch (brain)
            {
                case Structures_Tree tree when !tree.TreeChopped: tree.OnTreeProgressChanged?.Invoke(-1); break;
                case Structures_BerryBush bush when !bush.BerryPicked: bush.OnTreeProgressChanged?.Invoke(); break;
                case Structures_Rubble rubble when !rubble.ProgressFinished: rubble.UpdateProgress(); break;
                case Structures_Waste waste when !waste.ProgressFinished: waste.UpdateProgress(); break;
                case Structures_BuildSite site: site.OnBuildProgressChanged?.Invoke(); break;
                case Structures_BuildSiteProject project: project.OnBuildProgressChanged?.Invoke(); break;
            }
        }

        // A player who is still swinging at something that is gone would stay in that animation.
        internal static void ReleaseWorkers(MonoBehaviour script)
        {
            string end = script is Interaction_Berries ? "EndPicking" : "EndChopping";
            var players = (List<PlayerFarming>)AccessTools.Field(script.GetType(), "activatingPlayers").GetValue(script);
            foreach (PlayerFarming player in players.ToArray()) Call(script, end, player);
        }

        // ---------------- SINGLE TYPES ----------------

        private static void ShowGate(Interaction_RacingGate gate, StructureBrain brain)
        {
            Call(gate, "SetFlags", GateType.Default);
            if (brain.Data.GateType != GateType.Default) Call(gate, "SetFlags", brain.Data.GateType);
        }

        private static void ShowManipulator(Interaction_TraitManipulator manipulator, StructureBrain brain)
        {
            if (brain.Data.FollowerID != -1) manipulator.TurnEffectsOn();
            else manipulator.TurnEffectsOff();
        }

        private static void ShowScarecrow(Scarecrow scarecrow, StructureBrain brain)
        {
            if (brain.Data.HasBird) scarecrow.ShutTrap();
            else scarecrow.OpenTrap();
        }

        private static void ShowKitchen(Interaction_FollowerKitchen kitchen, StructureBrain brain)
        {
            ShowFood(kitchen.foodStorage, ((Structures_Kitchen)brain).FoodStorage, brain.Data.QueuedResources, false);
            kitchen.UpdateCurrentMeal();
        }

        private static void ShowPub(Interaction_Pub pub, StructureBrain brain)
        {
            ShowFood(pub.foodStorage, ((Structures_Pub)brain).FoodStorage, brain.Data.QueuedResources, true);
            pub.UpdateCurrentDrink();
        }

        // The food on the table is a second, unsaved copy of QueuedResources. Seats refer to places in it, so a pub keeps them.
        private static void ShowFood(Interaction_FoodStorage table, Structures_FoodStorage storage, List<InventoryItem.ITEM_TYPE> finished, bool seats)
        {
            if (storage?.Data == null) return;
            var missing = new List<InventoryItem.ITEM_TYPE>(finished);
            List<InventoryItem> shown = storage.Data.Inventory;
            for (int i = 0; i < shown.Count; i++)
            {
                if (shown[i] == null || missing.Remove((InventoryItem.ITEM_TYPE)shown[i].type)) continue;
                if (seats) shown[i] = null;
                else shown.RemoveAt(i--);
            }
            foreach (InventoryItem.ITEM_TYPE food in missing) storage.DepositItemUnstacked(food);
            if (table != null) table.UpdateFoodDisplayed();
        }

        private static void ShowPlot(FarmPlot plot, StructureBrain structure)
        {
            var brain = (Structures_FarmerPlot)structure;
            CropController crop = plot._activeCropController;
            if (crop != null && (!brain.HasPlantedSeed() || brain.GetPlantedSeed().type != (int)crop.SeedType))
            {
                foreach (Interaction_Berries bush in crop.GetComponentsInChildren<Interaction_Berries>(true)) ReleaseWorkers(bush);
                UnityEngine.Object.Destroy(crop.gameObject);
                SetActiveCrop.Invoke(plot, new object[] { null });
            }
            plot.UpdateCropImage();
            Call(plot, "UpdateWatered");
            if (brain.Data.HasBird)
            {
                plot.OnBirdAttack();
                return;
            }
            if (BirdRoutine(plot) == null) return;
            plot.StopCoroutine(BirdRoutine(plot));
            BirdRoutine(plot) = null;
            BirdIsPlaying(plot) = false;
            if (plot.Bird != null) plot.Bird.FlyOut();
            if (BirdObject(plot) != null) UnityEngine.Object.Destroy(BirdObject(plot), 3f);
        }

        // ---------------- RANCH ----------------

        private static void ShowAnimals(StructureBrain ranch)
        {
            BaseLocationManager home = BaseLocationManager.Instance;
            if (home == null || BiomeBaseManager.Instance == null || !home.StructuresPlaced) return;
            Interaction_Ranch owner = Interaction_Ranch.Ranches.Find(r => r != null && r.Structure != null && r.Structure.Brain == ranch);
            if (owner == null) return;

            var shown = new List<Interaction_Ranchable>(Interaction_Ranchable.Ranchables);
            shown.AddRange(Interaction_Ranchable.DeadRanchables);
            foreach (StructuresData.Ranchable_Animal animal in ranch.Data.Animals)
            {
                Interaction_Ranchable view = shown.Find(v => v != null && v.Animal != null && v.Animal.ID == animal.ID);
                if (view == null)
                {
                    Vector3 position = animal.LastPosition != Vector3.zero ? animal.LastPosition : ranch.Data.Position;
                    BiomeBaseManager.Instance.SpawnAnimal(animal, position, false, owner, home.StructureLayer);
                    continue;
                }
                AnimalOf(view) = animal;
                if (animal.State != Interaction_Ranchable.State.Dead) view.UpdateSkin();
                else if (Interaction_Ranchable.Ranchables.Remove(view))
                {
                    if (!Interaction_Ranchable.DeadRanchables.Contains(view)) Interaction_Ranchable.DeadRanchables.Add(view);
                    view.SetDead();
                }
            }
            foreach (Interaction_Ranchable view in shown)
            {
                if (view == null || view.Animal == null || StructureManager.GetAnimalByID(view.Animal.ID) != null) continue;
                Interaction_Ranch.RemoveSpawnedAnimalID(view.Animal.ID);
                UnityEngine.Object.Destroy(view.gameObject);
            }
        }

        // ---------------- PATHS AND LAND ----------------

        private static void ShowPaths(StructuresData region)
        {
            PathTileManager paths = PathTileManager.Instance;
            PlacementRegion place = PlacementRegion.Instance;
            if (paths == null || place == null || place.structureBrain?.Data != region) return;
            foreach (StructuresData.PathData path in region.pathData)
            {
                PlacementRegion.TileGridTile tile = place.GetTileGridTile(path.TilePosition);
                if (tile == null || tile.PathID == path.PathID) continue;
                paths.HideTile(path.WorldPosition);
                tile.PathID = path.PathID;
                if (path.PathID == -1) continue;
                SetTile.Invoke(paths, new object[] { path.WorldPosition, path.PathID });
                place.MarkObstructionsForClearing(path.TilePosition, Vector2Int.one, null);
            }
            UpdateTilemaps.Invoke(paths, new object[] { StructureBrain.TYPES.NONE });
        }

        // The partner bought land: the base outline, its grid and the ground weeds have to follow.
        // Records on the new land arrive on their own.
        internal static void ShowLand(int slot)
        {
            PlacementRegion place = PlacementRegion.Instance;
            DLCLandController.Instance.ShowSlot(slot);
            place.Grid.Clear();
            place.GridTileLookup.Clear();
            place.CreateFloodFill();
            foreach (Structure structure in Structure.Structures)
            {
                StructuresData data = structure != null ? structure.Structure_Info : null;
                if (data != null && !data.IgnoreGrid && !data.DoesNotOccupyGrid) place.structureBrain.AddStructureToGrid(data);
            }
            Interaction_PurchaseLand.OccupyBridgeArea();
        }

        internal static void Forget(int id) => Stock.Remove(id);
        internal static void Clear() => Stock.Clear();
    }
}
