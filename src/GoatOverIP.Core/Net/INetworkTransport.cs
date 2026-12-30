using System;

namespace GoatOverIP.Core.Net
{
    public interface INetworkTransport : IDisposable
    {
        bool IsRunning { get; }
        bool IsHost { get; }
        int ConnectedPeerCount { get; }

        event Action<int> OnPeerConnected;
        event Action<int, string> OnPeerDisconnected;
        event Action<int, byte[], int> OnPacketReceived;

        bool StartHost(int port, int maxClients = 1);
        bool StartClient(string address, int port);
        void Stop();
        void Poll();

        void Send(int peerId, byte[] data, int length, DeliveryMode mode);
        void Broadcast(byte[] data, int length, DeliveryMode mode, int excludePeerId = -1);
        int GetPingMs(int peerId);
    }
}
