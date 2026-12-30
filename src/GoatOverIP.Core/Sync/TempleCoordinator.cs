using System.Collections.Generic;

namespace GoatOverIP.Core.Sync
{
    public sealed class PendingTempleProposal
    {
        public int ProposalId;
        public byte ProposerPlayerId;
        public string ProposerName;
        public double ExpiresAtSeconds;
    }

    public sealed class TempleCoordinator
    {
        public const double ProposalTimeoutSeconds = 30.0;
        private int _nextProposalId = 1;
        private bool _mine;
        public PendingTempleProposal ActiveProposal { get; private set; }

        // The partner declined or never answered: the proposer may perform the next ceremony without them.
        public bool MayPerformAlone { get; private set; }

        public PendingTempleProposal CreateProposal(byte proposerPlayerId, string proposerName, double nowSeconds)
        {
            MayPerformAlone = false;
            _mine = true;
            ActiveProposal = new PendingTempleProposal
            {
                ProposalId = _nextProposalId++,
                ProposerPlayerId = proposerPlayerId,
                ProposerName = string.IsNullOrEmpty(proposerName) ? $"Player {proposerPlayerId}" : proposerName,
                ExpiresAtSeconds = nowSeconds + ProposalTimeoutSeconds
            };
            return ActiveProposal;
        }

        public void SetRemoteProposal(PendingTempleProposal proposal)
        {
            _mine = false;
            ActiveProposal = proposal;
        }

        public CrusadeProposalOutcome HandleResponse(int proposalId, bool accepted)
        {
            if (ActiveProposal == null || ActiveProposal.ProposalId != proposalId)
            {
                return CrusadeProposalOutcome.Ignored;
            }

            ActiveProposal = null;
            MayPerformAlone = _mine && !accepted;
            return accepted ? CrusadeProposalOutcome.Accepted : CrusadeProposalOutcome.Declined;
        }

        public bool CheckExpired(double nowSeconds)
        {
            if (ActiveProposal != null && nowSeconds >= ActiveProposal.ExpiresAtSeconds)
            {
                ActiveProposal = null;
                MayPerformAlone = _mine;
                return true;
            }
            return false;
        }

        // One permission is one ceremony.
        public bool TakeAlone()
        {
            bool allowed = MayPerformAlone;
            MayPerformAlone = false;
            return allowed;
        }

        public void Clear()
        {
            ActiveProposal = null;
            MayPerformAlone = false;
        }
    }

    public enum CeremonyReply : byte { Start, Queued, Ignored }

    // Host only. A ceremony the client performs runs natively on the host, so its costs, deaths and faith happen
    // there and once. This decides which of the client's messages still belong to it.
    public sealed class CeremonyBook
    {
        // Native code needs a moment to clear the altar after the previous ceremony.
        public const double QueueSeconds = 6.0;

        private readonly HashSet<int> _options = new HashSet<int>();
        private int _lastRequest, _queued;
        private double _queuedAt;
        private bool _menuOpen, _cancellable;

        public int Active { get; private set; }
        public int MenuSequence { get; private set; }
        public bool IsRunning => Active != 0;

        public CeremonyReply Request(int id, bool altarFree, double now)
        {
            if (id <= _lastRequest) return CeremonyReply.Ignored;
            _lastRequest = id;
            if (!altarFree || IsRunning)
            {
                _queued = id;
                _queuedAt = now;
                return CeremonyReply.Queued;
            }
            Active = id;
            return CeremonyReply.Start;
        }

        // Null while still waiting. True once the queued ceremony started, false when it must be denied.
        public bool? TryStartQueued(bool altarFree, double now)
        {
            if (_queued == 0) return null;
            if (altarFree && !IsRunning)
            {
                Active = _queued;
                _queued = 0;
                return true;
            }
            if (now - _queuedAt < QueueSeconds) return null;
            _queued = 0;
            return false;
        }

        public int OpenMenu(IEnumerable<int> options, bool cancellable)
        {
            _options.Clear();
            foreach (int option in options) _options.Add(option);
            _cancellable = cancellable;
            _menuOpen = true;
            return ++MenuSequence;
        }

        // True exactly once per menu, for a selectable option or an allowed cancel (-1).
        public bool Answer(int ceremony, int menu, int value)
        {
            if (!_menuOpen || ceremony != Active || menu != MenuSequence ||
                (value < 0 ? !_cancellable : !_options.Contains(value))) return false;
            _menuOpen = false;
            return true;
        }

        public void CloseMenu() => _menuOpen = false;

        public int Finish()
        {
            int id = Active;
            Active = 0;
            _menuOpen = false;
            return id;
        }

        public void Reset()
        {
            Finish();
            _lastRequest = _queued = 0;
            _options.Clear();
        }
    }

    // Host only. Followers a ceremony running on the client's machine is using.
    public sealed class FollowerHolds
    {
        private readonly HashSet<int> _held = new HashSet<int>();

        public bool Contains(int id) => _held.Contains(id);

        // The client always sends the complete list, so a lost or repeated change cannot leave anyone behind.
        public void Update(HashSet<int> wanted, ICollection<int> taken, ICollection<int> released)
        {
            foreach (int id in wanted) if (_held.Add(id)) taken.Add(id);
            foreach (int id in new List<int>(_held))
                if (!wanted.Contains(id))
                {
                    _held.Remove(id);
                    released.Add(id);
                }
        }
    }
}
