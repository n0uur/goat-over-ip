namespace GoatOverIP.Core.Net
{
    public struct CrusadeProposalPacket
    {
        public int ProposalId;
        public byte ProposerPlayerId;
        public string ProposerName;
        public int Location;
        public string SceneName;
        public string SourceScene;
        public int SourceLocation;
        public byte GateKind;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.CrusadeProposal, 64);
            w.WriteInt32(ProposalId);
            w.WriteByte(ProposerPlayerId);
            w.WriteString(ProposerName ?? string.Empty);
            w.WriteInt32(Location);
            w.WriteString(SceneName ?? string.Empty);
            w.WriteString(SourceScene ?? string.Empty);
            w.WriteInt32(SourceLocation);
            w.WriteByte(GateKind);
            return w.ToArray();
        }

        public static CrusadeProposalPacket Deserialize(NetReader r)
        {
            return new CrusadeProposalPacket
            {
                ProposalId = r.ReadInt32(),
                ProposerPlayerId = r.ReadByte(),
                ProposerName = r.ReadString(),
                Location = r.ReadInt32(),
                SceneName = r.ReadString(),
                SourceScene = r.ReadString(),
                SourceLocation = r.ReadInt32(),
                GateKind = r.ReadByte()
            };
        }
    }

    public struct CrusadeStartPacket
    {
        public int Location;
        public string SceneName;
        public int Seed;
        public int DungeonLayer;
        public bool UseAllLayers;
        public bool BossFight;
        public int ProposalId;
        public byte ProposerPlayerId;
        public string SourceScene;
        public int SourceLocation;
        public byte GateKind;
        public int DungeonFloor;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.CrusadeStart, 80);
            w.WriteInt32(Location);
            w.WriteString(SceneName ?? string.Empty);
            w.WriteInt32(Seed);
            w.WriteInt32(DungeonLayer);
            w.WriteBool(UseAllLayers);
            w.WriteBool(BossFight);
            w.WriteInt32(ProposalId);
            w.WriteByte(ProposerPlayerId);
            w.WriteString(SourceScene ?? string.Empty);
            w.WriteInt32(SourceLocation);
            w.WriteByte(GateKind);
            w.WriteInt32(DungeonFloor);
            return w.ToArray();
        }

        public static CrusadeStartPacket Deserialize(NetReader r)
        {
            return new CrusadeStartPacket
            {
                Location = r.ReadInt32(),
                SceneName = r.ReadString(),
                Seed = r.ReadInt32(),
                DungeonLayer = r.ReadInt32(),
                UseAllLayers = r.ReadBool(),
                BossFight = r.ReadBool(),
                ProposalId = r.ReadInt32(),
                ProposerPlayerId = r.ReadByte(),
                SourceScene = r.ReadString(),
                SourceLocation = r.ReadInt32(),
                GateKind = r.ReadByte(),
                DungeonFloor = r.ReadInt32()
            };
        }
    }

    public struct RoomWaitPacket
    {
        public bool Active;
        public RoomVisit Visit;
        public RoomExit Exit;
        public int TargetX => Exit.TargetX;
        public int TargetY => Exit.TargetY;
        /// <summary>Who stands at the door. When nobody waits any more: who ended it.</summary>
        public byte PlayerId;
        public string InitiatorName;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.RoomTransitionWait, 64);
            w.WriteBool(Active);
            Visit.WriteTo(w);
            Exit.WriteTo(w);
            w.WriteByte(PlayerId);
            w.WriteString(InitiatorName ?? string.Empty);
            return w.ToArray();
        }

        public static RoomWaitPacket Deserialize(NetReader r)
        {
            return new RoomWaitPacket
            {
                Active = r.ReadBool(),
                Visit = RoomVisit.ReadFrom(r),
                Exit = RoomExit.ReadFrom(r),
                PlayerId = r.ReadByte(),
                InitiatorName = r.ReadString()
            };
        }
    }

    public struct EnemyHitClaimPacket
    {
        public byte PlayerId;
        public uint Room;
        public int NetEnemyId;
        public float Damage;
        public int AttackType;
        public int AttackFlags;
        // Curses, thrown weapons, explosions and screen-wide effects reach further than a swing.
        public bool Ranged;
        public float HitX;
        public float HitY;
        public float HitZ;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.EnemyHitClaim, 48);
            w.WriteByte(PlayerId);
            w.WriteUInt32(Room);
            w.WriteInt32(NetEnemyId);
            w.WriteSingle(Damage);
            w.WriteInt32(AttackType);
            w.WriteInt32(AttackFlags);
            w.WriteBool(Ranged);
            w.WriteSingle(HitX);
            w.WriteSingle(HitY);
            w.WriteSingle(HitZ);
            return w.ToArray();
        }

        public static EnemyHitClaimPacket Deserialize(NetReader r)
        {
            return new EnemyHitClaimPacket
            {
                PlayerId = r.ReadByte(),
                Room = r.ReadUInt32(),
                NetEnemyId = r.ReadInt32(),
                Damage = r.ReadSingle(),
                AttackType = r.ReadInt32(),
                AttackFlags = r.ReadInt32(),
                Ranged = r.ReadBool(),
                HitX = r.ReadSingle(),
                HitY = r.ReadSingle(),
                HitZ = r.ReadSingle()
            };
        }
    }

    public struct PlayerCombatStatePacket
    {
        public byte PlayerId;
        public float Hp;
        public float TotalHp;
        public float BlueHearts;
        public float BlackHearts;
        public float SpiritHearts;
        public float FireHearts;
        public float IceHearts;
        public float Fervour;
        public bool IsKnockedOut;
        public bool Invincible;
        public bool Untouchable;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.PlayerCombatState, 64);
            w.WriteByte(PlayerId);
            w.WriteSingle(Hp);
            w.WriteSingle(TotalHp);
            w.WriteSingle(BlueHearts);
            w.WriteSingle(BlackHearts);
            w.WriteSingle(SpiritHearts);
            w.WriteSingle(FireHearts);
            w.WriteSingle(IceHearts);
            w.WriteSingle(Fervour);
            w.WriteBool(IsKnockedOut);
            w.WriteBool(Invincible);
            w.WriteBool(Untouchable);
            return w.ToArray();
        }

        public static PlayerCombatStatePacket Deserialize(NetReader r)
        {
            return new PlayerCombatStatePacket
            {
                PlayerId = r.ReadByte(),
                Hp = r.ReadSingle(),
                TotalHp = r.ReadSingle(),
                BlueHearts = r.ReadSingle(),
                BlackHearts = r.ReadSingle(),
                SpiritHearts = r.ReadSingle(),
                FireHearts = r.ReadSingle(),
                IceHearts = r.ReadSingle(),
                Fervour = r.ReadSingle(),
                IsKnockedOut = r.ReadBool(),
                Invincible = r.ReadBool(),
                Untouchable = r.ReadBool()
            };
        }
    }

    public static class CombatPacketBuilder
    {
        public static byte[] BuildCrusadeProposalResponse(int proposalId, byte proposerPlayerId, byte responderPlayerId, bool accepted)
        {
            NetWriter w = new NetWriter(PacketType.CrusadeProposalResponse, 12);
            w.WriteInt32(proposalId);
            w.WriteByte(proposerPlayerId);
            w.WriteByte(responderPlayerId);
            w.WriteBool(accepted);
            return w.ToArray();
        }

        public static byte[] BuildRoomTransitionReady(RoomVisit visit, RoomExit exit, bool ready)
        {
            NetWriter w = new NetWriter(PacketType.RoomTransitionReady, 48);
            visit.WriteTo(w);
            exit.WriteTo(w);
            w.WriteBool(ready);
            return w.ToArray();
        }

        public static byte[] BuildRoomTransitionCommit(RoomVisit visit, RoomExit exit)
        {
            NetWriter w = new NetWriter(PacketType.RoomTransitionCommit, 48);
            visit.WriteTo(w);
            exit.WriteTo(w);
            return w.ToArray();
        }

        public static byte[] BuildPlayerKnockout(byte playerId, bool knockedOut)
        {
            NetWriter w = new NetWriter(PacketType.PlayerKnockoutEvent, 8);
            w.WriteByte(playerId);
            w.WriteBool(knockedOut);
            return w.ToArray();
        }

        public static byte[] BuildPlayerReviveRequest(byte reviverPlayerId, byte targetPlayerId, float wakeUpHealth)
        {
            NetWriter w = new NetWriter(PacketType.PlayerReviveRequest, 12);
            w.WriteByte(reviverPlayerId);
            w.WriteByte(targetPlayerId);
            w.WriteSingle(wakeUpHealth);
            return w.ToArray();
        }

        public static byte[] BuildPlayerReviveCommit(byte reviverPlayerId, byte targetPlayerId, float wakeUpHealth)
        {
            NetWriter w = new NetWriter(PacketType.PlayerReviveCommit, 12);
            w.WriteByte(reviverPlayerId);
            w.WriteByte(targetPlayerId);
            w.WriteSingle(wakeUpHealth);
            return w.ToArray();
        }
    }
}
