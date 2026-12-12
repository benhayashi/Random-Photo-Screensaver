using System;
using System.Diagnostics;
using System.IO;

namespace RPS
{
    internal static class StartupProfiler
    {
        private static readonly string LogPath = Environment.GetEnvironmentVariable("RPS_PROFILE_LOG");
        private static readonly Stopwatch Sw = Stopwatch.StartNew();
        private static readonly object Sync = new();

        public static bool Enabled => !string.IsNullOrWhiteSpace(LogPath);

        public static void Mark(string phase)
        {
            if (!Enabled) return;
            try
            {
                lock (Sync)
                {
                    File.AppendAllText(LogPath!, $"{Sw.ElapsedMilliseconds,6} ms | {phase}{Environment.NewLine}");
                }
            }
            catch { }
        }
    }
}
