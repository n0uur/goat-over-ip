using System.Collections.Generic;

namespace GoatOverIP.Plugin.Runtime
{
    // The game sets "this cult has Woolhaven" anew whenever it loads, from what the account owns. As long as nothing of Woolhaven has
    // begun, a cult without it is the base game, and that is what an owner and somebody who does not own it play together.
    internal static class Woolhaven
    {
        private static bool _aside;

        /// <summary>The seasons, its places and land. From here on the cult cannot do without it.</summary>
        internal static bool HasBegun
        {
            get
            {
                DataManager cult = DataManager.Instance;
                return cult.MetaData.ActivatedMajorDLC || cult.SeasonsActive || cult.OnboardedDLCEntrance || cult.LandPurchased != -1;
            }
        }

        /// <summary>One of the two does not own it.</summary>
        internal static bool IsAside => _aside || Plugin.Runtime?.Session?.IsClient == true && !GameManager.AuthenticateMajorDLC();

        // The first gifts at the shrine give a ritual and a few decorations before Woolhaven begins. Those stay with the one who owns it:
        // the other sees them, but cannot choose them.
        private static HashSet<StructureBrain.TYPES> _decorations;

        /// <summary>A guest who does not own it cannot build its decorations.</summary>
        internal static bool Withholds(StructureBrain.TYPES type)
        {
            if (Plugin.Runtime?.Session?.IsClient != true) return false;
            _decorations ??= new HashSet<StructureBrain.TYPES>(DataManager.DecorationsForType(DataManager.DecorationType.Major_DLC));
            return _decorations.Contains(type) && !GameManager.AuthenticateMajorDLC();
        }

        /// <summary>The host's list of rituals has those of Woolhaven, here and where the guest looks on. The guest's own does not.</summary>
        internal static bool ShowsRituals(bool partners)
        {
            if (!IsAside) return false;
            return Plugin.Runtime.Session.IsHost ? !partners && GameManager.AuthenticateMajorDLC() : partners;
        }

        /// <summary>Host, once a guest is let in and before the cult is sent. True when there was something to put aside.</summary>
        internal static bool PutAside()
        {
            if (Plugin.Runtime.Session.GetPrimaryRemote()?.OwnsWoolhaven != false) return false;
            _aside = true;
            bool had = DataManager.Instance.MAJOR_DLC;
            DataManager.Instance.MAJOR_DLC = false;
            return had;
        }

        /// <summary>The guest is gone, or nobody is hosted any more.</summary>
        internal static void TakeBack()
        {
            if (!_aside) return;
            _aside = false;
            if (DataManager.Instance != null && GameManager.AuthenticateMajorDLC()) DataManager.Instance.MAJOR_DLC = true;
        }
    }
}
