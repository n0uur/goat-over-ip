using System;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using src.UI.Overlays.SermonXPOverlay;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // What followers give during a sermon: white orbs that fly to the crown, the number above each head, and the bar they fill. All of
    // it belongs to the routine of the machine that performs. The other one plays the same native pieces at the same moments.
    internal sealed class SermonShow
    {
        private enum Cue : byte { Bar, First, Second, Flash, HideBar, Counter, NoBar, Heads, Head, NoHeads, Orb }

        private readonly Action<Action<NetWriter>> _send;
        private readonly Func<bool> _performs, _watches;
        private UIDoctrineBar _bar, _barCopy;
        private UISermonXPOverlayController _heads, _headsCopy;

        internal SermonShow(Action<Action<NetWriter>> send, Func<bool> performs, Func<bool> watches)
        {
            _send = send;
            _performs = performs;
            _watches = watches;
        }

        /// <summary>For the trial.</summary>
        internal int OrbsShown { get; private set; }
        internal bool ShowsBar => _barCopy != null && _barCopy.Container.anchoredPosition.y > 0f;
        internal int HeadsShown => _headsCopy != null ? _headsCopy.GetAllItems().Count : 0;

        // ---------------- PERFORMING ----------------

        internal void OnBar(UIDoctrineBar bar, float xp, SermonCategory category)
        {
            if (!_performs()) return;
            _bar = bar;
            Send(Cue.Bar, w => { w.WriteSingle(xp); w.WriteInt32((int)category); });
        }

        internal void OnFirst(UIDoctrineBar bar, float xp, float duration) => OnFill(bar, Cue.First, xp, duration);
        internal void OnSecond(UIDoctrineBar bar, float xp, float duration) => OnFill(bar, Cue.Second, xp, duration);
        internal void OnFlash(UIDoctrineBar bar, float delay, float duration) => OnFill(bar, Cue.Flash, delay, duration);

        private void OnFill(UIDoctrineBar bar, Cue cue, float value, float duration)
        {
            if (bar == _bar && _bar != null) Send(cue, w => { w.WriteSingle(value); w.WriteSingle(duration); });
        }

        internal void OnHideBar(UIDoctrineBar bar)
        {
            if (bar == _bar && _bar != null) Send(Cue.HideBar, null);
        }

        internal void OnCounter(UIDoctrineBar bar, int count)
        {
            if (bar == _bar && _bar != null) Send(Cue.Counter, w => w.WriteInt32(count));
        }

        internal void OnHeads(UISermonXPOverlayController heads, List<FollowerBrain> followers)
        {
            if (heads == _headsCopy || !_performs()) return;
            _heads = heads;
            var ids = new List<int>();
            foreach (FollowerBrain brain in followers) if (brain?.Info != null) ids.Add(brain.Info.ID);
            Send(Cue.Heads, w => CeremonyLists.WriteIds(w, ids));
        }

        internal void OnHead(UISermonXPOverlayController heads, FollowerBrain brain, int left)
        {
            if (heads == _heads && _heads != null && brain?.Info != null) Send(Cue.Head, w => { w.WriteInt32(brain.Info.ID); w.WriteInt32(left); });
        }

        internal void OnOrb(GameObject target, Vector3 from, Color color, float scale, float speed)
        {
            if (target == null || !_performs()) return;
            PlayerFarming player = target.GetComponentInParent<PlayerFarming>();
            if (player == null) return;
            bool crown = player.CrownBone != null && player.CrownBone.gameObject == target;
            Send(Cue.Orb, w =>
            {
                w.WriteBool(player.isLamb);
                w.WriteBool(crown);
                foreach (float value in new[] { from.x, from.y, from.z, color.r, color.g, color.b, color.a, scale, speed }) w.WriteSingle(value);
            });
        }

        // Native destroys the bar and closes the numbers without a call of its own.
        internal void Tick()
        {
            if (!ReferenceEquals(_bar, null) && _bar == null)
            {
                _bar = null;
                Send(Cue.NoBar, null);
            }
            if (!ReferenceEquals(_heads, null) && (_heads == null || _heads.IsHiding))
            {
                _heads = null;
                Send(Cue.NoHeads, null);
            }
        }

        private void Send(Cue cue, Action<NetWriter> write) => _send(w =>
        {
            w.WriteByte((byte)cue);
            write?.Invoke(w);
        });

        // ---------------- WATCHING ----------------

        internal void Receive(NetReader r)
        {
            var cue = (Cue)r.ReadByte();
            bool watching = _watches();
            switch (cue)
            {
                case Cue.Bar:
                {
                    float xp = r.ReadSingle();
                    var category = (SermonCategory)r.ReadInt32();
                    if (!watching) break;
                    if (_barCopy == null)
                    {
                        GameObject canvas = GameObject.FindWithTag("Canvas"), prefab = Interaction_TempleAltar.Instance != null ? Interaction_TempleAltar.Instance.DoctrineXPPrefab : null;
                        if (canvas == null || prefab == null) break;
                        _barCopy = UnityEngine.Object.Instantiate(prefab, canvas.transform).GetComponent<UIDoctrineBar>();
                    }
                    _barCopy.StartCoroutine(_barCopy.Show(xp, category));
                    break;
                }
                case Cue.First:
                case Cue.Second:
                case Cue.Flash:
                {
                    float value = r.ReadSingle(), duration = r.ReadSingle();
                    if (_barCopy == null) break;
                    _barCopy.StartCoroutine(cue == Cue.First ? _barCopy.UpdateFirstBar(value, duration) : cue == Cue.Second ? _barCopy.UpdateSecondBar(value, duration)
                        : _barCopy.FlashBarRoutine(value, duration));
                    break;
                }
                case Cue.HideBar:
                    if (_barCopy != null) _barCopy.StartCoroutine(_barCopy.Hide());
                    break;
                case Cue.Counter:
                {
                    int count = r.ReadInt32();
                    if (_barCopy != null) _barCopy.SetIncreaseCounter(count);
                    break;
                }
                case Cue.NoBar:
                    DropBar();
                    break;
                case Cue.Heads:
                {
                    var brains = new List<FollowerBrain>();
                    foreach (int id in CeremonyLists.ReadIds(r))
                        if (FollowerBrain.FindBrainByID(id) is FollowerBrain brain) brains.Add(brain);
                    if (!watching) break;
                    DropHeads(immediate: true);
                    _headsCopy = src.Extensions.GameObjectExtensions.Instantiate(MonoSingleton<Lamb.UI.UIManager>.Instance.SermonXPOverlayTemplate);
                    _headsCopy.Show(brains, instant: true);
                    foreach (SermonXPItem item in _headsCopy.GetAllItems()) item.Show();
                    break;
                }
                case Cue.Head:
                {
                    FollowerBrain brain = FollowerBrain.FindBrainByID(r.ReadInt32());
                    int left = r.ReadInt32();
                    if (_headsCopy != null && brain != null) _headsCopy.UpdateXPItem(brain, left);
                    break;
                }
                case Cue.NoHeads:
                    DropHeads(immediate: false);
                    break;
                case Cue.Orb:
                {
                    bool lamb = r.ReadBool(), crown = r.ReadBool();
                    var from = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    var color = new Color(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                    float scale = r.ReadSingle(), speed = r.ReadSingle();
                    PlayerFarming player = watching ? PlayerFarming.players.Find(one => one != null && one.isLamb == lamb) : null;
                    if (player == null) break;
                    OrbsShown++;
                    SoulCustomTarget.Create(crown && player.CrownBone != null ? player.CrownBone.gameObject : player.gameObject, from, color, null, scale, speed);
                    break;
                }
            }
        }

        private void DropBar()
        {
            if (_barCopy != null) UnityEngine.Object.Destroy(_barCopy.gameObject);
            _barCopy = null;
        }

        private void DropHeads(bool immediate)
        {
            if (_headsCopy != null && !_headsCopy.IsHiding) _headsCopy.Hide(immediate);
            _headsCopy = null;
        }

        /// <summary>The ceremony is over, however it ended.</summary>
        internal void Stop()
        {
            DropBar();
            DropHeads(immediate: true);
        }

        internal void End()
        {
            Stop();
            _bar = null;
            _heads = null;
        }
    }
}
