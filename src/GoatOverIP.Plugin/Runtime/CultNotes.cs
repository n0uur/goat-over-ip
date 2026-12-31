using System;
using System.Collections;
using System.Collections.Generic;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using HarmonyLib;
using src.Extensions;
using UnityEngine;

namespace GoatOverIP.Plugin.Runtime
{
    // The game says who died, who is angry, who joined and what that cost where it happens: the life of the cult on the host's machine, what
    // a player does on theirs. The other gets the outcome as data, and here the words for it.
    internal sealed class CultNotes
    {
        internal enum Kind : byte { Faith, Follower, Relationship, Words, Terms, Screen }

        internal struct Note
        {
            public Kind Kind;
            public string Term;
            public int Type, Flair, First, Second, FirstLook, SecondLook;
            public float Delta;
            public string[] Args;

            public string Key => $"{Kind}/{Term}/{Type}/{First}/{Second}/{(Args != null && Args.Length > 0 ? Args[0] : null)}";
        }

        // Sometimes both games say it, one a moment before the other.
        private const float SameNews = 6f, Patience = 4f;

        private static readonly AccessTools.FieldRef<NotificationCentre, NotificationFollower> FollowerTemplate =
            AccessTools.FieldRefAccess<NotificationCentre, NotificationFollower>("_followerNotificationTemplate");
        private static readonly AccessTools.FieldRef<NotificationCentre, RectTransform> Container =
            AccessTools.FieldRefAccess<NotificationCentre, RectTransform>("_notificationContainer");
        private static readonly AccessTools.FieldRef<NotificationCentre, bool> Shown = AccessTools.FieldRefAccess<NotificationCentre, bool>("isNotificationsShown");

        private readonly MultiplayerRuntime _runtime;
        private readonly Action<byte[], DeliveryMode> _send;
        private readonly List<Note> _news = new List<Note>();
        private readonly List<KeyValuePair<float, Note>> _heard = new List<KeyValuePair<float, Note>>();
        private readonly Dictionary<string, float> _own = new Dictionary<string, float>(), _theirs = new Dictionary<string, float>();
        private bool _playing;

        /// <summary>For the trial.</summary>
        internal List<string> Told { get; } = new List<string>();

        internal CultNotes(MultiplayerRuntime runtime, Action<byte[], DeliveryMode> send)
        {
            _runtime = runtime;
            _send = send;
        }

        private bool Connected => _runtime.Session.IsActive && _runtime.Session.Phase == ConnectionPhase.InGame && _runtime.Session.HasRemotePlayers;

        /// <summary>The game is about to say this. False when this player has just read it from the partner.</summary>
        internal bool OnNote(in Note note)
        {
            if (_playing || !Connected || !NotificationCentre.NotificationsEnabled) return true;
            string key = note.Key;
            if (IsRecent(_theirs, key))
            {
                _theirs.Remove(key);
                return false;
            }
            _own[key] = Time.unscaledTime;
            if (!_news.Exists(known => known.Key == key)) _news.Add(note);
            return true;
        }

        private static bool IsRecent(Dictionary<string, float> said, string key) => said.TryGetValue(key, out float at) && Time.unscaledTime - at < SameNews;

        internal void Reset()
        {
            _news.Clear();
            _heard.Clear();
            _own.Clear();
            _theirs.Clear();
        }

        internal void Tick()
        {
            if (_news.Count > 0)
            {
                // Whoever it is about has to be there first, dead or alive.
                if (Connected)
                {
                    _runtime.CultState.Flush();
                    foreach (Note note in _news) Send(note);
                }
                _news.Clear();
            }
            for (int i = 0; i < _heard.Count; i++)
            {
                Note note = _heard[i].Value;
                bool late = Time.unscaledTime - _heard[i].Key > Patience;
                if (!IsRecent(_own, note.Key))
                {
                    if (!late && !IsReady(note)) continue;
                    if (IsReady(note)) Play(note);
                }
                else _own.Remove(note.Key);
                _heard.RemoveAt(i--);
            }
        }

        private static bool IsReady(in Note note) => NotificationCentre.Instance != null && NotificationCentre.Instance.isActiveAndEnabled &&
            (note.First == -1 || FollowerInfo.GetInfoByID(note.First, includeDead: true) != null) && (note.Second == -1 || FollowerInfo.GetInfoByID(note.Second, includeDead: true) != null);

        private void Play(in Note note)
        {
            NotificationCentre centre = NotificationCentre.Instance;
            _theirs[note.Key] = Time.unscaledTime;
            Told.Add(note.Key);
            _playing = true;
            try
            {
                switch (note.Kind)
                {
                    case Kind.Faith:
                        centre.PlayFaithNotification(note.Term, note.Delta, (NotificationBase.Flair)note.Flair, note.First, note.Args);
                        break;
                    case Kind.Follower:
                        centre.StartCoroutine(ShowFollower(centre, note));
                        break;
                    case Kind.Relationship:
                        centre.PlayRelationshipNotification((NotificationCentre.NotificationType)note.Type, FollowerInfo.GetInfoByID(note.First, includeDead: true),
                            (NotificationFollower.Animation)note.FirstLook, FollowerInfo.GetInfoByID(note.Second, includeDead: true), (NotificationFollower.Animation)note.SecondLook);
                        break;
                    case Kind.Words:
                        centre.PlayGenericNotificationNonLocalizedParams(note.Term, note.Args);
                        break;
                    case Kind.Screen:
                        NotificationCentreScreen.Play((NotificationCentre.NotificationType)note.Type);
                        break;
                    case Kind.Terms:
                        centre.PlayGenericNotificationLocalizedParams(note.Term, note.Args);
                        break;
                }
            }
            catch (Exception e) { _runtime.Log.Warn($"[NOTES] {note.Key} could not be shown: {e.Message}"); }
            finally { _playing = false; }
        }

        // The game's own looks for the living only, and by the time this arrives a follower may be among the dead.
        private static IEnumerator ShowFollower(NotificationCentre centre, Note note)
        {
            while (!Shown(centre)) yield return null;
            FollowerInfo info = FollowerInfo.GetInfoByID(note.First, includeDead: true);
            if (info == null) yield break;
            NotificationFollower shown = FollowerTemplate(centre).SpawnUI(Container(centre), worldPostionStays: false);
            var type = (NotificationCentre.NotificationType)note.Type;
            shown.Configure(type, info, (NotificationFollower.Animation)note.FirstLook, NotificationCentre.GetFlair(type));
            NotificationCentre.Notifications.Add(shown);
        }

        private void Send(in Note note)
        {
            var w = new NetWriter(PacketType.CultNote, 64);
            w.WriteByte((byte)note.Kind);
            w.WriteString(note.Term ?? string.Empty);
            w.WriteInt32(note.Type);
            w.WriteInt32(note.Flair);
            w.WriteInt32(note.First);
            w.WriteInt32(note.Second);
            w.WriteInt32(note.FirstLook);
            w.WriteInt32(note.SecondLook);
            w.WriteSingle(note.Delta);
            int count = Mathf.Min(note.Args?.Length ?? 0, 8);
            w.WriteByte((byte)count);
            for (int i = 0; i < count; i++) w.WriteString(note.Args[i] ?? string.Empty);
            _send(w.ToArray(), DeliveryMode.ReliableOrdered);
        }

        internal void Handle(NetReader r)
        {
            var note = new Note
            {
                Kind = (Kind)r.ReadByte(), Term = r.ReadString(), Type = r.ReadInt32(), Flair = r.ReadInt32(), First = r.ReadInt32(), Second = r.ReadInt32(),
                FirstLook = r.ReadInt32(), SecondLook = r.ReadInt32(), Delta = r.ReadSingle(), Args = new string[Mathf.Min(r.ReadByte(), 8)]
            };
            for (int i = 0; i < note.Args.Length; i++) note.Args[i] = r.ReadString();
            _heard.Add(new KeyValuePair<float, Note>(Time.unscaledTime, note));
        }
    }
}
