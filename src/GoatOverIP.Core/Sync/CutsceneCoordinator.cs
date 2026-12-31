using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Sync
{
    // Decides which native conversation cameras belong to both players. Names are the outermost
    // native class that called GameManager.OnConversationNew or MMConversation.Play.
    public static class CutscenePolicy
    {
        // At home both players do chores, so only story and ceremonies are shared.
        private static readonly HashSet<string> HomeStory = new HashSet<string>
        {
            "Interaction_SimpleConversation", "Interactioon_RatausLetter", "PlayManualConvo", "SimpleCutscene",
            "Interaction_TempleAltar", "SermonController", "Interaction_DeathCatRitual", "Interaction_FollowerDessentingChoice",
            "Onboarding", "SinOnboardingMenu", "HUD_BlackSoul", "UIHeartsIntro", "SeasonsManager",
            "DLCIntroManager", "DLCFurnanceSequences", "Interaction_DLCShrine", "Interaction_DLCYngyaShrine",
            "WoolhavenYngyaStatue", "WarriorTrioManager", "MysticShopKeeperManager", "Interaction_MysticShop",
            "BaseChainDoor", "BaseGoopDoor", "BreakTempleChain", "Interaction_PurchaseLand", "CustomScene_BaseDemo",
            "DoctrineController", "BiomeBaseManager", "MidasBaseController", "CrownStatueController", "Interaction_CrownStatue"
        };

        // Elsewhere vanilla plays story for the whole screen. These are one player's shop, minigame, chore or pickup.
        private static readonly HashSet<string> Personal = new HashSet<string>
        {
            "Follower", "FollowerManager", "FollowerRecruit", "FollowerTask_FightFollower",
            "interaction_FollowerInteraction", "Interaction_FollowerKitchen",
            "FollowerOutfitShop", "FollowerSkinShop", "ChefShop", "spiderShop", "RatauHomeShop", "PalworldBlacksmith",
            "Interaction_ShopKeeper", "Interaction_PurchasableFleece", "Interaction_JobBoard", "JobBoardFlockadeRewards",
            "ChurchJobRewards", "PlayerChoreXPBarController", "Interaction_CoinGamble", "Interaction_GambleStatue",
            "Interaction_Fishing", "Interaction_FishingHole", "Interaction_Knucklebones", "Interaction_KnucklebonesBuilding",
            "Interaction_Flockade", "Interaction_FlockadeNPC", "Interaction_FlockadePiece", "Interaction_FlockadeMultiplePieces",
            "Interaction_Tailor", "Interaction_BaseTeleporter", "Interaction_Cook", "Interaction_Kitchen", "Interaction_Bed",
            "interaction_CollapsedBed", "Interaction_Poop", "Interaction_Pub", "Interaction_FeastTable", "Interaction_ReserveDrink",
            "Interaction_Drum", "Interaction_PlacementRegion", "Interaction_VideoExport", "Interaction_CatchSpider",
            "Interaction_CatchFireFly", "Interaction_WeaponSelectionPodium", "Interaction_LegendaryWeaponPlinth",
            "Interaction_BrokenWeapon", "Interaction_PickUpLoot", "Interaction_Tarot", "Interaction_KeyPiece",
            "Interaction_PermanentHeart", "Interaction_RelicFish", "FoundItemPickUp", "BeholderEye", "LoreStone", "CritterBird",
            "Meal", "Grave", "PlayerController", "PlayerAbility", "PlayerRelic", "PlayerDoctrineStone", "CoopManager", "CheatConsole"
        };

        public static bool IsShared(string owner, bool atHome)
        {
            if (string.IsNullOrEmpty(owner) || Personal.Contains(owner)) return false;
            return !atHome || HomeStory.Contains(owner) || owner.StartsWith("Ritual", StringComparison.Ordinal);
        }

        // Harmony replaces a patched method with a dynamic one whose only trace of the owner is its name.
        public static string OwnerFromPatchedName(string method)
        {
            if (string.IsNullOrEmpty(method)) return null;
            int end = method.IndexOf("::", StringComparison.Ordinal);
            if (end <= 0) return null;
            // A routine runs in a class of its own inside its owner: Owner+<Routine>d__1::MoveNext.
            int routine = method.LastIndexOf("+<", end, StringComparison.Ordinal);
            if (routine < 0) routine = method.LastIndexOf("/<", end, StringComparison.Ordinal);
            if (routine > 0) end = routine;
            int start = method.LastIndexOfAny(new[] { '<', '.', '+', '/' }, end - 1) + 1;
            return start < end ? method.Substring(start, end - start) : null;
        }

        // Same on both machines for the same dialogue. Pass null for text that is not a localisation
        // term: formatted text differs between players using different languages.
        public static ulong Key(string owner, IEnumerable<string> terms)
        {
            ulong hash = 14695981039346656037UL;
            Mix(ref hash, owner);
            foreach (string term in terms) Mix(ref hash, term);
            return hash;
        }

        private static void Mix(ref ulong hash, string text)
        {
            unchecked
            {
                if (text != null)
                    foreach (char c in text) hash = (hash ^ c) * 1099511628211UL;
                hash = (hash ^ 0xFFFF) * 1099511628211UL;
            }
        }
    }

    // Host only. One dialogue is one line position and at most one answer, whoever opened it first.
    public sealed class CutsceneArbiter
    {
        // A partner still loading or in a menu can join this long after the other player finished.
        public const double RetainSeconds = 60.0;
        // An answer decides the story. It must still be the same one after a slow scene load.
        public const double RetainAnswerSeconds = 120.0;

        private sealed class Dialogue
        {
            public CutsceneLine Line;
            public int Count, Choices;
            public bool EndsInChoice;
            public int Opened, Mirrored, Closed;
            public double TouchedAt;
        }

        private readonly Dictionary<ulong, Dialogue> _dialogues = new Dictionary<ulong, Dialogue>();
        private readonly List<ulong> _expired = new List<ulong>();
        private uint _epoch;

        public CutsceneLine Open(byte player, CutsceneScript script, double now)
        {
            Purge(now);
            int bit = 1 << player;
            // Opening natively what this player only had mirrored continues it; opening it twice is a new run.
            if (!_dialogues.TryGetValue(script.Key, out Dialogue d) || (d.Opened & ~d.Mirrored & bit) != 0)
            {
                d = new Dialogue
                {
                    Line = new CutsceneLine { Key = script.Key, Epoch = ++_epoch, Position = script.Position, Answer = -1 },
                    Count = script.Entries.Count,
                    Choices = script.ChoiceCount,
                    EndsInChoice = script.EndsInChoice
                };
                _dialogues[script.Key] = d;
            }
            d.Opened |= bit;
            d.Mirrored &= ~bit;
            d.Closed &= ~bit;
            d.TouchedAt = now;
            if (player == ProtocolConstants.HostPlayerId) d.Line.HostNative = true;
            return d.Line;
        }

        public bool Join(byte player, ulong key, double now, out CutsceneLine line)
        {
            if (!_dialogues.TryGetValue(key, out Dialogue d))
            {
                line = default;
                return false;
            }
            int bit = 1 << player;
            if ((d.Opened & bit) == 0) d.Mirrored |= bit;
            d.Opened |= bit;
            d.TouchedAt = now;
            line = d.Line;
            return true;
        }

        // False when this dialogue is not arbitrated here (any more) and the caller must release it.
        // An outdated position is not an error: both players pressed, the first press won.
        public bool Advance(ulong key, uint epoch, int from, double now, out CutsceneLine line)
        {
            if (!Find(key, epoch, now, out Dialogue d, out line)) return false;
            if (from == d.Line.Position && from < d.Count && !(d.EndsInChoice && from == d.Count - 1)) d.Line.Position++;
            line = d.Line;
            return true;
        }

        public bool Answer(ulong key, uint epoch, int answer, double now, out CutsceneLine line)
        {
            if (!Find(key, epoch, now, out Dialogue d, out line)) return false;
            if (d.Line.Answer < 0 && d.Line.Position == d.Count - 1 && answer >= 0 && answer < d.Choices) d.Line.Answer = answer;
            line = d.Line;
            return true;
        }

        public void Close(byte player, ulong key, uint epoch)
        {
            if (!_dialogues.TryGetValue(key, out Dialogue d) || (epoch != 0 && epoch != d.Line.Epoch)) return;
            d.Closed |= 1 << player;
            if (d.Closed == (1 << ProtocolConstants.MaxPlayers) - 1) _dialogues.Remove(key);
        }

        // The host's own copies are gone, but the partner may still be answering one of them.
        public void LeaveScene(byte player, double now)
        {
            foreach (KeyValuePair<ulong, Dialogue> pair in _dialogues)
            {
                pair.Value.Closed |= 1 << player;
                if (pair.Value.Closed == (1 << ProtocolConstants.MaxPlayers) - 1) _expired.Add(pair.Key);
                else pair.Value.TouchedAt = now;
            }
            foreach (ulong key in _expired) _dialogues.Remove(key);
            _expired.Clear();
        }

        public void Clear() => _dialogues.Clear();

        private bool Find(ulong key, uint epoch, double now, out Dialogue d, out CutsceneLine line)
        {
            line = default;
            if (!_dialogues.TryGetValue(key, out d) || (epoch != 0 && epoch != d.Line.Epoch)) return false;
            d.TouchedAt = now;
            return true;
        }

        private void Purge(double now)
        {
            foreach (KeyValuePair<ulong, Dialogue> pair in _dialogues)
                if (pair.Value.Closed != 0 &&
                    now - pair.Value.TouchedAt > (pair.Value.Line.Answer >= 0 ? RetainAnswerSeconds : RetainSeconds)) _expired.Add(pair.Key);
            foreach (ulong key in _expired) _dialogues.Remove(key);
            _expired.Clear();
        }
    }

    public enum CutscenePress : byte { Local, Send, Wait }

    // Either machine's view of the one dialogue it is showing.
    public sealed class CutsceneCursor
    {
        // The host may be loading or gone. Never leave a player stuck in a dialogue.
        public const double ReplyTimeoutSeconds = 3.0;

        private ulong _lastKey;
        private uint _lastEpoch;
        private double _pendingSince;
        private int _pendingFrom = -1;

        public bool IsOpen { get; private set; }
        public bool Released { get; private set; }
        public ulong Key { get; private set; }
        public uint Epoch { get; private set; }
        public int Position { get; private set; }
        public int Answer { get; private set; } = -1;
        public bool HostNative { get; private set; }

        public void Open(ulong key, int position)
        {
            Close();
            IsOpen = true;
            Key = key;
            Position = position;
        }

        // finished: this run is over here, so its late lines are stale. A mirrored copy that native
        // takes over is not finished.
        public void Close(bool finished = true)
        {
            if (finished && IsOpen && Epoch != 0)
            {
                _lastKey = Key;
                _lastEpoch = Epoch;
            }
            IsOpen = Released = HostNative = false;
            Epoch = 0;
            Position = 0;
            Answer = _pendingFrom = -1;
        }

        public bool Apply(CutsceneLine line)
        {
            if (!IsOpen || Released || line.Key != Key) return false;
            // A late line of the previous run must not fast-forward a repeat of the same dialogue.
            if (Epoch == 0 ? line.Key == _lastKey && line.Epoch <= _lastEpoch : line.Epoch != Epoch) return false;
            Epoch = line.Epoch;
            if (line.Position > Position) Position = line.Position;
            if (line.Answer >= 0) Answer = line.Answer;
            HostNative = line.HostNative;
            return true;
        }

        public void Release(ulong key, uint epoch)
        {
            if (IsOpen && key == Key && (epoch == 0 || epoch == Epoch)) Released = true;
        }

        // shown is the native line index on this machine. An irreversible answer is never taken alone: it is
        // asked for again until the host decides, releases the dialogue or the session ends.
        public CutscenePress Press(int shown, double now, bool irreversible = false)
        {
            if (!IsOpen || Released) return CutscenePress.Local;
            if (shown < Position || Answer >= 0) return CutscenePress.Wait;
            if (_pendingFrom != shown)
            {
                _pendingFrom = shown;
                _pendingSince = now;
                return CutscenePress.Send;
            }
            if (now - _pendingSince < ReplyTimeoutSeconds) return CutscenePress.Wait;
            if (irreversible)
            {
                _pendingSince = now;
                return CutscenePress.Send;
            }
            Released = true;
            return CutscenePress.Local;
        }

        public void Reset()
        {
            Close();
            _lastKey = 0;
            _lastEpoch = 0;
        }
    }

    // Which scene changes are part of the shared story. Everything else is one player's private trip.
    public static class StoryTravelRule
    {
        private static readonly HashSet<string> Never = new HashSet<string> { "", "-1", "Main Menu", "DemoOver" };
        private static readonly HashSet<string> Story = new HashSet<string> { "QuoteScreen", "Credits", "Woolhaven Intro", "Game Biome Intro" };
        // Hubs that only look like dungeons by name.
        private static readonly HashSet<string> Hubs = new HashSet<string> { "Dungeon Ratau Home", "Dungeon Decoration Shop 1" };

        public static bool IsStory(string scene) => Story.Contains(scene);
        public static bool IsDungeon(string scene) => scene.StartsWith("Dungeon", StringComparison.Ordinal) && !Hubs.Contains(scene);

        public static bool TakesBoth(string from, string to)
        {
            if (from == null || to == null || Never.Contains(from) || Never.Contains(to)) return false;
            return IsStory(from) || IsStory(to) || IsDungeon(from) || IsDungeon(to);
        }
    }

    public enum TravelStep : byte { None, Wait, Follow }

    // One machine's view of the partner's story travel. When both run the native sequence that ends in the same
    // scene, nobody is moved twice; when only one does, the other follows.
    public sealed class TravelBook
    {
        public const double Grace = 0.75;
        // A sequence that is still playing here normally ends in the same scene by itself.
        public const double SequenceGrace = 8.0;
        public const double GiveUpSeconds = 120.0;

        private StoryTravel _pending;
        private bool _has, _loaded;
        private uint _lastSent, _lastSeen;
        private string _own;
        private double _at;

        public StoryTravel Pending => _pending;
        public bool HasPending => _has;

        public StoryTravel Announce(StoryTravel travel)
        {
            travel.Id = ++_lastSent;
            _own = travel.Scene;
            return travel;
        }

        // False when it is stale, repeated, or loses against the host's own destination.
        public bool Receive(StoryTravel travel, bool fromHost, double now)
        {
            if (travel.Id <= _lastSeen) return false;
            _lastSeen = travel.Id;
            if (!fromHost && _own != null && _own != travel.Scene) return false;
            _pending = travel;
            _has = true;
            _loaded = false;
            _at = now;
            return true;
        }

        public void SceneLoaded()
        {
            _own = null;
            _loaded = true;
        }

        public TravelStep Step(string scene, bool transitionPlaying, bool sequenceRunning, double now)
        {
            if (!_has) return TravelStep.None;
            if (scene == _pending.Scene && (_loaded || _pending.Scene != _pending.FromScene) || now - _at > GiveUpSeconds)
            {
                _has = false;
                return TravelStep.None;
            }
            if (transitionPlaying) return TravelStep.Wait;
            double grace = scene == "QuoteScreen" || scene == "Credits" ? 0 : sequenceRunning ? SequenceGrace : Grace;
            if (now - _at < grace) return TravelStep.Wait;
            _has = false;
            return TravelStep.Follow;
        }

        public void Reset()
        {
            _has = _loaded = false;
            _lastSent = _lastSeen = 0;
            _own = null;
        }
    }

    // Keeps the first machine in an ending scene until the slower one has loaded it too.
    public sealed class SceneBarrier
    {
        public const double MaxWaitSeconds = 45.0;
        private double _enteredAt;

        public void Enter(double now) => _enteredAt = now;

        public bool MayLeave(string scene, string partnerScene, double now) =>
            partnerScene == scene || now - _enteredAt >= MaxWaitSeconds;
    }
}
