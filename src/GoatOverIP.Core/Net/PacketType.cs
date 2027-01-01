namespace GoatOverIP.Core.Net
{
    public enum PacketType : byte
    {
        HandshakeRequest = 1,
        HandshakeAccept = 2,
        HandshakeReject = 3,
        PlayerJoined = 4,
        PlayerLeft = 5,

        SaveSnapshotBegin = 10,
        SaveSnapshotChunk = 11,
        SaveSnapshotAck = 12,

        PlayerState = 20,
        PauseState = 21,
        PauseAuthority = 22,
        TimeSync = 23,

        InventorySync = 30,
        InventoryDeltaRequest = 31,
        CultState = 32,

        StructureBuilt = 40,
        StructureRemoved = 41,
        StructureBuildRequest = 42,
        StructureRemoveRequest = 43,

        FollowerBatchSync = 50,
        FollowerSync = 51,

        InteractionFocus = 60,
        CutsceneSync = 61,
        DoorSync = 62,
        WeaponSync = 63,
        AdventureMapChoice = 64,
        LootSync = 65,
        StorySync = 66,
        SharedChoice = 67,
        GoatArrival = 68,
        PartnerView = 69,

        SceneChangeNotice = 70,
        WarpToPartnerRequest = 71,

        ToastMessage = 80,
        CultNote = 81,
        Ping = 90,
        Pong = 91,

        // M3 — Crusades, Rooms, Combat & Revives
        CrusadeProposal = 100,
        CrusadeProposalResponse = 101,
        CrusadeStart = 102,

        RoomTransitionReady = 105,
        RoomTransitionWait = 106,
        RoomTransitionCommit = 107,
        FloorPlan = 108,

        EnemyBatchSync = 110,
        EnemyHitClaim = 111,
        EnemyHealthEvent = 112,
        EncounterSync = 113,
        ProjectileSpawn = 115,

        PlayerCombatState = 120,
        PlayerKnockoutEvent = 121,
        PlayerReviveRequest = 122,
        PlayerReviveCommit = 123,

        // M4 — Tier B Split Locations, Temple Ceremonies & Cross-Location Progression
        TempleCeremonyProposal = 130,
        TempleCeremonyResponse = 131,
        TempleCeremonySync = 132,
        PartnerSceneInfo = 137,

        // M5 — Resync & Mid-Crusade Drop-In
        ResyncRequest = 140,
        CrusadeDropInInfo = 141
    }

    public enum DeliveryMode : byte
    {
        ReliableOrdered = 0,
        ReliableUnordered = 1,
        UnreliableSequenced = 2
    }

    public static class ProtocolConstants
    {
        public const int ProtocolVersion = 14;
        public const string ConnectionKey = "GOIP_V1";
        public const int DefaultPort = 7777;
        public const int SnapshotChunkSize = 32 * 1024;
        public const byte HostPlayerId = 0;
        public const byte FirstClientPlayerId = 1;
        public const byte MaxPlayers = 2;
    }
}
