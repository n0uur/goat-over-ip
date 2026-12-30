using System;
using System.Diagnostics;
using System.IO;
using BepInEx.Logging;

namespace GoatOverIP.Plugin.Runtime
{
    public sealed class FileLogger : IDisposable
    {
        private readonly ManualLogSource _bepInExLog;
        private readonly object _gate = new object();
        private StreamWriter _writer;
        public string LogFilePath { get; private set; }

        public FileLogger(ManualLogSource bepInExLog, string directory, string roleTag)
        {
            _bepInExLog = bepInExLog;
            try
            {
                Directory.CreateDirectory(directory);
                int pid = Process.GetCurrentProcess().Id;
                string safeTag = string.IsNullOrEmpty(roleTag) ? "auto" : roleTag.ToLowerInvariant();
                LogFilePath = Path.Combine(directory, $"goip-{safeTag}-{pid}.log");
                FileStream fs = new FileStream(LogFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                _writer = new StreamWriter(fs) { AutoFlush = true };
                Info($"Log initialized: {LogFilePath}");
            }
            catch (Exception ex)
            {
                _bepInExLog?.LogWarning($"Failed to open per-instance log file: {ex.Message}");
            }
        }

        public void Info(string message) => Write("INFO", message, () => _bepInExLog?.LogInfo(message));
        public void Warn(string message) => Write("WARN", message, () => _bepInExLog?.LogWarning(message));
        public void Error(string message) => Write("ERROR", message, () => _bepInExLog?.LogError(message));

        private void Write(string level, string message, Action mirror)
        {
            mirror?.Invoke();
            lock (_gate)
            {
                if (_writer == null) return;
                try
                {
                    _writer.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [{level}] {message}");
                }
                catch
                {
                    // Ignore file I/O errors during shutdown.
                }
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _writer?.Dispose();
                _writer = null;
            }
        }
    }
}
