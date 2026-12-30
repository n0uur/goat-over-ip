using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    public enum StructureLayer : byte
    {
        /// <summary>Stands wherever it was dropped and blocks nothing: corpses, meals, poop, objects without a tile.</summary>
        Loose = 0,
        /// <summary>Trees, rocks, weeds. They need a free tile, but a building may be placed over them.</summary>
        Obstruction = 1,
        Building = 2
    }

    /// <summary>What a structure record occupies.</summary>
    public struct StructureSite
    {
        public int Id;
        public int Type;
        public StructureLayer Layer;
        /// <summary>The building grid it belongs to. A location can have several.</summary>
        public int RegionX;
        public int RegionY;
        public int GridX;
        public int GridY;
        public int Width;
        public int Height;
        public float X;
        public float Y;
        public bool SceneObject;
        /// <summary>The dead follower lying here, or 0.</summary>
        public int Corpse;

        public bool Overlaps(in StructureSite other) =>
            RegionX == other.RegionX && RegionY == other.RegionY
            && GridX < other.GridX + other.Width && other.GridX < GridX + Width
            && GridY < other.GridY + other.Height && other.GridY < GridY + Height;

        /// <summary>
        /// Uses the records and not the native grid, because the grid only learns about a structure once its
        /// prefab has loaded, and two players can build on one tile before that.
        /// </summary>
        public bool Blocks(in StructureSite claim)
        {
            if (Layer == StructureLayer.Loose || claim.Layer == StructureLayer.Loose) return false;
            if (Layer == StructureLayer.Obstruction && claim.Layer == StructureLayer.Building) return false;
            return Overlaps(claim);
        }

        public bool IsTwinOf(in StructureSite claim)
        {
            if (claim.Corpse != 0) return Corpse == claim.Corpse;
            float dx = X - claim.X, dy = Y - claim.Y;
            return claim.SceneObject && Type == claim.Type && dx * dx + dy * dy < 0.0025f;
        }
    }

    /// <summary>Host-side decisions about structures the client built or moved.</summary>
    public sealed class StructureBook
    {
        private readonly HashSet<int> _removed = new HashSet<int>();

        /// <summary>A finished upgrade returns under the ID of the building it replaced.</summary>
        public void Added(int id) => _removed.Remove(id);
        public void Removed(int id) => _removed.Add(id);
        public bool WasRemoved(int id) => _removed.Contains(id);
        public void Clear() => _removed.Clear();

        public StructureVerdict Judge(in StructureSite claim, int replacesId, IEnumerable<StructureSite> standing, out int twinId)
        {
            twinId = StructureRecord.None;
            if (_removed.Contains(claim.Id)) return StructureVerdict.Gone;
            bool replacedStands = replacesId == StructureRecord.None, blocked = false;
            foreach (StructureSite site in standing)
            {
                if (site.Id == claim.Id) return StructureVerdict.Duplicate;
                if (site.IsTwinOf(claim)) twinId = site.Id;
                if (site.Id == replacesId) replacedStands = true;
                else if (site.Blocks(claim)) blocked = true;
            }
            if (twinId != StructureRecord.None) return StructureVerdict.Twin;
            return blocked || !replacedStands ? StructureVerdict.Blocked : StructureVerdict.Accepted;
        }

        public static bool CanMove(in StructureSite moved, IEnumerable<StructureSite> standing)
        {
            foreach (StructureSite site in standing)
                if (site.Id != moved.Id && site.Blocks(moved)) return false;
            return true;
        }
    }

    /// <summary>
    /// The client's own builds and removals the host has not answered yet. They must survive a manifest that was
    /// written before the host heard of them.
    /// </summary>
    public sealed class StructureClaims
    {
        private readonly HashSet<int> _built = new HashSet<int>();
        private readonly HashSet<int> _removed = new HashSet<int>();

        public void Built(int id)
        {
            _removed.Remove(id);
            _built.Add(id);
        }

        /// <summary>A build that is still unanswered stays open: its verdict will come, and by then it no longer matters.</summary>
        public void Removed(int id) => _removed.Add(id);

        public bool IsRemoved(int id) => _removed.Contains(id);
        public void SettleBuild(int id) => _built.Remove(id);
        public void SettleRemoval(int id) => _removed.Remove(id);

        public void Clear()
        {
            _built.Clear();
            _removed.Clear();
        }

        /// <summary>Compares the client's records at one location with the host's.</summary>
        public void Reconcile(IEnumerable<StructureManifestEntry> host, IEnumerable<StructureManifestEntry> local, List<int> surplus, List<int> wanted)
        {
            var mine = new Dictionary<int, StructureManifestEntry>();
            foreach (StructureManifestEntry entry in local) mine[entry.Id] = entry;
            foreach (StructureManifestEntry entry in host)
            {
                bool known = mine.TryGetValue(entry.Id, out StructureManifestEntry own);
                mine.Remove(entry.Id);
                if (_removed.Contains(entry.Id)) continue;
                if (!known || !own.Matches(entry)) wanted.Add(entry.Id);
            }
            foreach (int id in mine.Keys) if (!_built.Contains(id)) surplus.Add(id);
        }
    }

    /// <summary>
    /// Holds back changes to a structure the local player has in hand, in order, until they let go of it.
    /// </summary>
    public sealed class HeldChanges<T>
    {
        private readonly Dictionary<int, Queue<T>> _held = new Dictionary<int, Queue<T>>();

        public int Count => _held.Count;
        public void Clear() => _held.Clear();

        /// <summary>Returns true when the change has to wait. Later changes to the same structure wait behind it.</summary>
        public bool Hold(int id, bool busy, T change)
        {
            bool waiting = _held.TryGetValue(id, out Queue<T> queue);
            if (!busy && !waiting) return false;
            if (!waiting) _held[id] = queue = new Queue<T>();
            queue.Enqueue(change);
            return true;
        }

        /// <summary>Everything that waited for structures nobody holds any more.</summary>
        public List<T> Release(System.Func<int, bool> busy)
        {
            var ready = new List<T>();
            if (_held.Count == 0) return ready;
            foreach (int id in new List<int>(_held.Keys))
            {
                if (busy(id)) continue;
                ready.AddRange(_held[id]);
                _held.Remove(id);
            }
            return ready;
        }
    }
}
