using System.Collections.Generic;

namespace GoatOverIP.Core.Sync
{
    public sealed class PauseCoordinator
    {
        private sealed class PlayerPauseInfo
        {
            public bool IsPaused;
            public bool IsLoading;
        }

        private readonly Dictionary<byte, PlayerPauseInfo> _players = new Dictionary<byte, PlayerPauseInfo>();

        public void RegisterPlayer(byte playerId)
        {
            if (!_players.ContainsKey(playerId))
            {
                _players[playerId] = new PlayerPauseInfo();
            }
        }

        public void UnregisterPlayer(byte playerId)
        {
            _players.Remove(playerId);
        }

        public void SetPlayerState(byte playerId, bool isPaused, bool isLoading)
        {
            if (!_players.TryGetValue(playerId, out PlayerPauseInfo info))
            {
                info = new PlayerPauseInfo();
                _players[playerId] = info;
            }

            info.IsPaused = isPaused;
            info.IsLoading = isLoading;
        }

        public bool IsPlayerPaused(byte playerId)
        {
            return _players.TryGetValue(playerId, out PlayerPauseInfo info) && info.IsPaused;
        }

        public int RegisteredPlayerCount => _players.Count;

        public byte GetPausedMask()
        {
            byte mask = 0;
            foreach (KeyValuePair<byte, PlayerPauseInfo> kvp in _players)
            {
                if (kvp.Value.IsPaused && kvp.Key < 8)
                {
                    mask |= (byte)(1 << kvp.Key);
                }
            }
            return mask;
        }

        public bool ShouldFreezeWorld()
        {
            if (_players.Count == 0)
            {
                return false;
            }

            bool allPaused = true;
            foreach (PlayerPauseInfo info in _players.Values)
            {
                if (!info.IsPaused)
                {
                    allPaused = false;
                }
            }

            return allPaused;
        }

        public bool IsAnyPlayerPaused()
        {
            foreach (PlayerPauseInfo info in _players.Values)
            {
                if (info.IsPaused)
                {
                    return true;
                }
            }
            return false;
        }

        public void Clear() => _players.Clear();
    }
}
