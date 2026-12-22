using System;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ThwargLauncher
{
    // Both URLs are derived locally. A feed cannot supply a command, a path or another host.
    [DataContract]
    internal sealed class UpdateRelease
    {
        [DataMember(Name = "version", IsRequired = true)] public string Version;
        [DataMember(Name = "notes", IsRequired = true)] public string Notes;
        [DataMember(Name = "size", IsRequired = true)] public long Size;
        [DataMember(Name = "sha256", IsRequired = true)] public string Sha256;
        internal string Filename => "ThwargLauncher-" + Version + ".msi";
    }

    internal static class UpdateService
    {
        internal const string BaseUrl = "https://thwargle.com/thwarglauncher/updates/";
        private const int ManifestLimit = 65536;
        private const int PackageLimit = 128 * 1024 * 1024;
        private static readonly HttpClient Client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        }) { Timeout = Timeout.InfiniteTimeSpan };

        [DataContract]
        private sealed class Envelope
        {
            [DataMember(Name = "payload", IsRequired = true)] public string Payload { get; set; }
            [DataMember(Name = "signature", IsRequired = true)] public string Signature { get; set; }
        }

        private static T ReadJson<T>(byte[] bytes)
        {
            using (var stream = new MemoryStream(bytes, false))
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }

        internal static X509Certificate2 Publisher()
        {
            using (var stream = typeof(UpdateService).Assembly.GetManifestResourceStream("ThwargLauncher.UpdateSigner.cer"))
            {
                if (stream == null) return null;
                using (var buffer = new MemoryStream())
                {
                    stream.CopyTo(buffer);
                    return new X509Certificate2(buffer.ToArray());
                }
            }
        }

        internal static UpdateRelease VerifyManifest(byte[] bytes, X509Certificate2 publisher, Version installed)
        {
            if (bytes.Length > ManifestLimit || publisher == null) throw new InvalidDataException("Invalid update manifest.");
            var envelope = ReadJson<Envelope>(bytes);
            byte[] payload = Convert.FromBase64String(envelope.Payload);
            using (var rsa = publisher.GetRSAPublicKey())
            {
                if (rsa == null || rsa.KeySize < 2048 || !rsa.VerifyData(payload, Convert.FromBase64String(envelope.Signature),
                    HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                    throw new InvalidDataException("The update signature could not be verified.");
            }
            var release = ReadJson<UpdateRelease>(payload);
            Version version;
            if (!Version.TryParse(release.Version, out version) || version.Revision != 0 ||
                version.ToString(4) != release.Version || version.Major > 255 || version.Minor > 255 ||
                version.Build > 65534 || release.Size <= 0 || release.Size > PackageLimit ||
                string.IsNullOrWhiteSpace(release.Notes) || release.Sha256 == null ||
                release.Sha256.Length != 64 || !System.Text.RegularExpressions.Regex.IsMatch(release.Sha256, "^[a-fA-F0-9]+$"))
                throw new InvalidDataException("Invalid update details.");
            return version > installed ? release : null;
        }

        private static async Task FetchAsync(HttpClient client, string filename, Stream output, long limit, IProgress<int> progress,
            CancellationToken token)
        {
            using (var response = await client.GetAsync(BaseUrl + filename, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false))
            {
                if (response.StatusCode != System.Net.HttpStatusCode.OK || response.Content.Headers.ContentLength > limit)
                    throw new InvalidDataException("The server did not return the expected update file.");
                using (var input = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (token.Register(input.Dispose))
                {
                    var buffer = new byte[65536];
                    long total = 0;
                    int count;
                    while ((count = await input.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) > 0)
                    {
                        total += count;
                        if (total > limit) throw new InvalidDataException("The download exceeds the expected size.");
                        await output.WriteAsync(buffer, 0, count, token).ConfigureAwait(false);
                        progress?.Report((int)(100 * total / limit));
                    }
                }
            }
        }

        internal static async Task<UpdateRelease> CheckAsync(X509Certificate2 publisher, CancellationToken token, HttpClient client = null, Version installed = null)
        {
            using (var bytes = new MemoryStream())
            {
                await FetchAsync(client ?? Client, "stable.json", bytes, ManifestLimit, null, token).ConfigureAwait(false);
                return VerifyManifest(bytes.ToArray(), publisher, installed ?? Assembly.GetExecutingAssembly().GetName().Version);
            }
        }

        internal static void VerifyPackage(Stream stream, UpdateRelease release)
        {
            stream.Position = 0;
            using (var hash = SHA256.Create())
                if (stream.Length != release.Size ||
                    !string.Equals(BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", ""),
                        release.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The installer did not match the signed release.");
        }

        private static string CacheFolder(string testCache)
        {
            return Path.Combine(testCache ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Thwargle Games", "ThwargLauncher", "Updates");
        }

        private static bool IsDownloadFolder(string directory)
        {
            Guid id;
            return Guid.TryParseExact(Path.GetFileName(directory), "N", out id) &&
                (File.GetAttributes(directory) & FileAttributes.ReparsePoint) == 0;
        }

        // On the next start, an active download or installer still owns a lock.
        // Never recursively delete a directory or follow a junction in the cache.
        internal static void CleanCache(string testCache = null)
        {
            try
            {
                string cache = CacheFolder(testCache);
                if (!Directory.Exists(cache) || (File.GetAttributes(cache) & FileAttributes.ReparsePoint) != 0) return;
                foreach (var folder in Directory.EnumerateDirectories(cache))
                {
                    try
                    {
                        if (!IsDownloadFolder(folder)) continue;
                        foreach (var file in Directory.EnumerateFiles(folder))
                            if (Regex.IsMatch(Path.GetFileName(file), @"\AThwargLauncher-[0-9]+\.[0-9]+\.[0-9]+\.0\.msi(?:\.part)?\z"))
                                File.Delete(file);
                        Directory.Delete(folder, false);
                    }
                    catch (IOException) { } // In use, already removed, or contains unrelated files.
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static void DiscardDownload(string path)
        {
            try
            {
                string directory = Path.GetDirectoryName(path);
                if (!IsDownloadFolder(directory)) return;
                File.Delete(path);
                Directory.Delete(directory, false);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        internal static async Task<string> DownloadAsync(UpdateRelease release, IProgress<int> progress, CancellationToken token,
            HttpClient client = null, string testCache = null)
        {
            string folder = Path.Combine(CacheFolder(testCache), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, release.Filename);
            string partial = path + ".part";
            try
            {
                using (var file = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    65536, FileOptions.Asynchronous))
                {
                    await FetchAsync(client ?? Client, release.Filename, file, release.Size, progress, token).ConfigureAwait(false);
                    VerifyPackage(file, release);
                    token.ThrowIfCancellationRequested();
                }
                File.Move(partial, path);
                return path;
            }
            catch
            {
                DiscardDownload(partial);
                throw;
            }
        }

        internal static async Task InstallAsync(string path, UpdateRelease release, Func<Task> closeLauncher,
            Action<FileStream> startInstaller = null)
        {
            // Recheck before closing the UI, then retain the lock through the handoff.
            // No Exit callback survives a failed save or a cancelled shutdown.
            using (var package = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Inheritable))
            {
                VerifyPackage(package, release);
                await closeLauncher();
                if (startInstaller != null) startInstaller(package);
                else InstallerProcess.Start(Path.Combine(Environment.SystemDirectory, "msiexec.exe"),
                    "/i \"" + path + "\" /norestart", package);
            }
        }
    }
}
