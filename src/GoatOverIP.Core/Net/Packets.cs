
namespace GoatOverIP.Core.Net
{
    public struct PlayerStatePacket
    {
        public byte PlayerId;
        public uint Sequence;
        public float PosX;
        public float PosY;
        public float PosZ;
        public float VelX;
        public float VelY;
        public float FacingAngle;
        public int StateMachineState;
        public string SpineAnim;
        public bool SpineLoop;
        public float SpineScaleX;
        public int CarryingDeadFollowerId;
        public int Location;
        public bool IsInLocalMenu;
        // Counts up whenever an animation that plays once begins, also when it is the same one again.
        public byte SpinePlay;
        // The arrow of an aimed curse (1), heavy attack (2) or weapon (3). Zero: none.
        public byte Aim;
        public float AimScaleX;
        public float AimScaleY;
        public float AimAngle;

        public byte[] Serialize()
        {
            NetWriter w = new NetWriter(PacketType.PlayerState, 96);
            w.WriteByte(PlayerId);
            w.WriteUInt32(Sequence);
            w.WriteSingle(PosX);
            w.WriteSingle(PosY);
            w.WriteSingle(PosZ);
            w.WriteSingle(VelX);
            w.WriteSingle(VelY);
            w.WriteSingle(FacingAngle);
            w.WriteInt32(StateMachineState);
            w.WriteString(SpineAnim ?? string.Empty);
            w.WriteBool(SpineLoop);
            w.WriteSingle(SpineScaleX);
            w.WriteInt32(CarryingDeadFollowerId);
            w.WriteInt32(Location);
            w.WriteBool(IsInLocalMenu);
            w.WriteByte(SpinePlay);
            w.WriteByte(Aim);
            w.WriteSingle(AimScaleX);
            w.WriteSingle(AimScaleY);
            w.WriteSingle(AimAngle);
            return w.ToArray();
        }

        public static PlayerStatePacket Deserialize(NetReader r)
        {
            return new PlayerStatePacket
            {
                PlayerId = r.ReadByte(),
                Sequence = r.ReadUInt32(),
                PosX = r.ReadSingle(),
                PosY = r.ReadSingle(),
                PosZ = r.ReadSingle(),
                VelX = r.ReadSingle(),
                VelY = r.ReadSingle(),
                FacingAngle = r.ReadSingle(),
                StateMachineState = r.ReadInt32(),
                SpineAnim = r.ReadString(),
                SpineLoop = r.ReadBool(),
                SpineScaleX = r.ReadSingle(),
                CarryingDeadFollowerId = r.ReadInt32(),
                Location = r.ReadInt32(),
                IsInLocalMenu = r.ReadBool(),
                SpinePlay = r.ReadByte(),
                Aim = r.ReadByte(),
                AimScaleX = r.ReadSingle(),
                AimScaleY = r.ReadSingle(),
                AimAngle = r.ReadSingle()
            };
        }
    }

    public struct FollowerSyncEntry
    {
        public int FollowerId;
        // The host is elsewhere: there is no body to copy, only a task at a structure (0: none).
        public bool Simulated;
        public int StructureId;
        public float PosX;
        public float PosY;
        public float PosZ;
        public float FacingAngle;
        public string AnimName;
        public bool AnimLoop;

        public void WriteTo(NetWriter w)
        {
            w.WriteInt32(FollowerId);
            w.WriteBool(Simulated);
            if (Simulated)
            {
                w.WriteInt32(StructureId);
                return;
            }
            w.WriteSingle(PosX);
            w.WriteSingle(PosY);
            w.WriteSingle(PosZ);
            w.WriteSingle(FacingAngle);
            w.WriteString(AnimName);
            w.WriteBool(AnimLoop);
        }

        public static FollowerSyncEntry ReadFrom(NetReader r)
        {
            var entry = new FollowerSyncEntry { FollowerId = r.ReadInt32(), Simulated = r.ReadBool() };
            if (entry.Simulated)
            {
                entry.StructureId = r.ReadInt32();
                return entry;
            }
            entry.PosX = r.ReadSingle();
            entry.PosY = r.ReadSingle();
            entry.PosZ = r.ReadSingle();
            entry.FacingAngle = r.ReadSingle();
            entry.AnimName = r.ReadString();
            entry.AnimLoop = r.ReadBool();
            return entry;
        }
    }

    public static class PacketBuilder
    {
        public static byte[] BuildHandshakeRequest(string modVersion, string playerName, bool ownsWoolhaven)
        {
            NetWriter w = new NetWriter(PacketType.HandshakeRequest, 64);
            w.WriteInt32(ProtocolConstants.ProtocolVersion);
            w.WriteString(modVersion ?? "0.2.1");
            w.WriteString(playerName ?? "Goat");
            w.WriteBool(ownsWoolhaven);
            return w.ToArray();
        }

        public static byte[] BuildHandshakeAccept(byte assignedPlayerId, int hostLocation, string sceneName, bool hostInCrusade, string hostName)
        {
            NetWriter w = new NetWriter(PacketType.HandshakeAccept, 64);
            w.WriteByte(assignedPlayerId);
            w.WriteInt32(hostLocation);
            w.WriteString(sceneName ?? string.Empty);
            w.WriteBool(hostInCrusade);
            w.WriteString(string.IsNullOrWhiteSpace(hostName) ? "Lamb" : hostName);
            return w.ToArray();
        }

        public static byte[] BuildHandshakeReject(string reason)
        {
            NetWriter w = new NetWriter(PacketType.HandshakeReject, 64);
            w.WriteString(reason ?? "Rejected");
            return w.ToArray();
        }

        public static byte[] BuildPauseState(byte playerId, bool isPaused, bool isLoading)
        {
            NetWriter w = new NetWriter(PacketType.PauseState, 16);
            w.WriteByte(playerId);
            w.WriteBool(isPaused);
            w.WriteBool(isLoading);
            return w.ToArray();
        }

        public static byte[] BuildPauseAuthority(bool worldFrozen, byte pausedMask)
        {
            NetWriter w = new NetWriter(PacketType.PauseAuthority, 8);
            w.WriteBool(worldFrozen);
            w.WriteByte(pausedMask);
            return w.ToArray();
        }

        public static byte[] BuildTimeSync(int currentDay, float currentGameTime, int currentPhase, int season,
            int seasonTimestamp, int weather, int strength, int location)
        {
            NetWriter w = new NetWriter(PacketType.TimeSync, 32);
            w.WriteInt32(currentDay);
            w.WriteSingle(currentGameTime);
            w.WriteInt32(currentPhase);
            w.WriteInt32(season);
            w.WriteInt32(seasonTimestamp);
            w.WriteInt32(weather);
            w.WriteInt32(strength);
            w.WriteInt32(location);
            return w.ToArray();
        }

        public static byte[] BuildInventoryDeltaRequest(byte playerId, int itemType, int delta, bool forceNormal, int reserved)
        {
            NetWriter w = new NetWriter(PacketType.InventoryDeltaRequest, 24);
            w.WriteByte(playerId);
            w.WriteInt32(itemType);
            w.WriteInt32(delta);
            w.WriteBool(forceNormal);
            w.WriteInt32(reserved);
            return w.ToArray();
        }

        public static byte[] BuildToast(string text)
        {
            NetWriter w = new NetWriter(PacketType.ToastMessage, 64);
            w.WriteString(text ?? string.Empty);
            return w.ToArray();
        }
    }
}
