using System;
using System.Collections.Generic;
using System.Threading;
using GoatOverIP.Core.Net;
using GoatOverIP.Core.Session;
using GoatOverIP.Core.Sync;
using Xunit;

namespace GoatOverIP.Tests
{
    public sealed class CoreMultiplayerTests
    {
        [Theory]
        [InlineData("Host 🐑", "Host 🐑")]
        [InlineData(" ", "Lamb")]
        public void HandshakeCarriesHostName(string name, string expected)
        {
            var reader = new NetReader(PacketBuilder.BuildHandshakeAccept(1, 7, "Dungeon1", true, name));
            Assert.Equal(PacketType.HandshakeAccept, reader.ReadPacketType());
            Assert.Equal(1, reader.ReadByte());
            Assert.Equal(7, reader.ReadInt32());
            Assert.Equal("Dungeon1", reader.ReadString());
            Assert.True(reader.ReadBool());
            Assert.Equal(expected, reader.ReadString());
        }

        [Fact]
        public void RescueIsSharedButCultConversationsStayPersonal()
        {
            Assert.True(CutscenePolicy.IsShared("Interaction_Follower", false));
            Assert.False(CutscenePolicy.IsShared("Interaction_Follower", true));
            Assert.False(CutscenePolicy.IsShared("interaction_FollowerInteraction", false));
        }

        [Fact]
        public void NetCodec_RoundTrips_PlayerStatePacket()
        {
            PlayerStatePacket original = new PlayerStatePacket
            {
                PlayerId = 1,
                Sequence = 42,
                PosX = -12.5f,
                PosY = 8.25f,
                PosZ = 0.0f,
                VelX = 1.5f,
                VelY = -0.75f,
                FacingAngle = 135.5f,
                StateMachineState = 3,
                SpineAnim = "run-horizontal-goat",
                SpineLoop = true,
                SpineScaleX = -1f,
                CarryingDeadFollowerId = 17,
                Location = 1,
                IsInLocalMenu = true,
                SpinePlay = 200,
                Aim = 2,
                AimScaleX = 2.5f,
                AimScaleY = 1f,
                AimAngle = 271f
            };

            byte[] bytes = original.Serialize();
            NetReader reader = new NetReader(bytes);
            Assert.Equal(PacketType.PlayerState, reader.ReadPacketType());
            PlayerStatePacket decoded = PlayerStatePacket.Deserialize(reader);

            Assert.Equal(original.PlayerId, decoded.PlayerId);
            Assert.Equal(original.Sequence, decoded.Sequence);
            Assert.Equal(original.PosX, decoded.PosX);
            Assert.Equal(original.PosY, decoded.PosY);
            Assert.Equal(original.PosZ, decoded.PosZ);
            Assert.Equal(original.VelX, decoded.VelX);
            Assert.Equal(original.VelY, decoded.VelY);
            Assert.Equal(original.FacingAngle, decoded.FacingAngle);
            Assert.Equal(original.StateMachineState, decoded.StateMachineState);
            Assert.Equal(original.SpineAnim, decoded.SpineAnim);
            Assert.Equal(original.SpineLoop, decoded.SpineLoop);
            Assert.Equal(original.SpineScaleX, decoded.SpineScaleX);
            Assert.Equal(original.CarryingDeadFollowerId, decoded.CarryingDeadFollowerId);
            Assert.Equal(original.Location, decoded.Location);
            Assert.Equal(original.SpinePlay, decoded.SpinePlay);
            Assert.Equal(original.Aim, decoded.Aim);
            Assert.Equal(original.AimScaleX, decoded.AimScaleX);
            Assert.Equal(original.AimScaleY, decoded.AimScaleY);
            Assert.Equal(original.AimAngle, decoded.AimAngle);
            Assert.Equal(original.IsInLocalMenu, decoded.IsInLocalMenu);
            Assert.False(reader.HasMore);
        }

        [Fact]
        public void SnapshotChunker_SplitsCompressesAndVerifiesCrc32()
        {
            byte[] payload = new byte[200_000];
            Random rng = new Random(1337);
            rng.NextBytes(payload);
            // Make half of it repetitive like real MessagePack save data so GZip compresses nicely.
            for (int i = 0; i < 100_000; i++)
            {
                payload[i] = (byte)(i % 13);
            }

            SnapshotSplitResult split = SnapshotChunker.Split(transferId: 7, payload, chunkSize: 16_384);
            Assert.True(split.CompressedLength < payload.Length);
            Assert.True(split.Chunks.Count >= 2);

            SnapshotAssembler assembler = new SnapshotAssembler();
            assembler.Begin(split.TransferId, split.CompressedLength, split.Chunks.Count, split.Crc32);

            byte[] reassembled = null;
            string error = null;
            bool complete = false;

            // Feed chunks out of order to prove order-independence.
            for (int i = split.Chunks.Count - 1; i >= 0; i--)
            {
                complete = assembler.AddChunk(split.TransferId, split.Chunks[i].ChunkIndex, split.Chunks[i].Data, out reassembled, out error);
                Assert.Null(error);
            }

            Assert.True(complete);
            Assert.Equal(payload, reassembled);
        }

        [Fact]
        public void SnapshotAssembler_RejectsCorruptedChunkViaCrc32()
        {
            byte[] payload = new byte[10_000];
            for (int i = 0; i < payload.Length; i++) payload[i] = (byte)(i & 0xFF);

            SnapshotSplitResult split = SnapshotChunker.Split(transferId: 3, payload, chunkSize: 4096);
            split.Chunks[0].Data[0] ^= 0xFF; // Flip bits

            SnapshotAssembler assembler = new SnapshotAssembler();
            assembler.Begin(split.TransferId, split.CompressedLength, split.Chunks.Count, split.Crc32);

            byte[] reassembled = null;
            string error = null;
            bool complete = false;
            for (int i = 0; i < split.Chunks.Count; i++)
            {
                complete = assembler.AddChunk(split.TransferId, split.Chunks[i].ChunkIndex, split.Chunks[i].Data, out reassembled, out error);
            }

            Assert.False(complete);
            Assert.Null(reassembled);
            Assert.Contains("CRC32 mismatch", error);
        }

        [Fact]
        public void PauseCoordinator_OnlyFreezesWorldWhenAllConnectedPlayersPause()
        {
            PauseCoordinator pc = new PauseCoordinator();
            pc.RegisterPlayer(0);
            pc.RegisterPlayer(1);

            Assert.False(pc.ShouldFreezeWorld());

            // Only Lamb pauses -> world keeps running!
            pc.SetPlayerState(0, isPaused: true, isLoading: false);
            Assert.False(pc.ShouldFreezeWorld());
            Assert.Equal((byte)0b01, pc.GetPausedMask());

            // Goat also pauses -> NOW world freezes!
            pc.SetPlayerState(1, isPaused: true, isLoading: false);
            Assert.True(pc.ShouldFreezeWorld());
            Assert.Equal((byte)0b11, pc.GetPausedMask());

            // Lamb unpauses -> world resumes immediately!
            pc.SetPlayerState(0, isPaused: false, isLoading: false);
            Assert.False(pc.ShouldFreezeWorld());

            // Goat disconnects while Lamb is unpaused -> solo mode
            pc.UnregisterPlayer(1);
            Assert.False(pc.ShouldFreezeWorld());
            pc.SetPlayerState(0, isPaused: true, isLoading: false);
            Assert.True(pc.ShouldFreezeWorld());
        }

        [Fact]
        public void LiteNetLibTransport_LoopbackHostClient_ExchangesPackets()
        {
            int port = 17931;
            using LiteNetLibTransport host = new LiteNetLibTransport();
            using LiteNetLibTransport client = new LiteNetLibTransport();

            bool hostConnected = false;
            bool clientConnected = false;
            int hostSeenPeer = -1;
            List<byte[]> hostReceived = new List<byte[]>();
            List<byte[]> clientReceived = new List<byte[]>();

            host.OnPeerConnected += pid => { hostConnected = true; hostSeenPeer = pid; };
            client.OnPeerConnected += _ => { clientConnected = true; };
            host.OnPacketReceived += (_, data, len) => { byte[] copy = new byte[len]; Buffer.BlockCopy(data, 0, copy, 0, len); hostReceived.Add(copy); };
            client.OnPacketReceived += (_, data, len) => { byte[] copy = new byte[len]; Buffer.BlockCopy(data, 0, copy, 0, len); clientReceived.Add(copy); };

            Assert.True(host.StartHost(port, maxClients: 1));
            Assert.True(client.StartClient("127.0.0.1", port));

            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while ((!hostConnected || !clientConnected) && DateTime.UtcNow < deadline)
            {
                host.Poll();
                client.Poll();
                Thread.Sleep(15);
            }

            Assert.True(hostConnected, "Host did not receive client connection");
            Assert.True(clientConnected, "Client did not connect to host");

            byte[] req = PacketBuilder.BuildHandshakeRequest("0.2.0", "Goat", ownsWoolhaven: true);
            client.Broadcast(req, req.Length, DeliveryMode.ReliableOrdered);

            byte[] toast = PacketBuilder.BuildToast("Welcome to the Cult!");
            host.Send(hostSeenPeer, toast, toast.Length, DeliveryMode.ReliableOrdered);

            deadline = DateTime.UtcNow.AddSeconds(5);
            while ((hostReceived.Count == 0 || clientReceived.Count == 0) && DateTime.UtcNow < deadline)
            {
                host.Poll();
                client.Poll();
                Thread.Sleep(15);
            }

            Assert.Single(hostReceived);
            Assert.Single(clientReceived);

            NetReader hr = new NetReader(hostReceived[0]);
            Assert.Equal(PacketType.HandshakeRequest, hr.ReadPacketType());
            Assert.Equal(ProtocolConstants.ProtocolVersion, hr.ReadInt32());
            Assert.Equal("0.2.0", hr.ReadString());
            Assert.Equal("Goat", hr.ReadString());
            Assert.True(hr.ReadBool());

            NetReader cr = new NetReader(clientReceived[0]);
            Assert.Equal(PacketType.ToastMessage, cr.ReadPacketType());
            Assert.Equal("Welcome to the Cult!", cr.ReadString());
        }
    }
}
