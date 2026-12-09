using System;
using System.IO;
using System.Text;

namespace RotinaClone.App.Helpers
{
    public static class LogHelper
    {
        private static readonly object FileLock = new object();
        private static readonly StringBuilder MemoryBuffer = new StringBuilder();
        private const int MaxMemoryChars = 200_000;

        public static string LogFilePath { get; } = ResolveLogPath();

        public static event Action<string>? LogAdded;

        static LogHelper()
        {
            EnsureLogFile();
        }

        private static string ResolveLogPath()
        {
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrWhiteSpace(localAppData))
                {
                    string dir = Path.Combine(localAppData, "RotinaClone", "logs");
                    Directory.CreateDirectory(dir);
                    return Path.Combine(dir, "log.txt");
                }
            }
            catch
            {
                // Fallback to Temp directory (e.g. restricted WinPE profile)
            }

            string fallbackDir = Path.Combine(Path.GetTempPath(), "RotinaClone", "logs");
            try { Directory.CreateDirectory(fallbackDir); } catch { }
            return Path.Combine(fallbackDir, "log.txt");
        }

        private static void EnsureLogFile()
        {
            lock (FileLock)
            {
                try
                {
                    var folder = Path.GetDirectoryName(LogFilePath);
                    if (!string.IsNullOrEmpty(folder) && !Directory.Exists(folder))
                    {
                        Directory.CreateDirectory(folder);
                    }

                    if (!File.Exists(LogFilePath))
                    {
                        File.WriteAllText(LogFilePath, string.Empty, Encoding.UTF8);
                    }
                }
                catch
                {
                    // Keep memory buffer functioning even if disk is read-only
                }
            }
        }

        public static void AppendLog(string message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;

            string entry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message.TrimEnd()}{Environment.NewLine}";

            lock (FileLock)
            {
                MemoryBuffer.Append(entry);
                if (MemoryBuffer.Length > MaxMemoryChars)
                {
                    MemoryBuffer.Remove(0, MemoryBuffer.Length - MaxMemoryChars);
                }

                try
                {
                    EnsureLogFile();
                    using var fs = new FileStream(LogFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    using var writer = new StreamWriter(fs, Encoding.UTF8);
                    writer.Write(entry);
                }
                catch
                {
                    // Ignore disk write failure; memory buffer still holds logs
                }
            }

            try
            {
                LogAdded?.Invoke(entry);
            }
            catch
            {
                // Never let subscriber errors break logging
            }
        }

        public static string ReadAllLogs()
        {
            lock (FileLock)
            {
                try
                {
                    if (File.Exists(LogFilePath))
                    {
                        using var fs = new FileStream(LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(fs, Encoding.UTF8);
                        string content = reader.ReadToEnd();
                        if (!string.IsNullOrWhiteSpace(content))
                        {
                            return content;
                        }
                    }
                }
                catch
                {
                    // Fallback to memory buffer
                }

                return MemoryBuffer.ToString();
            }
        }

        public static void ClearLogs()
        {
            lock (FileLock)
            {
                MemoryBuffer.Clear();
                try
                {
                    if (File.Exists(LogFilePath))
                    {
                        using var fs = new FileStream(LogFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                        fs.SetLength(0);
                    }
                }
                catch
                {
                    // Ignore
                }
            }
        }
    }
}
