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
        CountdownUpdated = 1,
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
        public const double ProposalTimeoutSeconds = 30.0;
        public const double RoomCountdownSeconds = 3.0;

        private int _nextProposalId = 1;
        public PendingCrusadeProposal ActiveProposal { get; private set; }

        // Room transition state
        private readonly HashSet<byte> _playersReadyForRoom = new HashSet<byte>();
        public bool RoomCountdownActive { get; private set; }
        public int PendingRoomX { get; private set; }
        public int PendingRoomY { get; private set; }
        public string RoomInitiatorName { get; private set; } = string.Empty;
        private double _roomCommitAtSeconds;

        public PendingCrusadeProposal CreateProposal(
            byte proposerPlayerId,
            string proposerName,
            int location,
            string sceneName,
            double nowSeconds)
        {
            ActiveProposal = new PendingCrusadeProposal
            {
                ProposalId = _nextProposalId++,
                ProposerPlayerId = proposerPlayerId,
                ProposerName = string.IsNullOrEmpty(proposerName) ? $"Player {proposerPlayerId}" : proposerName,
                Location = location,
                SceneName = sceneName ?? string.Empty,
                ExpiresAtSeconds = nowSeconds + ProposalTimeoutSeconds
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

        public bool CheckProposalExpired(double nowSeconds)
        {
            if (ActiveProposal != null && nowSeconds >= ActiveProposal.ExpiresAtSeconds)
            {
                ActiveProposal = null;
                return true;
            }
            return false;
        }

        public void ClearProposal() => ActiveProposal = null;

        // ---------------- ROOM TRANSITION (Q7-2A) ----------------

        public RoomTransitionOutcome SetPlayerReadyForRoom(
            byte playerId,
            string playerName,
            int targetX,
            int targetY,
            bool ready,
            int totalPlayers,
            double nowSeconds,
            out float remainingSeconds)
        {
            remainingSeconds = 0f;

            if (!ready)
            {
                if (!RoomCountdownActive || PendingRoomX != targetX || PendingRoomY != targetY || !_playersReadyForRoom.Remove(playerId))
                {
                    return RoomTransitionOutcome.None;
                }
                if (_playersReadyForRoom.Count == 0)
                {
                    ClearRoomTransition();
                    return RoomTransitionOutcome.Cancelled;
                }
                remainingSeconds = (float)System.Math.Max(0.0, _roomCommitAtSeconds - nowSeconds);
                return RoomTransitionOutcome.CountdownUpdated;
            }

            // If switching to a different exit door, reset prior readiness.
            if (!RoomCountdownActive || PendingRoomX != targetX || PendingRoomY != targetY)
            {
                _playersReadyForRoom.Clear();
                PendingRoomX = targetX;
                PendingRoomY = targetY;
                RoomInitiatorName = string.IsNullOrEmpty(playerName) ? $"Player {playerId}" : playerName;
                RoomCountdownActive = true;
                _roomCommitAtSeconds = nowSeconds + RoomCountdownSeconds;
            }

            _playersReadyForRoom.Add(playerId);

            if (_playersReadyForRoom.Count >= System.Math.Max(1, totalPlayers))
            {
                ClearRoomTransition();
                return RoomTransitionOutcome.CommitNow;
            }

            remainingSeconds = (float)System.Math.Max(0.0, _roomCommitAtSeconds - nowSeconds);
            return RoomTransitionOutcome.CountdownUpdated;
        }

        public RoomTransitionOutcome TickRoomCountdown(double nowSeconds, out float remainingSeconds)
        {
            if (!RoomCountdownActive)
            {
                remainingSeconds = 0f;
                return RoomTransitionOutcome.None;
            }

            double rem = _roomCommitAtSeconds - nowSeconds;
            if (rem <= 0.0)
            {
                remainingSeconds = 0f;
                ClearRoomTransition();
                return RoomTransitionOutcome.CommitNow;
            }

            remainingSeconds = (float)rem;
            return RoomTransitionOutcome.CountdownUpdated;
        }

        public void ClearRoomTransition()
        {
            RoomCountdownActive = false;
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
