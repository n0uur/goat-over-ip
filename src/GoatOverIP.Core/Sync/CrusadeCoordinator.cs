using System.Collections.Generic;

namespace GoatOverIP.Core.Sync
{
    public enum CrusadeProposalOutcome : byte
    {
        Ignored = 0,
        Accepted = 1,
        Declined = 2,
        Expired = 3
    }

    public enum RoomTransitionOutcome : byte
    {
        None = 0,
        Waiting = 1,
        Cancelled = 2,
        CommitNow = 3
    }

    public sealed class PendingCrusadeProposal
    {
        public int ProposalId;
        public byte ProposerPlayerId;
        public string ProposerName;
        public int Location;
        public string SceneName;
        public string SourceScene;
        public int SourceLocation;
        public byte GateKind;
        public double ExpiresAtSeconds;
    }

    public sealed class CrusadeCoordinator
    {
        /// <summary>How long an agreed start may take to arrive. Waiting for the partner has no limit.</summary>
        public const double StartTimeoutSeconds = 30.0;

        private int _nextProposalId = 1;
        public PendingCrusadeProposal ActiveProposal { get; private set; }

        // Room transition state
        private readonly HashSet<byte> _playersReadyForRoom = new HashSet<byte>();
        public bool RoomWaitActive { get; private set; }
        public int PendingRoomX { get; private set; }
        public int PendingRoomY { get; private set; }
        public string RoomInitiatorName { get; private set; } = string.Empty;
        public byte RoomInitiatorId { get; private set; }

        public PendingCrusadeProposal CreateProposal(
            byte proposerPlayerId,
            string proposerName,
            int location,
            string sceneName)
        {
            ActiveProposal = new PendingCrusadeProposal
            {
                ProposalId = _nextProposalId++,
                ProposerPlayerId = proposerPlayerId,
                ProposerName = string.IsNullOrEmpty(proposerName) ? $"Player {proposerPlayerId}" : proposerName,
                Location = location,
                SceneName = sceneName ?? string.Empty,
                ExpiresAtSeconds = double.PositiveInfinity
            };
            return ActiveProposal;
        }

        public void SetRemoteProposal(PendingCrusadeProposal proposal)
        {
            ActiveProposal = proposal;
        }

        public CrusadeProposalOutcome HandleProposalResponse(int proposalId, bool accepted)
        {
            if (ActiveProposal == null || ActiveProposal.ProposalId != proposalId)
            {
                return CrusadeProposalOutcome.Ignored;
            }

            ActiveProposal = null;
            return accepted ? CrusadeProposalOutcome.Accepted : CrusadeProposalOutcome.Declined;
        }

        public void ClearProposal() => ActiveProposal = null;

        // ---------------- ROOM TRANSITION ----------------

        // Nobody leaves before everybody stands at the same door. Anyone who says no, or walks away, stops it for all.
        public RoomTransitionOutcome SetPlayerReadyForRoom(byte playerId, string playerName, int targetX, int targetY, bool ready, int totalPlayers)
        {
            bool sameDoor = RoomWaitActive && PendingRoomX == targetX && PendingRoomY == targetY;
            if (!ready)
            {
                if (!sameDoor) return RoomTransitionOutcome.None;
                ClearRoomTransition();
                return RoomTransitionOutcome.Cancelled;
            }

            if (!sameDoor)
            {
                _playersReadyForRoom.Clear();
                PendingRoomX = targetX;
                PendingRoomY = targetY;
                RoomInitiatorId = playerId;
                RoomInitiatorName = string.IsNullOrEmpty(playerName) ? $"Player {playerId}" : playerName;
                RoomWaitActive = true;
            }

            _playersReadyForRoom.Add(playerId);
            if (_playersReadyForRoom.Count < System.Math.Max(1, totalPlayers)) return RoomTransitionOutcome.Waiting;
            ClearRoomTransition();
            return RoomTransitionOutcome.CommitNow;
        }

        public void ClearRoomTransition()
        {
            RoomWaitActive = false;
            _playersReadyForRoom.Clear();
            RoomInitiatorName = string.Empty;
        }

        public void ResetAll()
        {
            ClearProposal();
            ClearRoomTransition();
        }
    }
}
