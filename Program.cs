using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.UE4.Localization;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Readers;
using CUE4Parse.UE4.Versions;
using Newtonsoft.Json;
using SteamKit2;
using SteamKit2.Authentication;
using SteamKit2.CDN;

namespace TotFastGrabber;

internal static class Program
{
    private const uint AppId = 1304930;
    private const uint DepotId = 1304931;
    private const string Branch = "public";
    private const string AesKeyHex = "0x613E92E0F3CE880FC652EC86254E2581126AE86D63BA46550FB2CE0EC2EDA439";
    private const int PollIntervalSeconds = 3;

    private static readonly string RootDir = ResolveRootDirectory();
    private static readonly string TokenFile = Path.Combine(RootDir, "steam_token.json");

    // Target files inside OPP-WindowsClient.pak
    private static readonly string[] TargetFiles =
    [
        "OPP/Content/Localization/OPP_Game/en/OPP_Game.locres",
        "OPP/Content/Systems/CommunityEvents/CommunityEventsData.uasset",
        "OPP/Content/Systems/Progression/TrialChainingWeeklyEntriesData.uasset",
        "OPP/Content/Systems/Progression/TrialInfoData.uasset",
        "OPP/Content/Systems/Progression/ProgramInfoData.uasset",
        "OPP/Content/Systems/Config/LobbyData.uasset",
        "OPP/Content/Text/Objectives_Trials_BunkerLaboratory.uasset",
        "OPP/Content/Text/Objectives_MiniTrials.uasset",
        "OPP/Content/Text/Program_Trials.uasset",
        "OPP/Content/Text/Programs.uasset",
        "OPP/Config/DefaultEngine.ini",
        "OPP/Config/DefaultGame.ini",
        "OPP/Config/DefaultGameplayTags.ini"
    ];

    private static async Task Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        Directory.SetCurrentDirectory(RootDir);
        bool forceImmediate = args.Contains("--now", StringComparer.OrdinalIgnoreCase);

        Log("=== TOT FAST MANIFEST & CHUNK GRABBER ===");
        Log($"Working directory: {RootDir}");
        await EnsureOodleAsync();

        var session = new SteamSession();
        await session.ConnectAndLoginAsync();

        ulong lastManifestId = await session.GetCurrentManifestIdAsync();
        Log($"Current ManifestID ({Branch}): {lastManifestId}");

        if (forceImmediate)
        {
            Log("Flag --now is active: extracting current build immediately...");
            await GrabTargetAssetsAsync(session, lastManifestId);
        }

        Log($"Polling started every {PollIntervalSeconds}s. Waiting for manifest change...");
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(PollIntervalSeconds));
            try
            {
                if (!session.IsConnected)
                {
                    Log("Reconnecting to Steam...");
                    await session.ConnectAndLoginAsync();
                }

                ulong currentManifestId = await session.GetCurrentManifestIdAsync();
                if (OperatingSystem.IsWindows())
                {
                    Console.Title = $"TOT Grabber | Manifest: {currentManifestId} | Checked: {DateTime.Now:HH:mm:ss}";
                }

                if (currentManifestId != 0 && currentManifestId != lastManifestId)
                {
                    if (OperatingSystem.IsWindows())
                    {
                        Console.Beep(1000, 300);
                        Console.Beep(1400, 400);
                    }
                    Log($"[!] NEW MANIFEST DETECTED: {lastManifestId} -> {currentManifestId}");
                    lastManifestId = currentManifestId;

                    await GrabTargetAssetsAsync(session, currentManifestId);
                    Log("Extraction complete. Continuing monitoring...");
                }
            }
            catch (Exception ex)
            {
                Log($"[ERR] Check failed: {ex.Message}");
            }
        }
    }

    private static string ResolveRootDirectory()
    {
        string baseDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dirInfo = new DirectoryInfo(baseDir);

        // If running via dotnet run from bin\Release\net10.0 — move up to the project root
        if (dirInfo.Parent?.Parent?.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) == true)
        {
            return dirInfo.Parent.Parent.Parent?.FullName ?? baseDir;
        }

        return baseDir;
    }

    private static async Task EnsureOodleAsync()
    {
        string localOodle = Path.Combine(RootDir, "oo2core_9_win64.dll");
        if (!File.Exists(localOodle))
        {
            string[] candidates =
            [
                Path.Combine(AppContext.BaseDirectory, "oo2core_9_win64.dll"),
                @"C:\Program Files (x86)\Steam\steamapps\common\The Outlast Trials\OPP\Binaries\Win64\oo2core_9_win64.dll",
                @"D:\SteamLibrary\steamapps\common\The Outlast Trials\OPP\Binaries\Win64\oo2core_9_win64.dll",
                @"E:\SteamLibrary\steamapps\common\The Outlast Trials\OPP\Binaries\Win64\oo2core_9_win64.dll"
            ];

            string? found = candidates.FirstOrDefault(File.Exists);
            if (found != null)
            {
                File.Copy(found, localOodle, true);
                Log($"Copied Oodle DLL: {found}");
            }
            else
            {
                Log("Downloading oo2core_9_win64.dll...");
                await OodleHelper.DownloadOodleDllAsync();
            }
        }

        OodleHelper.Initialize(localOodle);
    }

    private static async Task GrabTargetAssetsAsync(SteamSession session, ulong manifestId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Log($"Downloading manifest {manifestId}...");

        var (manifest, cdnClient, servers, depotKey) = await session.DownloadManifestAsync(manifestId);
        var pakFile = manifest.Files?
            .Where(f => f.FileName.EndsWith(".pak", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.TotalSize)
            .FirstOrDefault();

        if (pakFile == null)
        {
            Log("[ERR] No .pak file found in manifest!");
            return;
        }

        Log($"Found archive: {pakFile.FileName} ({pakFile.TotalSize / (1024 * 1024)} MB, chunks: {pakFile.Chunks.Count})");

        using var pakStream = new SteamCdnPakStream(
            DepotId,
            pakFile,
            depotKey,
            cdnClient,
            servers
        );

        var provider = new StreamedFileProvider("OPP", new VersionContainer(EGame.GAME_OutlastTrials));
        provider.RegisterVfs(Path.GetFileName(pakFile.FileName), [pakStream]);
        provider.Initialize();
        provider.SubmitKey(new FGuid(), new FAesKey(AesKeyHex));
        provider.PostMount();

        string outRoot = Path.Combine(RootDir, $"exported_{manifestId}");
        string rawDir = Path.Combine(outRoot, "Raw");
        string parsedDir = Path.Combine(outRoot, "Parsed");
        Directory.CreateDirectory(rawDir);
        Directory.CreateDirectory(parsedDir);

        foreach (string target in TargetFiles)
        {
            var filesToSave = new List<string> { target };
            if (target.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            {
                string baseNoExt = target[..^7];
                filesToSave.Add(baseNoExt + ".uexp");
                filesToSave.Add(baseNoExt + ".ubulk");
            }

            foreach (string filePath in filesToSave)
            {
                if (provider.TrySaveAsset(filePath, out byte[]? rawBytes) && rawBytes != null)
                {
                    string destPath = Path.Combine(rawDir, filePath.Replace('/', Path.DirectorySeparatorChar));
                    string? dirName = Path.GetDirectoryName(destPath);
                    if (!string.IsNullOrEmpty(dirName))
                        Directory.CreateDirectory(dirName);

                    await File.WriteAllBytesAsync(destPath, rawBytes);
                    Log($"  [+] Saved: {filePath} ({rawBytes.Length / 1024.0:F1} KB)");

                    if (filePath.EndsWith(".locres", StringComparison.OrdinalIgnoreCase))
                    {
                        ExportLocresToJson(rawBytes, Path.Combine(parsedDir, Path.GetFileNameWithoutExtension(filePath) + ".json"));
                    }
                    else if (filePath.EndsWith(".ini", StringComparison.OrdinalIgnoreCase))
                    {
                        string iniOut = Path.Combine(parsedDir, Path.GetFileName(filePath));
                        await File.WriteAllBytesAsync(iniOut, rawBytes);
                        Log($"  [INI] Config copied to Parsed: {Path.GetFileName(iniOut)}");
                    }
                }
            }

            if (target.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    string pkgPath = target[..^7];
                    var pkg = provider.LoadPackage(pkgPath);
                    var exports = pkg.GetExports();
                    string json = JsonConvert.SerializeObject(exports, Formatting.Indented);
                    string jsonOut = Path.Combine(parsedDir, Path.GetFileNameWithoutExtension(target) + ".json");
                    await File.WriteAllTextAsync(jsonOut, json, Encoding.UTF8);
                    Log($"  [JSON] Parsed asset: {Path.GetFileName(jsonOut)}");
                }
                catch (Exception ex)
                {
                    Log($"  [WARN] Failed to serialize {Path.GetFileName(target)} to JSON: {ex.Message}");
                }
            }
        }

        sw.Stop();
        Log($"Done in {sw.Elapsed.TotalSeconds:F2}s! Downloaded over network: {pakStream.BytesDownloaded / (1024.0 * 1024.0):F2} MB (instead of 45+ GB).");
        Log($"Output directory: {outRoot}");
    }

    private static void ExportLocresToJson(byte[] locresBytes, string outputJsonPath)
    {
        using var archive = new FByteArchive("OPP_Game.locres", locresBytes);
        var locres = new FTextLocalizationResource(archive);
        var result = new Dictionary<string, Dictionary<string, string>>();

        foreach (var (nsKey, entries) in locres.Entries)
        {
            string ns = nsKey.Str ?? "";
            if (!result.TryGetValue(ns, out var dict))
            {
                dict = new Dictionary<string, string>();
                result[ns] = dict;
            }
            foreach (var (key, entry) in entries)
            {
                dict[key.Str ?? ""] = entry.LocalizedString ?? "";
            }
        }

        string json = JsonConvert.SerializeObject(result, Formatting.Indented);
        File.WriteAllText(outputJsonPath, json, Encoding.UTF8);
        Log($"  [JSON] Localization saved: {Path.GetFileName(outputJsonPath)}");
    }

    private static void Log(string msg) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");

    // ================= STREAMED ACCESS TO STEAM CDN CHUNKS =================

    private sealed class SteamCdnPakStream : Stream
    {
        private readonly uint _depotId;
        private readonly DepotManifest.FileData _fileData;
        private readonly List<DepotManifest.ChunkData> _sortedChunks;
        private readonly byte[] _depotKey;
        private readonly Client _cdnClient;
        private readonly IReadOnlyList<Server> _servers;
        private readonly ConcurrentDictionary<string, byte[]> _chunkCache = new();
        private long _position;
        private long _bytesDownloaded;

        public long BytesDownloaded => Interlocked.Read(ref _bytesDownloaded);

        public SteamCdnPakStream(
            uint depotId,
            DepotManifest.FileData fileData,
            byte[] depotKey,
            Client cdnClient,
            IReadOnlyList<Server> servers)
        {
            _depotId = depotId;
            _fileData = fileData;
            _sortedChunks = fileData.Chunks.OrderBy(c => c.Offset).ToList();
            _depotKey = depotKey;
            _cdnClient = cdnClient;
            _servers = servers;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => (long)_fileData.TotalSize;

        public override long Position
        {
            get => _position;
            set => _position = value;
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            _position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            return _position;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= Length || count <= 0)
                return 0;

            int toRead = (int)Math.Min(count, Length - _position);
            int totalRead = 0;

            while (totalRead < toRead)
            {
                ulong currentOffset = (ulong)(_position + totalRead);
                var chunk = FindChunk(currentOffset)
                    ?? throw new IOException($"Chunk for offset {currentOffset} not found.");

                byte[] chunkBytes = GetChunkData(chunk);
                int offsetInChunk = (int)(currentOffset - chunk.Offset);
                int available = chunkBytes.Length - offsetInChunk;
                int copyLen = Math.Min(toRead - totalRead, available);

                Buffer.BlockCopy(chunkBytes, offsetInChunk, buffer, offset + totalRead, copyLen);
                totalRead += copyLen;
            }

            _position += totalRead;
            return totalRead;
        }

        private DepotManifest.ChunkData? FindChunk(ulong offset)
        {
            int lo = 0;
            int hi = _sortedChunks.Count - 1;
            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) / 2);
                var c = _sortedChunks[mid];
                if (offset < c.Offset)
                    hi = mid - 1;
                else if (offset >= c.Offset + c.UncompressedLength)
                    lo = mid + 1;
                else
                    return c;
            }
            return null;
        }

        private byte[] GetChunkData(DepotManifest.ChunkData chunk)
        {
            string key = Convert.ToHexString(chunk.ChunkID!);
            if (_chunkCache.TryGetValue(key, out byte[]? cached))
                return cached;

            byte[] dest = new byte[chunk.UncompressedLength];
            Exception? lastEx = null;

            foreach (var server in _servers.Take(5))
            {
                try
                {
                    int written = _cdnClient
                        .DownloadDepotChunkAsync(_depotId, chunk, server, dest, _depotKey)
                        .GetAwaiter()
                        .GetResult();

                    if (written != dest.Length)
                        Array.Resize(ref dest, written);

                    Interlocked.Add(ref _bytesDownloaded, chunk.CompressedLength);
                    _chunkCache[key] = dest;
                    return dest;
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
            }

            throw new IOException($"Failed to download chunk {key} from any CDN.", lastEx);
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // ================= STEAM AUTHENTICATION & CLIENT =================

    private sealed class SteamSession
    {
        private readonly SteamClient _client;
        private readonly CallbackManager _callbacks;
        private readonly SteamUser _user;
        private readonly SteamApps _apps;
        private readonly SteamContent _content;
        private readonly Client _cdnClient;
        private bool _isRunning;
        private TaskCompletionSource<bool>? _connectTcs;
        private TaskCompletionSource<SteamUser.LoggedOnCallback>? _logonTcs;

        public bool IsConnected => _client.IsConnected;

        public SteamSession()
        {
            _client = new SteamClient();
            _callbacks = new CallbackManager(_client);
            _user = _client.GetHandler<SteamUser>()!;
            _apps = _client.GetHandler<SteamApps>()!;
            _content = _client.GetHandler<SteamContent>()!;
            _cdnClient = new Client(_client);

            _callbacks.Subscribe<SteamClient.ConnectedCallback>(_ => _connectTcs?.TrySetResult(true));
            _callbacks.Subscribe<SteamClient.DisconnectedCallback>(_ => _connectTcs?.TrySetException(new Exception("Disconnected")));
            _callbacks.Subscribe<SteamUser.LoggedOnCallback>(cb => _logonTcs?.TrySetResult(cb));
        }

        public async Task ConnectAndLoginAsync()
        {
            if (!_isRunning)
            {
                _isRunning = true;
                _ = Task.Run(() =>
                {
                    while (_isRunning)
                        _callbacks.RunWaitCallbacks(TimeSpan.FromMilliseconds(100));
                });
            }

            _connectTcs = new TaskCompletionSource<bool>();
            _client.Connect();
            await _connectTcs.Task;

            SavedToken? saved = LoadToken();
            if (saved != null)
            {
                _logonTcs = new TaskCompletionSource<SteamUser.LoggedOnCallback>();
                _user.LogOn(new SteamUser.LogOnDetails
                {
                    Username = saved.Username,
                    AccessToken = saved.RefreshToken,
                    ShouldRememberPassword = true
                });

                var cb = await _logonTcs.Task;
                if (cb.Result == EResult.OK)
                {
                    Log($"Logged in using saved token ({saved.Username}).");
                    return;
                }
                Log($"Saved token expired ({cb.Result}), re-authentication required.");
            }

            Console.Write("Steam Username: ");
            string username = Console.ReadLine()?.Trim() ?? "";
            Console.Write("Steam Password: ");
            string password = ReadPassword();

            var authSession = await _client.Authentication.BeginAuthSessionViaCredentialsAsync(
                new AuthSessionDetails
                {
                    Username = username,
                    Password = password,
                    IsPersistentSession = true,
                    Authenticator = new UserConsoleAuthenticator()
                });

            var pollResponse = await authSession.PollingWaitForResultAsync();
            SaveToken(new SavedToken(pollResponse.AccountName, pollResponse.RefreshToken));

            _logonTcs = new TaskCompletionSource<SteamUser.LoggedOnCallback>();
            _user.LogOn(new SteamUser.LogOnDetails
            {
                Username = pollResponse.AccountName,
                AccessToken = pollResponse.RefreshToken,
                ShouldRememberPassword = true
            });

            var loginCb = await _logonTcs.Task;
            if (loginCb.Result != EResult.OK)
                throw new Exception($"Steam login failed: {loginCb.Result}");

            Log($"Successfully logged in to Steam ({pollResponse.AccountName}). Token saved.");
        }

        public async Task<ulong> GetCurrentManifestIdAsync()
        {
            var pics = await _apps.PICSGetProductInfo(new SteamApps.PICSRequest(AppId), null);
            var appInfo = pics.Results?.FirstOrDefault()?.Apps[AppId];
            if (appInfo == null)
                return 0;

            string? gidStr = appInfo.KeyValues["depots"][DepotId.ToString()]["manifests"][Branch]["gid"].Value;
            return ulong.TryParse(gidStr, out ulong gid) ? gid : 0;
        }

        public async Task<(DepotManifest Manifest, Client Cdn, IReadOnlyList<Server> Servers, byte[] DepotKey)> DownloadManifestAsync(ulong manifestId)
        {
            var keyRes = await _apps.GetDepotDecryptionKey(DepotId, AppId);
            byte[] depotKey = keyRes.DepotKey;

            var servers = (await _content.GetServersForSteamPipe()).ToList();
            ulong reqCode = await _content.GetManifestRequestCode(DepotId, AppId, manifestId, Branch);

            Exception? lastEx = null;
            foreach (var server in servers.Take(5))
            {
                try
                {
                    var manifest = await _cdnClient.DownloadManifestAsync(DepotId, manifestId, reqCode, server, depotKey);
                    return (manifest, _cdnClient, servers, depotKey);
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                }
            }

            throw new Exception("Failed to download manifest from any CDN.", lastEx);
        }

        private static SavedToken? LoadToken()
        {
            string fallbackToken = Path.Combine(AppContext.BaseDirectory, "steam_token.json");
            if (!File.Exists(TokenFile) && File.Exists(fallbackToken))
            {
                try { File.Copy(fallbackToken, TokenFile, true); } catch { }
            }

            if (!File.Exists(TokenFile))
                return null;
            try
            {
                return System.Text.Json.JsonSerializer.Deserialize<SavedToken>(File.ReadAllText(TokenFile));
            }
            catch
            {
                return null;
            }
        }

        private static void SaveToken(SavedToken token) =>
            File.WriteAllText(TokenFile, System.Text.Json.JsonSerializer.Serialize(token));

        private static string ReadPassword()
        {
            var sb = new StringBuilder();
            while (true)
            {
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    Console.WriteLine();
                    break;
                }
                if (key.Key == ConsoleKey.Backspace && sb.Length > 0)
                {
                    sb.Length--;
                    continue;
                }
                if (!char.IsControl(key.KeyChar))
                    sb.Append(key.KeyChar);
            }
            return sb.ToString();
        }

        private sealed record SavedToken(string Username, string RefreshToken);
    }
}