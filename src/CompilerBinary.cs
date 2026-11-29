extern alias References;
using System;
using System.IO;
using System.Net;
using System.Net.Cache;
using System.Security.Cryptography;
using System.Threading;
using Oxide.Core;
#if !NET
using References::Mono.Unix.Native;
#endif

namespace Oxide.CSharp
{
    internal class CompilerBinary
    {
        private const int DownloadAttempts = 3;

        private readonly string _url;
        private readonly string _sha256;
        private long _verifiedLength = -1;
        private DateTime _verifiedWriteTime;

        public string FilePath { get; }

        public bool Exists
        {
            get { return File.Exists(FilePath); }
        }

        public CompilerBinary(string filePath, string url, string sha256)
        {
            FilePath = filePath;
            _url = url;
            _sha256 = sha256;
        }

        internal static string BuildUrl(string baseUrl, string folder, string file)
        {
            if (!baseUrl.EndsWith("/", StringComparison.Ordinal))
            {
                baseUrl += "/";
            }

            return baseUrl + folder + "/" + file;
        }

        internal static bool Matches(string path, string sha256Hex)
        {
            if (!File.Exists(path))
            {
                return false;
            }

            using (SHA256 sha256 = SHA256.Create())
            using (FileStream stream = File.OpenRead(path))
            {
                string actual = BitConverter.ToString(sha256.ComputeHash(stream)).Replace("-", string.Empty);
                return string.Equals(actual, sha256Hex.Trim(), StringComparison.OrdinalIgnoreCase);
            }
        }

        public bool Prepare(bool verify)
        {
            string fileName = Path.GetFileName(FilePath);

            if (!verify && UnchangedSinceVerified())
            {
                return true;
            }

            if (Matches(FilePath, _sha256))
            {
                RememberVerified();
                return SetExecutable();
            }

            Interface.Oxide.LogInfo($"[CSharp] Downloading {fileName} {CompilerPin.Version}. . .");
            if (Download())
            {
                Interface.Oxide.LogInfo($"[CSharp] Downloaded {fileName} {CompilerPin.Version} and verified its SHA-256");
                RememberVerified();
                return SetExecutable();
            }

            if (Exists && !verify)
            {
                Interface.Oxide.LogWarning($"[CSharp] Could not get compiler version {CompilerPin.Version} from {_url}, using the existing {fileName} which does not match the pinned hash");
                return SetExecutable();
            }

            Interface.Oxide.LogError($"[CSharp] Failed to get compiler version {CompilerPin.Version} from {_url}, please download it manually and save it as {FilePath}");
            return false;
        }

        private bool UnchangedSinceVerified()
        {
            FileInfo file = new FileInfo(FilePath);
            return file.Exists && file.Length == _verifiedLength && file.LastWriteTimeUtc == _verifiedWriteTime;
        }

        private void RememberVerified()
        {
            FileInfo file = new FileInfo(FilePath);
            _verifiedLength = file.Length;
            _verifiedWriteTime = file.LastWriteTimeUtc;
        }

        private bool Download()
        {
            string tempPath = FilePath + ".tmp";
            try
            {
                byte[] data = DownloadBytes();
                if (data == null)
                {
                    return false;
                }

                File.WriteAllBytes(tempPath, data);
                if (!Matches(tempPath, _sha256))
                {
                    Interface.Oxide.LogError($"[CSharp] The download from {_url} does not match the pinned SHA-256 {_sha256}, discarding it");
                    File.Delete(tempPath);
                    return false;
                }

                if (File.Exists(FilePath))
                {
                    File.Delete(FilePath);
                }

                File.Move(tempPath, FilePath);
                return true;
            }
            catch (Exception exception)
            {
                Interface.Oxide.LogException($"Unexpected error while downloading {_url}", exception);
                try
                {
                    File.Delete(tempPath);
                }
                catch (Exception)
                {
                }

                return false;
            }
        }

        private byte[] DownloadBytes()
        {
            for (int attempt = 1; attempt <= DownloadAttempts; attempt++)
            {
                try
                {
                    HttpWebRequest request = (HttpWebRequest)WebRequest.Create(_url);
                    request.AllowAutoRedirect = true;
                    request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
                    request.Timeout = 30000;
                    request.ReadWriteTimeout = 60000;

                    using (HttpWebResponse response = (HttpWebResponse)request.GetResponse())
                    using (Stream stream = response.GetResponseStream())
                    using (MemoryStream buffer = new MemoryStream())
                    {
                        stream.CopyTo(buffer);
                        return buffer.ToArray();
                    }
                }
                catch (WebException exception)
                {
                    Interface.Oxide.LogWarning($"[CSharp] Download attempt {attempt} of {DownloadAttempts} failed: {exception.Message}");
                    Thread.Sleep(1000);
                }
            }

            return null;
        }

        private bool SetExecutable()
        {
            if (Environment.OSVersion.Platform != PlatformID.Unix && Environment.OSVersion.Platform != PlatformID.MacOSX)
            {
                return true;
            }

            try
            {
#if NET
                File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#else
                Syscall.chmod(FilePath, FilePermissions.S_IRWXU);
#endif
                return true;
            }
            catch (Exception exception)
            {
                Interface.Oxide.LogException($"Could not set {FilePath} as executable, please set manually", exception);
                return false;
            }
        }
    }
}
