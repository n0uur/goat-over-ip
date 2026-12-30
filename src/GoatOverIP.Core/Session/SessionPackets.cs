using GoatOverIP.Core.Net;

namespace GoatOverIP.Core.Session
{
    public static class SessionPackets
    {
        // Reserve space for transport headers. Neither Steam unreliable nor LiteNetLib
        // Sequenced can fragment a large cult/enemy snapshot into multiple datagrams.
        public static DeliveryMode Delivery(DeliveryMode requested, int bytes) =>
            requested == DeliveryMode.UnreliableSequenced && bytes > 1000 ? DeliveryMode.ReliableOrdered : requested;

        public static bool Accept(SessionState session, int peer, PacketType type)
        {
            if (!session.IsActive) return false;
            bool host = session.IsHost;
            if (type == PacketType.HandshakeRequest) return host && !session.HasRemotePlayers;
            if (!host && session.HostPeerId != peer) return false;
            if (type == PacketType.HandshakeAccept || type == PacketType.HandshakeReject)
                return !host && session.Phase == ConnectionPhase.Handshaking;
            if (!session.TryGetRemoteByPeer(peer, out var remote) || remote.PeerId != peer) return false;
            if (type == PacketType.SaveSnapshotBegin || type == PacketType.SaveSnapshotChunk || type == PacketType.CrusadeDropInInfo)
                return !host && session.Phase == ConnectionPhase.TransferringSnapshot;
            if (session.Phase != ConnectionPhase.InGame) return false;
            switch (type)
            {
                case PacketType.SaveSnapshotAck:
                case PacketType.PauseState:
                case PacketType.InventoryDeltaRequest:
                case PacketType.StructureBuildRequest:
                case PacketType.StructureRemoveRequest:
                case PacketType.RoomTransitionReady:
                case PacketType.EnemyHitClaim:
                case PacketType.PlayerReviveRequest:
                case PacketType.ResyncRequest:
                    return host;
                case PacketType.PauseAuthority:
                case PacketType.TimeSync:
                case PacketType.InventorySync:
                case PacketType.StructureBuilt:
                case PacketType.StructureRemoved:
                case PacketType.FollowerBatchSync:
                case PacketType.CrusadeStart:
                case PacketType.RoomTransitionCountdown:
                case PacketType.AdventureMapChoice:
                case PacketType.RoomTransitionCommit:
                case PacketType.FloorPlan:
                case PacketType.EnemyBatchSync:
                case PacketType.EnemyHealthEvent:
                case PacketType.ProjectileSpawn:
                case PacketType.PlayerReviveCommit:
                    return !host;
                default:
                    return true;
            }
        }
    }
}
