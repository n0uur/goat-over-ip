using System;
using System.Collections.Generic;
using System.Reflection;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using HarmonyLib;
using Lamb.UI;
using MMTools;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // Things the game shows only on the machine they happen on, although both players would see them on a shared screen.
    public sealed class PartnerViews
    {
        private enum Message : byte { Fight = 1, FightOver, MysticLight, Line, Found, Orb, Lightning, LightningOver }

        private const float LineInterval = 1f / 15f, LineSilence = 1f, FoundPatience = 30f;
        private static readonly FieldInfo Hooks = AccessTools.Field(typeof(Interaction_Fishing), "fishingHooks");
        private static readonly FieldInfo Lines = AccessTools.Field(typeof(Interaction_Fishing), "fishingLines");
        private static readonly FieldInfo Overlay = AccessTools.Field(typeof(Interaction_MysticShop), "LUTOverlay");

        private struct Find
        {
            public UINewItemOverlayController.TypeOfCard Card;
            public int Building, Clothing, Item;
            public string Skin;
            public float Until;
        }

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;

        private Vector3? _fight;
        private HUD_Manager _fightShownOn;
        private Interaction_MysticShop _shop;
        private int _light, _partnerLight;
        private bool _casting;
        private float _nextLine, _lineSeen;
        private Find? _found;

        /// <summary>For the trial.</summary>
        internal Vector3? Fight => _fight;
        internal bool PartnerLineShown { get; private set; }
        internal int OrbsShown { get; private set; }

        public PartnerViews(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send)
        {
            _runtime = runtime;
            _send = send;
        }

        private bool Connected => _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;
        private PlayerFarming Local => _runtime.RemotePlayers.LocalPlayer;
        private PlayerFarming Partner => _runtime.RemotePlayers.RemotePlayer;

        private void Send(Message message, Action<NetWriter> write = null, DeliveryMode mode = DeliveryMode.ReliableOrdered)
        {
            if (!Connected) return;
            var w = new NetWriter(PacketType.PartnerView, 48);
            w.WriteByte((byte)message);
            write?.Invoke(w);
            _send(w.ToArray(), mode);
        }

        public void Handle(NetReader r)
        {
            switch ((Message)r.ReadByte())
            {
                case Message.Fight:
                    Vector3 where = EncounterValues.ReadVector3(r);
                    if (_runtime.Session.IsHost) return;
                    _fight = where;
                    _fightShownOn = null;
                    break;
                case Message.FightOver:
                    if (_runtime.Session.IsHost) return;
                    _fight = null;
                    HUD_Manager.Instance?.ClearFightingTarget();
                    break;
                case Message.Lightning:
                    int follower = r.ReadInt32();
                    Vector3 ground = EncounterValues.ReadVector3(r);
                    if (_runtime.Session.IsHost) return;
                    _struck = follower;
                    _lightning = ground;
                    _lightningShownOn = null;
                    break;
                case Message.LightningOver:
                    if (_runtime.Session.IsHost) return;
                    _lightning = null;
                    HUD_Manager.Instance?.ClearLightningTarget();
                    break;
                case Message.MysticLight:
                    ShowLight(r.ReadByte());
                    break;
                case Message.Line:
                    bool shown = r.ReadBool();
                    ShowLine(shown, EncounterValues.ReadVector3(r));
                    break;
                case Message.Orb:
                    ShowOrb(r);
                    break;
                case Message.Found:
                    _found = new Find
                    {
                        Card = (UINewItemOverlayController.TypeOfCard)r.ReadByte(), Building = r.ReadInt32(), Clothing = r.ReadInt32(), Item = r.ReadInt32(),
                        Skin = r.ReadString(), Until = Time.unscaledTime + FoundPatience
                    };
                    break;
            }
        }

        public void Tick()
        {
            if (!Connected) return;
            if (!_runtime.Session.IsHost && _fight.HasValue && HUD_Manager.Instance != null && _fightShownOn != HUD_Manager.Instance)
            {
                _fightShownOn = HUD_Manager.Instance;
                _fightShownOn.SetFightingTarget(new HUD_Manager.FightingTarget(_fight.Value));
            }
            if (!_runtime.Session.IsHost && _lightning.HasValue && HUD_Manager.Instance != null && _lightningShownOn != HUD_Manager.Instance)
            {
                _lightningShownOn = HUD_Manager.Instance;
                Follower struck = _struck >= 0 ? FollowerManager.FindFollowerByID(_struck) : null;
                _lightningShownOn.SetLightningTarget(struck != null ? new SeasonsManager.LightningTarget(struck) : new SeasonsManager.LightningTarget(_lightning.Value));
            }
            TickLight();
            TickLine();
            TickFound();
        }

        public void Resync()
        {
            if (_runtime.Session.IsHost && _fight.HasValue) SendFight();
            if (_runtime.Session.IsHost && _lightning.HasValue) SendLightning();
            _light = 0;
        }

        public void LeaveScene()
        {
            _light = _partnerLight = 0;
            _shop = null;
            _found = null;
        }

        public void Reset()
        {
            ShowLight(0);
            ShowLine(false, default);
            if (!_runtime.Session.IsHost) _fight = _lightning = null;
            _fightShownOn = _lightningShownOn = null;
            _casting = false;
            LeaveScene();
        }

        // ---------------- TWO FOLLOWERS FIGHT ----------------

        // Only the host's followers decide anything, so only the host's game learns of it.
        internal void OnFight(HUD_Manager.FightingTarget target)
        {
            if (_runtime.Session.IsClient) return;
            bool had = _fight.HasValue;
            _fight = target?.Position;
            if (target != null) SendFight();
            else if (had) Send(Message.FightOver);
        }

        private void SendFight() => Send(Message.Fight, w => EncounterValues.Write(w, _fight.Value));

        // ---------------- LIGHTNING IS ABOUT TO STRIKE ----------------

        private Vector3? _lightning;
        private int _struck = -1;
        private HUD_Manager _lightningShownOn;

        /// <summary>For the trial.</summary>
        internal Vector3? Lightning => _lightning;

        // The weather is the host's as well.
        internal void OnLightning(SeasonsManager.LightningTarget target)
        {
            if (_runtime.Session.IsClient) return;
            bool had = _lightning.HasValue;
            _struck = target?.FollowerID ?? -1;
            // The game lifts the place a little each time it is asked for.
            _lightning = target == null ? (Vector3?)null : target.Position - new Vector3(0f, 0f, target.IsDynamic ? -1.5f : -2f);
            if (target != null) SendLightning();
            else if (had) Send(Message.LightningOver);
        }

        private void SendLightning() => Send(Message.Lightning, w =>
        {
            w.WriteInt32(_struck);
            EncounterValues.Write(w, _lightning.Value);
        });

        // ---------------- WHAT LIES OUTSIDE OF THE SCREEN ----------------

        /// <summary>The pointers leave once the first player is near, who is the Lamb on every machine. Here it is whoever sits at it.</summary>
        internal static PlayerFarming Nearby(List<PlayerFarming> players, int index)
        {
            MultiplayerRuntime runtime = Plugin.Runtime;
            PlayerFarming local = runtime?.Session?.IsActive == true ? runtime.RemotePlayers?.LocalPlayer : null;
            return index == 0 && local != null ? local : players[index];
        }

        // ---------------- THE MYSTIC SELLER ----------------

        internal void Watch(Interaction_MysticShop shop) => _shop = shop;

        private static GameObject Lut(Interaction_MysticShop shop) => (GameObject)Overlay.GetValue(shop);

        private void TickLight()
        {
            if (_shop == null) return;
            int now = (_shop.LightingOverrideAngry.activeSelf ? 1 : 0) | (Lut(_shop).activeSelf ? 2 : 0);
            now &= ~_partnerLight;
            if (now == _light) return;
            _light = now;
            Send(Message.MysticLight, w => w.WriteByte((byte)now));
        }

        private void ShowLight(int light)
        {
            int before = _partnerLight;
            if (_shop == null || light == before) return;
            _partnerLight = light;
            if (((light ^ before) & 1) != 0)
            {
                _shop.LightingOverrideAngry.SetActive((light & 1) != 0);
                if ((light & 1) != 0) CameraManager.instance.ShakeCameraForDuration(1f, 1.2f, 0.25f);
            }
            if (((light ^ before) & 2) != 0) Lut(_shop).SetActive((light & 2) != 0);
        }

        // ---------------- FISHING ----------------

        // Alone, each player uses the first of the spot's two lines. The second one is free for the partner's.
        private void TickLine()
        {
            if (PartnerLineShown && Time.unscaledTime - _lineSeen > LineSilence) ShowLine(false, default);
            Interaction_Fishing spot = Interaction_Fishing.Instance;
            bool casting = spot != null && ((Transform[])Lines.GetValue(spot))[0].gameObject.activeSelf;
            if (!casting && !_casting || casting && Time.unscaledTime < _nextLine) return;
            _casting = casting;
            _nextLine = Time.unscaledTime + LineInterval;
            Vector3 hook = casting ? ((Transform[])Hooks.GetValue(spot))[0].position : default;
            Send(Message.Line, w =>
            {
                w.WriteBool(casting);
                EncounterValues.Write(w, hook);
            });
        }

        private void ShowLine(bool shown, Vector3 hook)
        {
            Interaction_Fishing spot = Interaction_Fishing.Instance;
            PlayerFarming partner = Partner;
            if (spot == null || shown && (partner == null || !partner.gameObject.activeInHierarchy))
            {
                PartnerLineShown = false;
                return;
            }
            if (!shown && !PartnerLineShown) return;
            _lineSeen = Time.unscaledTime;
            PartnerLineShown = shown;
            if (shown)
            {
                spot.curvedLinePoint[1].lockToGameObject = partner.FishingLineBone;
                ((Transform[])Hooks.GetValue(spot))[1].position = hook;
            }
            ((Transform[])Hooks.GetValue(spot))[1].gameObject.SetActive(shown);
            ((Transform[])Lines.GetValue(spot))[1].gameObject.SetActive(shown);
        }

        // ---------------- DEVOTION ----------------

        // Orbs fly into a shrine when followers have prayed, which only the host's do, and to a player who collects them, levels a follower
        // up or picks something. Each time only the machine it happens on draws them.
        private const int MostOrbs = 30;
        private const float SameOrb = 1f;
        private readonly Queue<KeyValuePair<float, Vector3>> _ownOrbs = new Queue<KeyValuePair<float, Vector3>>();
        private bool _showingOrb;
        private int _orbs;
        private float _orbsSince;

        // Crusades and ceremonies have orbs of their own, which LootSyncService and SermonShow take care of.
        private static bool OrbsHere => PlayerFarming.Location != FollowerLocation.None && PlayerFarming.Location != FollowerLocation.Church && !EncounterSyncService.InDungeon;

        private bool DrewItself(Vector3 from)
        {
            while (_ownOrbs.Count > 0 && Time.unscaledTime - _ownOrbs.Peek().Key > SameOrb) _ownOrbs.Dequeue();
            foreach (KeyValuePair<float, Vector3> own in _ownOrbs) if (Vector3.Distance(own.Value, from) < 0.3f) return true;
            return false;
        }

        internal void OnOrb(GameObject target, Vector3 from, Color color, float scale, float speed)
        {
            if (_showingOrb || target == null || !Connected || !OrbsHere) return;
            _ownOrbs.Enqueue(new KeyValuePair<float, Vector3>(Time.unscaledTime, from));
            // What a shared scene shows is played on both machines already.
            if (_runtime.CutsceneSync.IsRunningShared || _runtime.CutsceneSync.IsMirroring || !_runtime.Arrival.Over || Partner == null || !Partner.gameObject.activeInHierarchy) return;
            // Holding the button long enough empties a full shrine within a second.
            if (Time.unscaledTime - _orbsSince > 1f)
            {
                _orbsSince = Time.unscaledTime;
                _orbs = 0;
            }
            if (++_orbs > MostOrbs) return;
            PlayerFarming player = target.GetComponentInParent<PlayerFarming>();
            Vector3 to = target.transform.position;
            // Most fly to the head, some to the feet.
            bool head = player != null && player.CameraBone != null && player.CameraBone == target;
            Send(Message.Orb, w =>
            {
                w.WriteByte((byte)(player == null ? 0 : player.isLamb ? 1 : 2));
                w.WriteBool(head);
                EncounterValues.Write(w, to);
                EncounterValues.Write(w, from);
                foreach (float value in new[] { color.r, color.g, color.b, color.a, scale, speed }) w.WriteSingle(value);
            });
        }

        private void ShowOrb(NetReader r)
        {
            byte who = r.ReadByte();
            bool head = r.ReadBool();
            Vector3 to = EncounterValues.ReadVector3(r), from = EncounterValues.ReadVector3(r);
            var color = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            float scale = r.ReadSingle(), speed = r.ReadSingle();
            if (!OrbsHere || PlayerFarming.Instance == null || MMTransition.IsPlaying || DrewItself(from)) return;
            PlayerFarming player = who == 0 ? null : PlayerFarming.players.Find(one => one != null && one.isLamb == (who == 1));
            if (who != 0 && player == null) return;
            _showingOrb = true;
            // Only for show: the devotion itself is counted where it was given or taken.
            try
            {
                if (player != null) SoulCustomTarget.Create(head && player.CameraBone != null ? player.CameraBone : player.gameObject, from, color, null, scale, speed);
                else SoulCustomTarget.Create(to, from, color, null, scale, speed);
            }
            finally { _showingOrb = false; }
            OrbsShown++;
        }

        // ---------------- BLUEPRINTS AND OTHER FINDS ----------------

        internal void OnFound(FoundItemPickUp item, InventoryItem.ITEM_TYPE type, string skin)
        {
            // Without a building the menu picks one itself, and the overlay is what remembers it.
            int building = (int)item.DecorationType;
            if (item.typeOfCard == UINewItemOverlayController.TypeOfCard.Decoration && item.DecorationType == StructureBrain.TYPES.NONE)
                foreach (UIMenuBase menu in UIMenuBase.ActiveMenus)
                    if (menu is UINewItemOverlayController overlay) building = (int)overlay.pickedBuilding;
            Send(Message.Found, w =>
            {
                w.WriteByte((byte)item.typeOfCard);
                w.WriteInt32(building);
                w.WriteInt32((int)item.clothingType);
                w.WriteInt32((int)type);
                w.WriteString(skin ?? string.Empty);
            });
        }

        // The partner's find is this cult's find. It waits for a calm moment.
        private void TickFound()
        {
            if (!_found.HasValue) return;
            Find find = _found.Value;
            if (Time.unscaledTime > find.Until)
            {
                _found = null;
                return;
            }
            PlayerFarming local = Local;
            if (local == null || local.IsKnockedOut || local.GoToAndStopping || MMTransition.IsPlaying || LetterBox.IsPlaying || _runtime.NativeSequencePlaying ||
                UIMenuBase.ActiveMenus.Count > 0 || Health.team2.Count > 0 && EncounterSyncService.InDungeon ||
                local.state.CURRENT_STATE != StateMachine.State.Idle && local.state.CURRENT_STATE != StateMachine.State.Moving) return;
            _found = null;
            UINewItemOverlayController overlay = MonoSingleton<UIManager>.Instance.ShowNewItemOverlay();
            Vector3 from = Partner != null && Partner.gameObject.activeInHierarchy ? Partner.transform.position : local.transform.position;
            switch (find.Card)
            {
                case UINewItemOverlayController.TypeOfCard.Decoration:
                    overlay.pickedBuilding = (StructureBrain.TYPES)find.Building;
                    overlay.Show(find.Card, from, pickFromAvailable: false);
                    break;
                case UINewItemOverlayController.TypeOfCard.Outfit:
                    overlay.Show(find.Card, from, (FollowerClothingType)find.Clothing);
                    break;
                case UINewItemOverlayController.TypeOfCard.FollowerSkin:
                    overlay.Show(find.Card, from, find.Skin);
                    break;
                default:
                    overlay.Show(find.Card, from, (InventoryItem.ITEM_TYPE)find.Item);
                    break;
            }
        }
    }
}
