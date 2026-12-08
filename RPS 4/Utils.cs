using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;

namespace RPS
{
    public static class Utils
    {
        public static List<string> stringToList(string f)
        {
            if (string.IsNullOrEmpty(f)) return new List<string>();
            return new List<string>(f.Split(new[] { ";", Environment.NewLine, "\n" }, StringSplitOptions.RemoveEmptyEntries));
        }

        public static ConcurrentQueue<string> stringToConcurrentQueue(string f)
        {
            var cq = new ConcurrentQueue<string>();
            if (!string.IsNullOrEmpty(f))
            {
                foreach (string item in f.Split(new[] { ";", Environment.NewLine, "\n" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string trimmed = item.Trim();
                    if (trimmed.Length > 0) cq.Enqueue(trimmed);
                }
            }
            return cq;
        }

        public static bool LaunchExternal(string path, string arguments = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = path,
                    Arguments = arguments ?? string.Empty,
                    UseShellExecute = true
                };
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                Debug.WriteLine("LaunchExternal failed: " + ex.Message);
                return false;
            }
        }

        public static bool VerifySha256(string path, string expectedSha256)
        {
            if (!File.Exists(path) || string.IsNullOrWhiteSpace(expectedSha256)) return false;
            using var sha = SHA256.Create();
            using var stream = File.OpenRead(path);
            string actual = Convert.ToHexString(sha.ComputeHash(stream));
            return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        public static string addTrailingSlash(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }

        public static string HtmlDecode(string html)
        {
            return html == null ? null : WebUtility.HtmlDecode(html);
        }
    }
}
