using BepInEx;
using BepInEx.Configuration;
using BepInEx.Bootstrap;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.UI;
using UnityEngine.SceneManagement;
using TMPro;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using System.Linq;
using System;
using System.Reflection;
using System.IO;
using System.Security.Cryptography;
using SBGL.UnifiedMod.Core;
using SBGL.UnifiedMod.Utils;
using HarmonyLib;
using Steamworks; // Added for P2P Networking

namespace SBGL.UnifiedMod.Features.CompetitivePluginCheck
{

    public class ProSeriesEvent
    {
        public string name;
        public string event_date;
    }

    public class MatchEntry
    {
        public string match_summary;
        public string match_date;
    }

    public class CompetitivePluginCheck : MonoBehaviour
    {
        // Config entry references (injected by UnifiedPlugin)
        private ConfigEntry<float> _configX, _configY, _configWidth, _configAlpha, _configUpdateInterval;
        private ConfigEntry<float> _configCompliancePanelX, _configCompliancePanelY;
        private ConfigEntry<bool> _configHideUIWindow, _configShowModList, _configShowDebugWindow;
        private ConfigEntry<bool> _configMelonLoaderChatEnabled;
        private ConfigEntry<string> _configPlayerId;
        private const string ALLOWED_MODS_URL = "https://gist.githubusercontent.com/Kingcox22/59765f02af8dd87179ca920409ff3b27/raw/Approved_Mods.json";
        private const string UNIFIED_MOD_GUID = "com.sbgl.unified";
        private const string THUNDERSTORE_PACKAGE_URL = "https://thunderstore.io/api/experimental/package/KingCox22/SBGL_UnifiedMod/";
        private const float RELEASE_CHECK_INTERVAL = 900f; // Thunderstore is re-checked at most every 15 minutes

        public static CompetitivePluginCheck Instance { get; private set; }

        // --- NETWORKING CONSTANTS ---
        internal const int SBGL_NET_CHANNEL = 2622;
        public static int NetChannel => SBGL_NET_CHANNEL;
        private Dictionary<ulong, string> _remotePlayerMods = new Dictionary<ulong, string>();
        private Dictionary<ulong, string> _playerDisplayNames = new Dictionary<ulong, string>();
        
        // --- PLAYER COMPLIANCE TRACKING ---
        private class PlayerComplianceStatus
        {
            public ulong SteamId { get; set; }
            public bool HasReportedMods { get; set; }
            public bool IsCompliant { get; set; } // Running a manifest-matching SBGL.UnifiedMod
            public bool HasMelonLoader { get; set; }
            public string ModList { get; set; }
            public float FirstSeenTime { get; set; }

            // --- v2 report fields (receiver-verified) ---

            /// <summary>True when this peer sent a v2 report we could verify ourselves.</summary>
            public bool HasVerifiedReport { get; set; }

            /// <summary>Legacy v1 report: carries no GUIDs or hashes, so nothing can be verified.</summary>
            public bool IsLegacyReport { get; set; }

            /// <summary>Plugins this peer reported that fail OUR copy of the manifest.</summary>
            public List<string> FailedPlugins { get; } = new List<string>();

            /// <summary>
            /// The peer's last v2 report, kept so it can be checked again once our manifest
            /// loads instead of waiting for the next broadcast.
            /// </summary>
            public string LastVerifiablePayload { get; set; }

            /// <summary>
            /// We failed to load the approved-mods list, so this player could not be checked.
            /// Counts as non-compliant: an unchecked player is never shown as clean.
            /// </summary>
            public bool CannotVerify { get; set; }

            /// <summary>The peer's own local scan verdict, as self-reported.</summary>
            public bool SelfReportedIllegal { get; set; }

            /// <summary>Why this peer's Unified Mod failed, when the cause is its version.</summary>
            public UnifiedVersionState UnifiedVersionState { get; set; } = UnifiedVersionState.Current;

            /// <summary>Set while this peer passes on a previous release that is about to expire.</summary>
            public DateTime? UpdateDeadlineUtc { get; set; }

            /// <summary>
            /// Set once this player has gone past the reporting window without sending
            /// anything. Distinct from HasReportedMods:false, which also covers players
            /// still inside the grace period - without this the UI cannot tell "still
            /// waiting" from "never answered" and shows both as pending.
            /// </summary>
            public bool TimedOut { get; set; }

            /// <summary>
            /// Last verdict we logged for this player. Peers re-send their report every few
            /// seconds, so logging on every receive buried the log in identical errors.
            /// </summary>
            public string LastLoggedVerdict { get; set; }
        }

        private class LocalPluginScanResult
        {
            public List<string> MissingModNames { get; } = new List<string>();
            public List<string> TamperedModNames { get; } = new List<string>();

            /// <summary>
            /// Installed mods that are not on the approved list. These used to set
            /// HasIllegalMods without keeping the name, so our own row could only show an
            /// unnamed "scan failed" warning while every mod still rendered as a pass.
            /// </summary>
            public List<string> UnapprovedModNames { get; } = new List<string>();
            public List<string> SuspiciousRuntimeAssemblies { get; } = new List<string>();
            public bool HasIllegalMods { get; set; }

            /// <summary>
            /// Set when our own Unified Mod fails its hash pin only because it is a different
            /// release (older, or newer and awaiting approval). Kept out of TamperedModNames so
            /// the player is told to update rather than accused of illegal mods.
            /// </summary>
            public UnifiedVersionState OwnUnifiedVersionState { get; set; } = UnifiedVersionState.Current;
        }

        private sealed class AllowedModsSnapshot
        {
            // allowedHashesByGuid: null value = guid present in manifest but no hash constraints (legacy text format)
            // non-null value = set of acceptable sha256 hex strings for that guid's assemblies
            public static readonly AllowedModsSnapshot Empty = new AllowedModsSnapshot(
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                null, null, null);

            private readonly HashSet<string> _allowedGuids;
            private readonly Dictionary<string, string> _displayNamesByGuid;
            private readonly Dictionary<string, HashSet<string>> _allowedHashesByGuid; // null = no hash enforcement
            private readonly Dictionary<string, string> _versionsByGuid; // null = manifest carries no versions
            private readonly Dictionary<string, DateTime> _hashExpiryUtc; // hash -> last moment it is accepted

            private AllowedModsSnapshot(
                HashSet<string> allowedGuids,
                Dictionary<string, string> displayNamesByGuid,
                Dictionary<string, HashSet<string>> allowedHashesByGuid,
                Dictionary<string, string> versionsByGuid,
                Dictionary<string, DateTime> hashExpiryUtc)
            {
                _allowedGuids = allowedGuids;
                _displayNamesByGuid = displayNamesByGuid;
                _allowedHashesByGuid = allowedHashesByGuid;
                _versionsByGuid = versionsByGuid;
                _hashExpiryUtc = hashExpiryUtc;
            }

            /// <summary>
            /// When this hash stops being accepted, or null if it never expires. Lets the
            /// previous release stay valid while a new one is still processing on Thunderstore.
            /// </summary>
            public DateTime? GetHashExpiryUtc(string sha256)
            {
                if (_hashExpiryUtc == null || string.IsNullOrWhiteSpace(sha256)) return null;
                return _hashExpiryUtc.TryGetValue(sha256, out var expiry) ? expiry : (DateTime?)null;
            }

            /// <summary>The version the manifest pins for this GUID, or null if it names none.</summary>
            public System.Version GetApprovedVersion(string guid)
            {
                if (_versionsByGuid == null || string.IsNullOrWhiteSpace(guid)) return null;
                return _versionsByGuid.TryGetValue(guid, out string v) && System.Version.TryParse(v, out var parsed) ? parsed : null;
            }

            public int Count => _displayNamesByGuid.Count;
            public bool HasHashConstraints => _allowedHashesByGuid != null;

            public IEnumerable<string> DisplayNames => _displayNamesByGuid.Values;

            public bool ContainsGuid(string guid)
            {
                return !string.IsNullOrWhiteSpace(guid) && _allowedGuids.Contains(guid);
            }

            /// <summary>Returns the set of allowed SHA-256 hashes for the given GUID, or null if no constraints.</summary>
            public HashSet<string> GetAllowedHashes(string guid)
            {
                if (_allowedHashesByGuid == null || string.IsNullOrWhiteSpace(guid)) return null;
                _allowedHashesByGuid.TryGetValue(guid, out var hashes);
                return hashes;
            }

            public IEnumerable<string> GetMissingModNames(HashSet<string> installedGuids)
            {
                foreach (var entry in _displayNamesByGuid)
                {
                    if (ShouldIgnorePluginGuid(entry.Key) || installedGuids.Contains(entry.Key)) continue;
                    yield return entry.Value;
                }
            }

            /// <summary>Parses the new JSON manifest format (version 1).</summary>
            public static AllowedModsSnapshot FromJson(string json)
            {
                var allowedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var displayNamesByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var allowedHashesByGuid = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                var versionsByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var hashExpiryUtc = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    var root = JObject.Parse(json);
                    var mods = root["mods"] as JArray;
                    if (mods == null) return Empty;

                    foreach (var mod in mods)
                    {
                        string guid = mod["guid"]?.Value<string>();
                        string name = mod["name"]?.Value<string>();
                        if (string.IsNullOrWhiteSpace(guid)) continue;

                        allowedGuids.Add(guid);
                        displayNamesByGuid[guid] = string.IsNullOrWhiteSpace(name) ? guid : name;

                        string version = mod["version"]?.Value<string>();
                        if (!string.IsNullOrWhiteSpace(version))
                            versionsByGuid[guid] = version.Trim();

                        var assemblies = mod["assemblies"] as JArray;
                        if (assemblies != null && assemblies.Count > 0)
                        {
                            var hashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var asm in assemblies)
                            {
                                string sha256 = asm["sha256"]?.Value<string>();
                                if (!string.IsNullOrWhiteSpace(sha256))
                                    hashes.Add(sha256);

                                // Optional "validUntil" (ISO 8601, UTC): a grace period for the
                                // previous release while the new one becomes downloadable.
                                string validUntil = asm["validUntil"]?.Type == JTokenType.Date
                                    ? asm["validUntil"].Value<DateTime>().ToUniversalTime().ToString("o")
                                    : asm["validUntil"]?.Value<string>();
                                if (!string.IsNullOrWhiteSpace(sha256) && !string.IsNullOrWhiteSpace(validUntil)
                                    && DateTime.TryParse(validUntil, System.Globalization.CultureInfo.InvariantCulture,
                                        System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var expiry))
                                    hashExpiryUtc[sha256] = expiry;
                            }
                            if (hashes.Count > 0)
                                allowedHashesByGuid[guid] = hashes;
                        }
                    }
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning($"[CompCheck] Failed to parse approved mods JSON manifest: {ex.Message}");
                    return Empty;
                }

                return new AllowedModsSnapshot(allowedGuids, displayNamesByGuid, allowedHashesByGuid, versionsByGuid, hashExpiryUtc);
            }

            /// <summary>Parses the legacy pipe-delimited text format (fallback).</summary>
            public static AllowedModsSnapshot FromText(string rawText)
            {
                var allowedGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var displayNamesByGuid = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (string line in rawText.Split('\n'))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    string guid;
                    string displayName;

                    if (line.Contains("|"))
                    {
                        var parts = line.Split('|');
                        if (parts.Length < 2) continue;
                        displayName = parts[0].Trim();
                        guid = parts[1].Trim();
                    }
                    else
                    {
                        guid = line.Trim();
                        displayName = guid;
                    }

                    if (string.IsNullOrWhiteSpace(guid)) continue;

                    allowedGuids.Add(guid);
                    displayNamesByGuid[guid] = string.IsNullOrWhiteSpace(displayName) ? guid : displayName;
                }

                // No hash constraints when loading legacy text format
                return new AllowedModsSnapshot(allowedGuids, displayNamesByGuid, null, null, null);
            }

            /// <summary>Auto-detects JSON vs legacy text and parses accordingly.</summary>
            public static AllowedModsSnapshot Parse(string rawText)
            {
                if (string.IsNullOrWhiteSpace(rawText)) return Empty;
                string trimmed = rawText.TrimStart();
                return trimmed.StartsWith("{") ? FromJson(trimmed) : FromText(rawText);
            }
        }

        private Dictionary<ulong, PlayerComplianceStatus> _playerComplianceStatus = new Dictionary<ulong, PlayerComplianceStatus>();
        private HashSet<ulong> _playersNotifiedAbout = new HashSet<ulong>(); // Track players we've already notified
        private HashSet<ulong> _knownPeers = new HashSet<ulong>(); // All peers we've discovered (from P2P or Mirror)
        private Dictionary<ulong, float> _playerFirstSeenTime = new Dictionary<ulong, float>(); // When we first saw each player in lobby
        private const float COMPLIANCE_TIMEOUT = 15f; // Mark as non-compliant if no report received after 15 seconds
        // Mod lists can't change mid-session, so the periodic re-broadcast is only a safety net.
        // New peers get a report immediately (see SendMyModsToNewPeer), which keeps them well
        // inside COMPLIANCE_TIMEOUT without flooding every peer every few seconds.
        private const float MOD_REPORT_INTERVAL = 60f;
        private float _nextModReportTime;
        private readonly HashSet<ulong> _peersSentModReport = new HashSet<ulong>();
        // A round start discovers every player in the same frame; reuse the built report
        // instead of rescanning plugins once per peer.
        private const float MOD_REPORT_CACHE_SECONDS = 5f;
        private byte[] _cachedReportV1, _cachedReportV2;
        private float _cachedReportTime = -100f;
        // Each client clears its tracking when it loads a new hole, so a report sent while a
        // peer is still loading is thrown away on their side, and SendMyModsToNewPeer won't
        // send it again. Peers that haven't reported ask for it instead of waiting out the
        // 60s broadcast and timing out as non-compliant in the meantime.
        internal const string REPORT_REQUEST_MSG = "SBGL_REPORT_REQ";
        private const float REPORT_REQUEST_DELAY = 3f;    // give the peer's own report a moment to arrive first
        private const float REPORT_REQUEST_INTERVAL = 3f; // between requests to the same peer

        // Match IDs already delivered to a peer after that peer proved its P2P path works (its mod
        // report arrived). Every later report from the same peer used to trigger another copy.
        private readonly Dictionary<ulong, string> _matchIdSentAfterReport = new Dictionary<ulong, string>();

        /// <summary>Routine chatter, written only when Verbose Logging is on in the mod settings.</summary>
        private static void LogVerbose(string message)
        {
            if (SBGL.UnifiedMod.Core.UnifiedPlugin.VerboseLogging) UnityEngine.Debug.Log(message);
        }
        private const float REPORT_REPLY_COOLDOWN = 2f;   // between replies to the same peer
        private readonly Dictionary<ulong, float> _lastReportRequestTime = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, float> _lastReportReplyTime = new Dictionary<ulong, float>();
        private bool _hasLoggedDiscoveryInfo = false; // Only log discovery info once per scene
        private string _lastDiscoveryScene = ""; // Track the last scene where we discovered players
        private float _lastMelonLoaderAnnouncementTime = -100f; // Track when we last announced MelonLoader (init to far past)
        private float _lastLobbyNameCheck = -100f;
        // Lobby name captured in real-time by Harmony patch on BNetworkManager.set_LobbyName
        internal static string _currentLobbyName = "";
        private int _lastPlayerCosmeticsCount = 0; // Track count of PlayerCosmetics to detect when players join/leave
        private readonly List<string> _unverifiedLobbyNames = new List<string>(); // in the lobby, cannot be checked
        private readonly List<string> _consoleLobbyNames = new List<string>();    // console players: mods not possible
        private Rect _compliancePanelRect;
        private bool _compliancePanelRectInit = false;
        private GUIStyle _compWindowStyle;

#pragma warning disable CS0649, CS0169
        private GameObject _canvasObj, _profilePicContainer, _bgObj, _warnContainer, _debugWindowObj, _flagContainer;
        private TextMeshProUGUI _statsText, _illegalWarningText, _missingWarningText, _debugWindowText;
        private TextMeshProUGUI _nonCompliantPlayersText;
        private TextMeshProUGUI _updateNoticeText;
        private TextMeshProUGUI _cardNameText, _cardMMRText, _cardRankText, _cardSecondaryText, _cardSyncText;
        private Image _bgImage, _debugWindowBg, _rankColorStripImage;
        private RawImage _profileIcon, _flagIcon;
        private RectTransform _bgRect, _debugWindowRect, _warnRect;
#pragma warning restore CS0649, CS0169

        private static readonly HashSet<string> IgnoredPluginGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "BepInEx",
            "com.sbgl.unified"
        };

        private AllowedModsSnapshot _allowedModsSnapshot = AllowedModsSnapshot.Empty;

        /// <summary>
        /// Loading: no fetch has finished yet (the first seconds after startup).
        /// Loaded: we hold a valid manifest, possibly from an earlier fetch.
        /// Unavailable: a fetch finished and we still have no valid manifest. Checking fails
        /// closed in this state: nobody, ourselves included, is shown as compliant.
        /// </summary>
        private enum ManifestState { Loading, Loaded, Unavailable }
        private ManifestState _manifestState = ManifestState.Loading;
        private string _manifestFailureReason = "";
        private float _nextManifestRetryTime = 0f;
        private bool _manifestFetchInFlight = false;
        private const float MANIFEST_RETRY_INTERVAL = 30f;
        private const int MANIFEST_FETCH_TIMEOUT = 15;

        private bool IsManifestUnavailable => _manifestState == ManifestState.Unavailable;

        // Newest SBGL Unified Mod on Thunderstore and when it was published - the "when" behind
        // the update notices. Null until the first successful check.
        private System.Version _latestPublishedVersion;
        private DateTime? _latestPublishedUtc;
        private float _nextReleaseCheckTime = 0f;
        private readonly HashSet<string> _observedRuntimeAssemblyPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private Steamworks.Data.Lobby _currentLobby;
        private bool _inLobby = false;
        public List<ProSeriesEvent> _upcomingEvents = new List<ProSeriesEvent>();
        public List<MatchEntry> _recentMatches = new List<MatchEntry>();

        private bool _isSyncing = false;
        private float _timeUntilNextUpdate = 0f;
        private string _lastSyncTime = "Never";

        public string _activeUsername = "Searching...", _playerRank = "N/A", _totalPlayers = "0", _playerMMR = "0", _matches = "0", _playerPeak = "0", _winRate = "0%", _lastChange = "0", _top3s = "0", _avgScore = "0.0", _syncStatus = "Idle";
        private string _clanTag = ""; // faction clan_tag, shown before the name on the stats card
        private string _spectatedPlayerName = ""; // non-empty when showing a spectated player's card

        public string ResolvedName = "Not Found";
        public string ResolvedID = "None";

        private static string NormalizePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;
            try
            {
                return Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return path;
            }
        }

        private static string TryGetAssemblyLocation(Assembly assembly)
        {
            if (assembly == null) return string.Empty;
            try
            {
                return NormalizePath(assembly.Location);
            }
            catch
            {
                return string.Empty;
            }
        }

        private bool IsTrackedRuntimeAssemblyPath(string assemblyPath)
        {
            if (string.IsNullOrWhiteSpace(assemblyPath)) return false;

            string normalizedPath = NormalizePath(assemblyPath);
            string pluginsRoot = NormalizePath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "BepInEx", "plugins"));

            if (normalizedPath.StartsWith(pluginsRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return normalizedPath.IndexOf(Path.DirectorySeparatorChar + "Cheats" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void TrackRuntimeAssembly(Assembly assembly)
        {
            string assemblyPath = TryGetAssemblyLocation(assembly);
            if (!IsTrackedRuntimeAssemblyPath(assemblyPath)) return;
            _observedRuntimeAssemblyPaths.Add(assemblyPath);
        }

        private void CaptureLoadedRuntimeAssemblies()
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                TrackRuntimeAssembly(assembly);
            }
        }

        private void OnRuntimeAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            TrackRuntimeAssembly(args.LoadedAssembly);
        }

        private sealed class KnownVisibleRuntimeAssemblies
        {
            public HashSet<string> ExactAssemblyPaths { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> AllowedCompanionAssemblyNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private static string TryGetAssemblySimpleName(string assemblyPath)
        {
            if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath)) return string.Empty;

            try
            {
                return AssemblyName.GetAssemblyName(assemblyPath).Name ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string ComputeSha256Hex(string filePath)
        {
            try
            {
                using (var sha256 = SHA256.Create())
                using (var stream = File.OpenRead(filePath))
                {
                    byte[] hash = sha256.ComputeHash(stream);
                    return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        // Assembly hashes never change while the process is alive, and the compliance
        // report is rebuilt every ~10s, so hash once per path and reuse.
        private readonly Dictionary<string, string> _sha256Cache = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        private string GetCachedSha256(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath)) return string.Empty;
            if (_sha256Cache.TryGetValue(filePath, out string cached)) return cached;

            string hash = File.Exists(filePath) ? ComputeSha256Hex(filePath) : string.Empty;
            _sha256Cache[filePath] = hash;
            return hash;
        }

        /// <summary>Resolves the on-disk assembly backing a loaded plugin, or empty if it can't be determined.</summary>
        private static string TryGetPluginAssemblyPath(BepInEx.PluginInfo plugin)
        {
            if (plugin == null) return string.Empty;
            try
            {
                var instanceProperty = plugin.GetType().GetProperty("Instance", BindingFlags.Public | BindingFlags.Instance);
                var instance = instanceProperty?.GetValue(plugin);
                return TryGetAssemblyLocation(instance?.GetType().Assembly);
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>SHA-256 of the DLL backing a loaded plugin, or empty if unreadable.</summary>
        private string GetPluginSha256(BepInEx.PluginInfo plugin)
        {
            return GetCachedSha256(TryGetPluginAssemblyPath(plugin));
        }

        /// <summary>SHA-256 of this mod's own assembly, as reported to peers.</summary>
        private string GetOwnUnifiedModSha256()
        {
            foreach (var plugin in Chainloader.PluginInfos.Values)
            {
                if (string.Equals(plugin.Metadata.GUID, "com.sbgl.unified", StringComparison.OrdinalIgnoreCase))
                    return GetPluginSha256(plugin);
            }
            return string.Empty;
        }

        private KnownVisibleRuntimeAssemblies BuildKnownVisibleRuntimeAssemblies()
        {
            var knownAssemblies = new KnownVisibleRuntimeAssemblies();

            foreach (var plugin in Chainloader.PluginInfos.Values)
            {
                try
                {
                    var instanceProperty = plugin.GetType().GetProperty("Instance", BindingFlags.Public | BindingFlags.Instance);
                    var instance = instanceProperty?.GetValue(plugin);
                    var pluginAssembly = instance?.GetType().Assembly;
                    var assemblyPath = TryGetAssemblyLocation(pluginAssembly);
                    if (string.IsNullOrWhiteSpace(assemblyPath)) continue;

                    knownAssemblies.ExactAssemblyPaths.Add(assemblyPath);
                    foreach (var referencedAssembly in pluginAssembly.GetReferencedAssemblies())
                    {
                        if (!string.IsNullOrWhiteSpace(referencedAssembly.Name))
                        {
                            knownAssemblies.AllowedCompanionAssemblyNames.Add(referencedAssembly.Name);
                        }
                    }
                }
                catch
                {
                }
            }

            return knownAssemblies;
        }

        private static bool ShouldIgnorePluginGuid(string guid)
        {
            return !string.IsNullOrWhiteSpace(guid) && IgnoredPluginGuids.Contains(guid);
        }

        private bool IsAllowedPluginGuid(string guid)
        {
            return _allowedModsSnapshot.ContainsGuid(guid);
        }

        /// <summary>Outcome of checking one plugin (GUID + assembly hash) against the manifest.</summary>
        internal enum PluginVerdict
        {
            Approved,            // GUID allow-listed and, where pinned, the hash matches
            UnknownGuid,         // not in the manifest at all
            HashMismatch,        // allow-listed GUID, but the assembly is not a pinned build
            Unpinned,            // allow-listed GUID with no hash constraint - passes, but unverified
            Unverifiable,        // pinned GUID whose assembly hash could not be read/was not supplied
            ManifestUnavailable  // we have no manifest, so no judgement is possible either way
        }

        /// <summary>
        /// The single source of truth for "is this plugin legitimate".
        /// Deliberately takes a hash rather than reading disk, so the *identical* check runs
        /// against locally-scanned plugins and against plugins reported by a remote peer.
        /// Previously the local scan and the P2P check applied different rules, which let a
        /// mod ship under a borrowed allow-listed GUID and pass remotely while failing locally.
        /// </summary>
        private PluginVerdict EvaluatePlugin(string guid, string sha256)
        {
            // The loader itself is not a manifest entry.
            if (!string.IsNullOrWhiteSpace(guid) && guid.Equals("BepInEx", StringComparison.OrdinalIgnoreCase))
                return PluginVerdict.Approved;

            // No manifest means no basis for a verdict. Without this guard the empty
            // snapshot makes every plugin look unknown, so a client whose manifest fetch
            // failed - at startup, or on a network blip - would accuse every peer in the
            // lobby of running illegal mods. Report "cannot judge" instead of "guilty".
            if (_allowedModsSnapshot.Count == 0)
                return PluginVerdict.ManifestUnavailable;

            if (!_allowedModsSnapshot.ContainsGuid(guid))
                return PluginVerdict.UnknownGuid;

            var allowedHashes = _allowedModsSnapshot.GetAllowedHashes(guid);
            if (allowedHashes == null || allowedHashes.Count == 0)
                return PluginVerdict.Unpinned;

            if (string.IsNullOrWhiteSpace(sha256))
                return PluginVerdict.Unverifiable;

            if (!allowedHashes.Contains(sha256)) return PluginVerdict.HashMismatch;

            // A previous release kept valid for a grace period stops passing once it expires.
            var expiry = _allowedModsSnapshot.GetHashExpiryUtc(sha256);
            return expiry != null && DateTime.UtcNow > expiry.Value ? PluginVerdict.HashMismatch : PluginVerdict.Approved;
        }

        private static bool IsFailingVerdict(PluginVerdict verdict)
        {
            return verdict == PluginVerdict.UnknownGuid
                || verdict == PluginVerdict.HashMismatch
                || verdict == PluginVerdict.Unverifiable;
        }

        private LocalPluginScanResult BuildLocalPluginScanResult()
        {
            var result = new LocalPluginScanResult();
            var installedGuids = new HashSet<string>(
                Chainloader.PluginInfos.Values.Select(plugin => plugin.Metadata.GUID).Where(guid => !string.IsNullOrWhiteSpace(guid)),
                StringComparer.OrdinalIgnoreCase);
            var knownVisibleAssemblies = BuildKnownVisibleRuntimeAssemblies();

            result.MissingModNames.AddRange(_allowedModsSnapshot.GetMissingModNames(installedGuids));

            foreach (var plugin in Chainloader.PluginInfos.Values)
            {
                string guid = plugin.Metadata.GUID;

                // BepInEx itself is not a manifest entry. Note that com.sbgl.unified is
                // deliberately NOT skipped here any more: the manifest pins a hash for this
                // mod, and that pin was previously never enforced because the GUID was
                // short-circuited before the hash check ran.
                if (!string.IsNullOrWhiteSpace(guid) && guid.Equals("BepInEx", StringComparison.OrdinalIgnoreCase))
                    continue;

                var verdict = EvaluatePlugin(guid, GetPluginSha256(plugin));

                if (verdict == PluginVerdict.HashMismatch && string.Equals(guid, UNIFIED_MOD_GUID, StringComparison.OrdinalIgnoreCase))
                {
                    var versionState = GetUnifiedVersionState(OwnUnifiedVersion, trustNewerVersion: true);
                    if (versionState == UnifiedVersionState.Outdated || versionState == UnifiedVersionState.AwaitingApproval)
                    {
                        result.OwnUnifiedVersionState = versionState;
                        continue;
                    }
                }

                // Don't break early - a full list of what failed is more useful than the
                // first failure, and the report now carries per-plugin verdicts to peers.
                if (verdict == PluginVerdict.HashMismatch || verdict == PluginVerdict.Unverifiable)
                {
                    result.TamperedModNames.Add(plugin.Metadata.Name);
                    result.HasIllegalMods = true;
                }
                else if (verdict == PluginVerdict.UnknownGuid)
                {
                    result.UnapprovedModNames.Add(plugin.Metadata.Name);
                    result.HasIllegalMods = true;
                }
            }

            foreach (var assemblyPath in _observedRuntimeAssemblyPaths.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                if (knownVisibleAssemblies.ExactAssemblyPaths.Contains(assemblyPath)) continue;

                string assemblySimpleName = TryGetAssemblySimpleName(assemblyPath);
                bool isAllowedCompanion = !assemblyPath.Contains(Path.DirectorySeparatorChar + "Cheats" + Path.DirectorySeparatorChar)
                    && !string.IsNullOrWhiteSpace(assemblySimpleName)
                    && knownVisibleAssemblies.AllowedCompanionAssemblyNames.Contains(assemblySimpleName);

                if (isAllowedCompanion) continue;

                result.SuspiciousRuntimeAssemblies.Add(assemblyPath.Replace(NormalizePath(AppDomain.CurrentDomain.BaseDirectory) + Path.DirectorySeparatorChar, string.Empty));
                result.HasIllegalMods = true;
            }

            LogScanResultIfChanged(result);
            return result;
        }

        /// <summary>Row wording for a Unified Mod that is the wrong release, or null when it isn't.</summary>
        private string DescribeUnifiedVersionProblem(UnifiedVersionState state, System.Version version)
        {
            var approved = _allowedModsSnapshot.GetApprovedVersion(UNIFIED_MOD_GUID);
            switch (state)
            {
                case UnifiedVersionState.Outdated:
                    return $"SBGL Unified Mod outdated ({version}) - update to {approved}";
                case UnifiedVersionState.AwaitingApproval:
                    return $"SBGL Unified Mod {version} awaiting league approval";
                default:
                    return null;
            }
        }

        /// <summary>
        /// Re-applies our own scan to our own row in the compliance panel.
        /// The self entry used to be built once at first discovery and never updated, so
        /// our row kept showing a stale verdict - reading all-green while the local
        /// "ILLEGAL MODS DETECTED" banner said otherwise. We hold ourselves to exactly the
        /// check we apply to peers.
        /// </summary>
        private void RefreshSelfComplianceEntry(LocalPluginScanResult scan)
        {
            if (!SteamClient.IsValid) return;
            if (!_playerComplianceStatus.TryGetValue(SteamClient.SteamId, out var self) || self == null) return;

            self.SelfReportedIllegal = scan.HasIllegalMods;

            self.FailedPlugins.Clear();
            foreach (var tampered in scan.TamperedModNames)
                self.FailedPlugins.Add($"{tampered} (HashMismatch)");

            // Same verdict wording peers use, so our own row names an unapproved mod
            // instead of leaving the player with a warning and nothing to act on.
            foreach (var unapproved in scan.UnapprovedModNames)
                self.FailedPlugins.Add($"{unapproved} ({PluginVerdict.UnknownGuid})");

            self.UnifiedVersionState = scan.OwnUnifiedVersionState;
            self.UpdateDeadlineUtc = _allowedModsSnapshot.GetHashExpiryUtc(GetOwnUnifiedModSha256());
            string versionNote = DescribeUnifiedVersionProblem(scan.OwnUnifiedVersionState, OwnUnifiedVersion);
            if (versionNote != null)
                self.FailedPlugins.Add(versionNote);

            // Same rule the receiver applies to a peer's MOD record.
            self.IsCompliant = !IsFailingVerdict(EvaluatePlugin("com.sbgl.unified", GetOwnUnifiedModSha256()));
            self.HasMelonLoader = HasMelonLoaderLoaded();

            // Without the approved list we can't vouch for our own install either.
            self.CannotVerify = IsManifestUnavailable;
            if (self.CannotVerify)
            {
                self.IsCompliant = false;
                self.FailedPlugins.Add("Can't verify - approved mods list unavailable");
            }
        }

        private string _lastLoggedScanSignature = null;

        /// <summary>
        /// The local scan previously only drove an on-screen banner, which made it impossible
        /// to tell from a log whether a verdict was correct. This logs the verdict, but only
        /// when it changes, since the scan runs on the broadcast cadence.
        /// </summary>
        private void LogScanResultIfChanged(LocalPluginScanResult result)
        {
            string signature = $"{result.HasIllegalMods}|{string.Join(",", result.TamperedModNames.ToArray())}|{string.Join(",", result.UnapprovedModNames.ToArray())}|{string.Join(",", result.SuspiciousRuntimeAssemblies.ToArray())}|{result.MissingModNames.Count}";
            if (signature == _lastLoggedScanSignature) return;
            _lastLoggedScanSignature = signature;

            if (_allowedModsSnapshot.Count == 0)
            {
                if (IsManifestUnavailable)
                    UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] Local scan: approved-mods list unavailable ({_manifestFailureReason}) - this install can't be verified and is treated as non-compliant.");
                else
                    UnityEngine.Debug.Log("[SBGL-CompPluginCheck] Local scan: approved-mods list still loading.");
                return;
            }

            if (!result.HasIllegalMods)
            {
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Local scan: CLEAN ({_allowedModsSnapshot.Count} approved entries, {result.MissingModNames.Count} not installed).");
                return;
            }

            UnityEngine.Debug.LogWarning("[SBGL-CompPluginCheck] Local scan: ILLEGAL MODS DETECTED");
            if (result.TamperedModNames.Count > 0)
                UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck]   hash mismatch / unverifiable: {string.Join(", ", result.TamperedModNames.ToArray())}");
            if (result.UnapprovedModNames.Count > 0)
                UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck]   not on approved list: {string.Join(", ", result.UnapprovedModNames.ToArray())}");
            if (result.SuspiciousRuntimeAssemblies.Count > 0)
                UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck]   suspicious assemblies: {string.Join(", ", result.SuspiciousRuntimeAssemblies.ToArray())}");
        }

        // Config value accessors using ConfigEntry references
        private float ConfigX { get => _configX?.Value ?? PlayerPrefs.GetFloat("CompCheck_X", 0f); }
        private float ConfigY { get => _configY?.Value ?? PlayerPrefs.GetFloat("CompCheck_Y", 12f); }
        private float ConfigWidth { get => _configWidth?.Value ?? PlayerPrefs.GetFloat("CompCheck_Width", 200f); }
        private float ConfigAlpha { get => _configAlpha?.Value ?? PlayerPrefs.GetFloat("CompCheck_Alpha", 0.85f); }
        private float ConfigCompliancePanelX { get => _configCompliancePanelX?.Value ?? PlayerPrefs.GetFloat("CompCheck_ComplianceX", Screen.width - 420f); set { if (_configCompliancePanelX != null) _configCompliancePanelX.Value = value; } }
        private float ConfigCompliancePanelY { get => _configCompliancePanelY?.Value ?? PlayerPrefs.GetFloat("CompCheck_ComplianceY", Screen.height - 350f); set { if (_configCompliancePanelY != null) _configCompliancePanelY.Value = value; } }
        private bool ConfigHideUIWindow { get => _configHideUIWindow?.Value ?? (PlayerPrefs.GetInt("CompCheck_HideUIWindow", 0) == 1); set { if (_configHideUIWindow != null) _configHideUIWindow.Value = value; } }
        private bool ConfigShowModList { get => _configShowModList?.Value ?? (PlayerPrefs.GetInt("CompCheck_ShowModList", 0) == 1); set { if (_configShowModList != null) _configShowModList.Value = value; } }
        private bool ConfigShowDebugWindow { get => _configShowDebugWindow?.Value ?? (PlayerPrefs.GetInt("CompCheck_ShowDebugWindow", 0) == 1); set { if (_configShowDebugWindow != null) _configShowDebugWindow.Value = value; } }
        internal string ConfigPlayerId { get => _configPlayerId?.Value ?? PlayerPrefs.GetString("CompCheck_PlayerId", "PASTE_ID_HERE"); set { if (_configPlayerId != null) _configPlayerId.Value = value; } }
        private bool ConfigMelonLoaderChatEnabled { get => _configMelonLoaderChatEnabled?.Value ?? false; }

        // Set config entries from parent plugin
        public void SetConfig(ConfigEntry<float> x, ConfigEntry<float> y, ConfigEntry<float> width, ConfigEntry<float> alpha,
            ConfigEntry<bool> hideUIWindow, ConfigEntry<bool> showModList, ConfigEntry<bool> showDebugWindow,
            ConfigEntry<float> updateInterval, ConfigEntry<string> playerId,
            ConfigEntry<float> compliancePanelX = null, ConfigEntry<float> compliancePanelY = null,
            ConfigEntry<bool> melonLoaderChatEnabled = null)
        {
            _configX = x;
            _configY = y;
            _configWidth = width;
            _configAlpha = alpha;
            _configHideUIWindow = hideUIWindow;
            _configShowModList = showModList;
            _configShowDebugWindow = showDebugWindow;
            _configUpdateInterval = updateInterval;
            _configPlayerId = playerId;
            _configCompliancePanelX = compliancePanelX;
            _configCompliancePanelY = compliancePanelY;
            _configMelonLoaderChatEnabled = melonLoaderChatEnabled;
        }

        void OnEnable()
        {
            try { Steamworks.SteamMatchmaking.OnLobbyEntered += OnLobbyEntered; } catch { }
            try { Steamworks.SteamMatchmaking.OnLobbyMemberJoined += OnLobbyMemberJoined; } catch { }
            try { Steamworks.SteamMatchmaking.OnLobbyMemberLeave += OnLobbyMemberLeave; } catch { }
            try { Steamworks.SteamNetworking.OnP2PSessionRequest += OnP2PSessionRequest; } catch { }
        }

        void OnDisable()
        {
            try { Steamworks.SteamMatchmaking.OnLobbyEntered -= OnLobbyEntered; } catch { }
            try { Steamworks.SteamMatchmaking.OnLobbyMemberJoined -= OnLobbyMemberJoined; } catch { }
            try { Steamworks.SteamMatchmaking.OnLobbyMemberLeave -= OnLobbyMemberLeave; } catch { }
            try { Steamworks.SteamNetworking.OnP2PSessionRequest -= OnP2PSessionRequest; } catch { }
        }

        private void OnP2PSessionRequest(Steamworks.SteamId remoteId)
        {
            // Auto-accept from anyone in our current lobby
            if (_inLobby && _currentLobby.Members.Any(m => m.Id == remoteId))
            {
                Steamworks.SteamNetworking.AcceptP2PSessionWithUser(remoteId);
                if (!_playerDisplayNames.ContainsKey(remoteId.Value))
                {
                    // Record display name from lobby member list
                    foreach (var member in _currentLobby.Members)
                    {
                        if (member.Id == remoteId)
                        {
                            _playerDisplayNames[remoteId.Value] = member.Name;
                            break;
                        }
                    }
                }
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Accepted P2P session request from {remoteId.Value}");
            }
        }

        private void OnLobbyEntered(Steamworks.Data.Lobby lobby)
        {
            _currentLobby = lobby;
            _inLobby = true;
            float now = Time.time;
            // Capture lobby name from Steam metadata — available to all players (host and non-host)
            string steamLobbyName = TryReadLobbyName(lobby);
            if (!string.IsNullOrWhiteSpace(steamLobbyName))
                _currentLobbyName = steamLobbyName;
            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ OnLobbyEntered: {lobby.Id.Value}, member count: {lobby.MemberCount}, lobby name: '{steamLobbyName}'");
            foreach (var member in lobby.Members)
            {
                if (member.Id.Value == (ulong)Steamworks.SteamClient.SteamId) continue;
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Lobby member: {member.Name} ({member.Id.Value})");
                _playerDisplayNames[member.Id.Value] = member.Name;
                AddPlayerToTracking(member.Id.Value, now);
            }

            // If the name wasn't available immediately (common for non-hosts), retry with backoff.
            // Steam metadata propagates asynchronously — retrying a few times covers this gap.
            if (string.IsNullOrWhiteSpace(steamLobbyName))
                StartCoroutine(RetryResolveLobbyName(lobby));
        }

        private static string TryReadLobbyName(Steamworks.Data.Lobby lobby)
        {
            // The game may store the name under any of these keys depending on version.
            string[] keys = { "name", "Name", "lobby_name", "LobbyName", "server_name" };
            foreach (var key in keys)
            {
                try
                {
                    string v = lobby.GetData(key);
                    if (!string.IsNullOrWhiteSpace(v)) return v;
                }
                catch { }
            }

            // The 1.2.2-691 playtest stopped publishing the name to Steam lobby data, which left
            // this blank for every player. Ask the game for it directly instead.
            return LobbyNameCompat.Get();
        }

        private System.Collections.IEnumerator RetryResolveLobbyName(Steamworks.Data.Lobby lobby)
        {
            float[] delays = { 0.5f, 1.5f, 3.0f, 6.0f };
            foreach (float delay in delays)
            {
                yield return new WaitForSeconds(delay);
                string name = TryReadLobbyName(lobby);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    _currentLobbyName = name;
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Lobby name resolved (retry +{delay}s): '{name}'");
                    yield break;
                }
            }
            UnityEngine.Debug.LogWarning("[SBGL-CompPluginCheck] Lobby name still blank after all retries (non-host path).");
        }

        private void OnLobbyMemberJoined(Steamworks.Data.Lobby lobby, Steamworks.Friend friend)
        {
            if (friend.Id.Value == (ulong)Steamworks.SteamClient.SteamId) return;
            float now = Time.time;
            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Lobby member joined: {friend.Name} ({friend.Id.Value})");
            _playerDisplayNames[friend.Id.Value] = friend.Name;
            AddPlayerToTracking(friend.Id.Value, now);
        }

        private void OnLobbyMemberLeave(Steamworks.Data.Lobby lobby, Steamworks.Friend friend)
        {
            ulong id = friend.Id.Value;
            if (id == (ulong)Steamworks.SteamClient.SteamId)
            {
                // We left — clear all lobby state
                _inLobby = false;
                _playerComplianceStatus.Clear();
                _playerFirstSeenTime.Clear();
                _knownPeers.Clear();
                _peersSentModReport.Clear();
                _matchIdSentAfterReport.Clear();
                _lastReportRequestTime.Clear();
                _playersNotifiedAbout.Clear();
                _playerDisplayNames.Clear();
                _remotePlayerMods.Clear();
                _hasLoggedDiscoveryInfo = false;
                PlayerPrefs.SetString("LobbyName", ""); // prevent stale name from triggering chat spam
                UnityEngine.Debug.Log("[SBGL-CompPluginCheck] Left lobby — cleared all player tracking");
            }
            else
            {
                // Another player left — remove them
                _playerComplianceStatus.Remove(id);
                _playerFirstSeenTime.Remove(id);
                _knownPeers.Remove(id);
                _peersSentModReport.Remove(id);
                _matchIdSentAfterReport.Remove(id);
                _lastReportRequestTime.Remove(id);
                _lastReportReplyTime.Remove(id);
                _playersNotifiedAbout.Remove(id);
                _playerDisplayNames.Remove(id);
                _remotePlayerMods.Remove(id);
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Player left lobby: {friend.Name} ({id}) — removed from tracking");
            }

            // Refresh so a departed player stops being named on the non-compliance banner.
            UpdateUIReport();
        }

        /// <summary>
        /// Newer game builds raise LobbyNameSet on every client when the name changes. The
        /// server-side write patch never runs on a client, so this is how non-hosts learn it.
        /// </summary>
        private void OnGameLobbyNameSet()
        {
            string name = LobbyNameCompat.Get();
            if (!string.IsNullOrWhiteSpace(name) && name != _currentLobbyName)
            {
                _currentLobbyName = name;
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Lobby name from game: '{name}'");
            }
        }

        void Awake()
        {
            Instance = this;

            LobbyNameCompat.TrySubscribe(OnGameLobbyNameSet);

            // Initialize configuration values from PlayerPrefs with defaults
            if (!PlayerPrefs.HasKey("CompCheck_X")) PlayerPrefs.SetFloat("CompCheck_X", 0f);
            if (!PlayerPrefs.HasKey("CompCheck_Y")) PlayerPrefs.SetFloat("CompCheck_Y", 12f);
            if (!PlayerPrefs.HasKey("CompCheck_Width")) PlayerPrefs.SetFloat("CompCheck_Width", 200f);
            if (!PlayerPrefs.HasKey("CompCheck_Alpha")) PlayerPrefs.SetFloat("CompCheck_Alpha", 0.85f);
            if (!PlayerPrefs.HasKey("CompCheck_UpdateInterval")) PlayerPrefs.SetFloat("CompCheck_UpdateInterval", 5f);
            if (!PlayerPrefs.HasKey("CompCheck_HideUIWindow")) PlayerPrefs.SetInt("CompCheck_HideUIWindow", 0);
            if (!PlayerPrefs.HasKey("CompCheck_ShowModList")) PlayerPrefs.SetInt("CompCheck_ShowModList", 0);
            if (!PlayerPrefs.HasKey("CompCheck_ShowDebugWindow")) PlayerPrefs.SetInt("CompCheck_ShowDebugWindow", 0);
            if (!PlayerPrefs.HasKey("CompCheck_PlayerId")) PlayerPrefs.SetString("CompCheck_PlayerId", "PASTE_ID_HERE");
            
            // Startup check for MelonLoader (runs once at initialization)
            if (HasMelonLoaderLoaded())
            {
                UnityEngine.Debug.LogError("[SBGL-CompPluginCheck] ⚠️⚠️⚠️ STARTUP DETECTION: MELONLOADER IS LOADED ⚠️⚠️⚠️");
                // Will be announced every 10 seconds in Update() loop
            }
            
            // Subscribe to API configuration changes
            UnifiedPlugin.ApiConfigChanged += OnApiConfigChanged;
            AppDomain.CurrentDomain.AssemblyLoad += OnRuntimeAssemblyLoaded;
            CaptureLoadedRuntimeAssemblies();
            
            StartCoroutine(GetNetworkTime());
        }

        void OnDestroy()
        {
            if (Instance == this) Instance = null;
            UnifiedPlugin.ApiConfigChanged -= OnApiConfigChanged;
            AppDomain.CurrentDomain.AssemblyLoad -= OnRuntimeAssemblyLoaded;
            LobbyNameCompat.TryUnsubscribe(OnGameLobbyNameSet);
        }

        private void OnApiConfigChanged()
        {
            // Restart update loop to pick up new API configuration
            StopCoroutine(AutoUpdateLoop());
            StartCoroutine(AutoUpdateLoop());
        }

        void Start()
        {
            if (!string.IsNullOrEmpty(ConfigPlayerId) && ConfigPlayerId != "PASTE_ID_HERE")
            {
                ResolvedID = ConfigPlayerId;
            }
            CreateUI();
            StartCoroutine(AutoUpdateLoop());
        }

        void Update()
        {
            var kb = UnityEngine.InputSystem.Keyboard.current; if (kb == null) return;
            if (kb[UnityEngine.InputSystem.Key.F9].wasPressedThisFrame) { ConfigHideUIWindow = !ConfigHideUIWindow; }
            if (kb[UnityEngine.InputSystem.Key.F10].wasPressedThisFrame) { TriggerManualSync(); }
            if (kb[UnityEngine.InputSystem.Key.F11].wasPressedThisFrame) { ConfigShowDebugWindow = !ConfigShowDebugWindow; UpdateUIReport(); }

            // Spectated player detection — poll every 0.5 s (30 frames at 60 fps)
            if (Time.frameCount % 30 == 0)
            {
                string nowSpectating = GetSpectatedPlayerName();
                if (nowSpectating != _spectatedPlayerName)
                {
                    _spectatedPlayerName = nowSpectating;
                    if (string.IsNullOrEmpty(nowSpectating))
                    {
                        // Stopped spectating — resync local player
                        TriggerManualSync();
                    }
                    else
                    {
                        // Switched to a new spectated player — clear stale avatar/flag then fetch
                        if (_profileIcon != null) _profileIcon.color = new Color(1, 1, 1, 0);
                        if (_flagIcon != null)    _flagIcon.color    = new Color(1, 1, 1, 0);
                        StartCoroutine(FetchPlayerDataByName(nowSpectating));
                    }
                }
            }

            if (_bgRect != null)
            {
                // Card uses bottom-center anchor; X is offset from screen center (0 = perfectly centered)
                float halfW    = _bgRect.sizeDelta.x / 2f;
                float clampedX = Mathf.Clamp(ConfigX, -(Screen.width / 2f - halfW), Screen.width / 2f - halfW);
                float clampedY = Mathf.Clamp(ConfigY, 0, Screen.height - _bgRect.sizeDelta.y);
                var newPos = new Vector2(clampedX, clampedY);
                if (_bgRect.anchoredPosition != newPos)
                    _bgRect.anchoredPosition = newPos;
                float targetAlpha = ConfigAlpha;
                if (_bgImage.color.a != targetAlpha)
                    _bgImage.color = new Color(0.04f, 0.06f, 0.08f, targetAlpha);
                if (clampedX != ConfigX && _configX != null) _configX.Value = clampedX;
                if (clampedY != ConfigY && _configY != null) _configY.Value = clampedY;

                // Keep the warning stack clear of the stats card. The card is user-movable,
                // so anchoring the warnings at a fixed height made them land on top of it -
                // park them just above whatever height the card currently occupies.
                if (_warnRect != null)
                {
                    float cardTop = clampedY + _bgRect.sizeDelta.y + 12f;
                    if (!Mathf.Approximately(_warnRect.anchoredPosition.y, cardTop))
                        _warnRect.anchoredPosition = new Vector2(0f, cardTop);
                }
            }

            bool wantHide = !ConfigHideUIWindow;
            if (_bgObj != null && _bgObj.activeSelf != wantHide)
                _bgObj.SetActive(wantHide);

            bool wantDebug = ConfigShowDebugWindow;
            if (_debugWindowObj != null && _debugWindowObj.activeSelf != wantDebug)
                _debugWindowObj.SetActive(wantDebug);

            // --- NETWORKING LOGIC IN UPDATE ---
            // FindObjectsByType is expensive — throttle to every 60 frames instead of every frame
            if (Time.frameCount % 60 == 0)
            {
                int currentPlayerCount = 0;
                try
                {
                    currentPlayerCount = UnityEngine.Object.FindObjectsByType<PlayerCosmetics>(UnityEngine.FindObjectsSortMode.None).Length;
                }
                catch { }

                if (currentPlayerCount != _lastPlayerCosmeticsCount)
                {
                    LogVerbose($"[SBGL-CompPluginCheck] PlayerCosmetics count changed: {_lastPlayerCosmeticsCount} → {currentPlayerCount}, triggering immediate discovery");
                    _lastPlayerCosmeticsCount = currentPlayerCount;
                    _hasLoggedDiscoveryInfo = false;
                    DiscoverLobbyPlayers();
                }
            }
            
            // Periodically discover all lobby players (fallback in case count doesn't change)
            if (Time.frameCount % 300 == 0) // Every 5 seconds
            {
                DiscoverLobbyPlayers();
            }
            
            // Announce MelonLoader presence every 10 seconds if detected, but only in SBGL- lobbies
            if (HasMelonLoaderLoaded() && _inLobby)
            {
                float timeSinceLastAnnouncement = Time.time - _lastMelonLoaderAnnouncementTime;
                if (timeSinceLastAnnouncement >= 10f)
                {
                    AnnounceOwnMelonLoaderToChat();
                    _lastMelonLoaderAnnouncementTime = Time.time;
                }
            }
            
            // Periodically re-read the Steam lobby name (handles renames and late metadata propagation)
            if (_inLobby && Time.time - _lastLobbyNameCheck > 45f)
            {
                _lastLobbyNameCheck = Time.time;
                string freshName = TryReadLobbyName(_currentLobby);
                if (!string.IsNullOrWhiteSpace(freshName) && freshName != _currentLobbyName)
                {
                    _currentLobbyName = freshName;
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Lobby name refreshed: '{freshName}'");
                }
            }

            // Accept P2P sessions occasionally — no need to call Steam API every frame
            if (Time.frameCount % 120 == 0)
                AcceptIncomingP2PSessions();

            ListenForModReports();
            RequestMissingModReports();
            if (Time.unscaledTime >= _nextModReportTime)
            {
                _nextModReportTime = Time.unscaledTime + MOD_REPORT_INTERVAL;
                BroadcastMyMods();
            }
        }

        void OnGUI()
        {
            if (!ConfigShowDebugWindow) return;
            if (!SceneManager.GetActiveScene().name.ToLower().Contains("driving range")) return;
            
            // Draw player compliance debug panel
            DrawPlayerComplianceDebugUI();
        }

        private void DrawPlayerComplianceDebugUI()
        {
            if (_compWindowStyle == null)
            {
                _compWindowStyle = new GUIStyle(GUI.skin.box)
                {
                    padding = new RectOffset(12, 12, 12, 12)
                };
            }

            if (!_compliancePanelRectInit)
            {
                float startX = ConfigCompliancePanelX > 0 ? ConfigCompliancePanelX : Screen.width - 480f;
                float startY = ConfigCompliancePanelY > 0 ? ConfigCompliancePanelY : Screen.height - 350f;
                _compliancePanelRect = new Rect(startX, startY, 10, 10);
                _compliancePanelRectInit = true;
            }

            GUI.backgroundColor = new Color(0.07f, 0.07f, 0.07f, 0.95f);
            _compliancePanelRect = GUILayout.Window(42424, _compliancePanelRect, DrawComplianceWindowContent, "",
                _compWindowStyle, GUILayout.MinWidth(300f), GUILayout.MaxWidth(500f), GUILayout.MaxHeight(Screen.height - 40f));
            GUI.backgroundColor = Color.white;
        }

        private void DrawComplianceWindowContent(int windowId)
        {
            var titleStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = 15, fontStyle = FontStyle.Bold,
                normal = { textColor = Color.white }
            };
            var summaryStyle = new GUIStyle(GUI.skin.label) { richText = true, fontSize = 12, normal = { textColor = Color.white } };
            var nameStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true, fontSize = 13, fontStyle = FontStyle.Bold,
                normal = { textColor = Color.white }
            };
            var modStyle = new GUIStyle(GUI.skin.label)
            {
                richText = true, fontSize = 11,
                normal = { textColor = Color.white }
            };

            GUILayout.Label("PLAYER COMPLIANCE", titleStyle);
            GUILayout.Space(4);

            int total     = _playerComplianceStatus.Count;
            int compliant = _playerComplianceStatus.Values.Count(s => s.HasReportedMods && s.IsCompliant && !s.HasMelonLoader && s.FailedPlugins.Count == 0 && !s.IsLegacyReport);
            int flagged   = _playerComplianceStatus.Values.Count(IsNonCompliant);
            int unverified= _playerComplianceStatus.Values.Count(s => s.HasReportedMods && s.IsLegacyReport && s.IsCompliant && !s.HasMelonLoader);
            int pending   = _playerComplianceStatus.Values.Count(s => !s.HasReportedMods && !s.TimedOut);
            GUILayout.Label(
                $"<color=white>Players: <b>{total + _consoleLobbyNames.Count + _unverifiedLobbyNames.Count}</b></color>    <color=lime>✓ {compliant}</color>    <color=red>✗ {flagged}</color>    <color=#88CCFF>C {_consoleLobbyNames.Count}</color>    <color=orange>! {_unverifiedLobbyNames.Count}</color>    <color=#AAAAFF>◐ {unverified}</color>    <color=yellow>? {pending}</color>",
                summaryStyle
            );

            GUILayout.Space(6);

            if (_playerComplianceStatus.Count == 0)
            {
                GUILayout.Label("Waiting for players...",
                    new GUIStyle(GUI.skin.label) { fontSize = 12, normal = { textColor = new Color(0.6f, 0.6f, 0.6f) } });
            }
            else
            {
                var allowedNames = new HashSet<string>(_allowedModsSnapshot.DisplayNames.Select(v => v.ToLowerInvariant()));

                foreach (var kvp in _playerComplianceStatus)
                {
                    var status = kvp.Value;
                    string icon, color;

                    // TimedOut is checked before HasReportedMods: a player who never
                    // answered is a finished verdict, not a pending one.
                    if (status.TimedOut)                     { icon = "✗"; color = "red"; }
                    else if (!status.HasReportedMods)        { icon = "?"; color = "yellow"; }
                    else if (status.HasMelonLoader)          { icon = "⚠"; color = "orange"; }
                    else if (!status.IsCompliant)            { icon = "✗"; color = "red"; }
                    else if (status.FailedPlugins.Count > 0) { icon = "✗"; color = "red"; }
                    // The peer found something we can't see — a local-only check such as a
                    // suspicious assembly, or a mod its manifest rejects. Still a failure.
                    else if (status.SelfReportedIllegal)     { icon = "✗"; color = "red"; }
                    else if (status.IsLegacyReport)          { icon = "◐"; color = "#AAAAFF"; }
                    else                                     { icon = "✓"; color = "lime"; }

                    string displayName = _playerDisplayNames.TryGetValue(status.SteamId, out string dn) ? dn : status.SteamId.ToString();
                    GUILayout.Label($"<color={color}>[{icon}]</color>  {displayName}", nameStyle);

                    if (status.TimedOut)
                        GUILayout.Label("      <color=#FF4444>✗ no report received - mod not installed?</color>", modStyle);

                    if (status.HasMelonLoader)
                        GUILayout.Label("      <color=orange>⚠ MelonLoader detected</color>", modStyle);

                    // Plugins that failed OUR manifest check, not the sender's claim about them.
                    foreach (var failed in status.FailedPlugins)
                        GUILayout.Label($"      <color=#FF4444>✗ {failed}</color>", modStyle);

                    if (status.SelfReportedIllegal && status.FailedPlugins.Count == 0)
                        GUILayout.Label("      <color=#FF4444>✗ own scan failed - check that player's log for the mod</color>", modStyle);

                    if (status.IsLegacyReport)
                        GUILayout.Label("      <color=#AAAAFF>◐ old mod version - report not verifiable</color>", modStyle);

                    if (status.UpdateDeadlineUtc != null && status.IsCompliant)
                        GUILayout.Label($"      <color=yellow>⏳ must update to {_allowedModsSnapshot.GetApprovedVersion(UNIFIED_MOD_GUID)} by {status.UpdateDeadlineUtc.Value.ToLocalTime():MMM d, h:mm tt}</color>", modStyle);

                    if (_remotePlayerMods.TryGetValue(status.SteamId, out string modList))
                    {
                        var failedNames = new HashSet<string>(
                            status.FailedPlugins.Select(f => (f.Split('(')[0]).Trim().ToLowerInvariant()));

                        foreach (var m in modList.Split(';'))
                        {
                            if (string.IsNullOrEmpty(m) || m.Contains("USER_HAS_MELONLOADER")) continue;
                            string modName = m.Split('|')[0];
                            bool isOurMod = modName.StartsWith("⚡");

                            // For a verified report the verdict comes from the hash check.
                            // For a legacy report only the name is available, so it is shown
                            // as indeterminate rather than as a pass - matching on an
                            // attacker-supplied name is exactly what was exploited before.
                            string modColor, modPrefix;
                            if (status.HasVerifiedReport)
                            {
                                // Our own mod's line follows the Unified Mod verdict; it never appears in FailedPlugins by name.
                                bool failed = isOurMod ? !status.IsCompliant : failedNames.Contains(modName.Trim().ToLowerInvariant());
                                modColor  = failed ? "#FF4444" : "#AAFFAA";
                                modPrefix = failed ? "✗" : "✓";
                            }
                            else
                            {
                                bool nameKnown = isOurMod || allowedNames.Contains(modName.ToLowerInvariant());
                                modColor  = nameKnown ? "#AAAAFF" : "#FF4444";
                                modPrefix = nameKnown ? "◐" : "✗";
                            }

                            GUILayout.Label($"      <color={modColor}>{modPrefix} {modName}</color>", modStyle);
                        }
                    }

                    GUILayout.Space(5);
                }

                // Players the Steam-based check can't reach. Console and crossplay players can't
                // install mods at all, but a Steam player the mod simply failed to see would land
                // here too, so this states what is known rather than clearing them.
                if (_consoleLobbyNames.Count > 0)
                {
                    GUILayout.Label("<color=#88CCFF>Console — mods not possible</color>", summaryStyle);
                    foreach (var rosterName in _consoleLobbyNames)
                        GUILayout.Label($"<color=#88CCFF>[C]</color>  {rosterName}", nameStyle);
                    GUILayout.Space(5);
                }

                if (_unverifiedLobbyNames.Count > 0)
                {
                    GUILayout.Label("<color=orange>Cannot be checked — not on Steam or console</color>", summaryStyle);
                    foreach (var rosterName in _unverifiedLobbyNames)
                        GUILayout.Label($"<color=orange>[!]</color>  {rosterName}", nameStyle);
                    GUILayout.Label("      <color=orange>these players can install mods and cannot be verified</color>", modStyle);
                    GUILayout.Space(5);
                }
            }

            GUI.DragWindow();
        }

        // --- NEW P2P NETWORKING LOGIC ---

        private bool HasMelonLoaderLoaded()
        {
            // Use the shared bridge for consistent detection across all components
            return MelonLoaderBridge.IsMelonLoaderLoaded;
        }

        private void DiscoverLobbyPlayers()
        {
            if (!SteamClient.IsValid) return;
            
            try
            {
                var now = Time.time;
                
                // Check if we've changed scenes - if so, reset discovery flag and clear old players
                string currentScene = SceneManager.GetActiveScene().name;
                if (currentScene != _lastDiscoveryScene)
                {
                    _hasLoggedDiscoveryInfo = false;
                    _lastDiscoveryScene = currentScene;
                    _lastPlayerCosmeticsCount = 0; // Reset player count tracker for new scene
                    
                    // Clear old player tracking for new scene
                    _playerComplianceStatus.Clear();
                    _playerFirstSeenTime.Clear();
                    _knownPeers.Clear();
                    _peersSentModReport.Clear();
                    _matchIdSentAfterReport.Clear();
                    _lastReportRequestTime.Clear();
                    _playersNotifiedAbout.Clear();
                    _playerDisplayNames.Clear();
                    _remotePlayerMods.Clear();
                    
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Scene changed to: {currentScene} - cleared player tracking and resetting discovery");
                }
                
                bool isFirstDiscovery = !_hasLoggedDiscoveryInfo;
                
                // Add ourselves to the tracking immediately with our mod list
                // We know we have the mod since we're running it!
                if (isFirstDiscovery && !_playerComplianceStatus.ContainsKey(SteamClient.SteamId))
                {
                    bool selfHasMelon = HasMelonLoaderLoaded();
                    var selfScan = BuildLocalPluginScanResult();
                    var selfEntry = new PlayerComplianceStatus
                    {
                        SteamId = SteamClient.SteamId,
                        FirstSeenTime = now,
                        IsCompliant = true,
                        HasReportedMods = true,
                        HasVerifiedReport = true, // our own scan is the real thing, not a claim
                        HasMelonLoader = selfHasMelon,
                        SelfReportedIllegal = selfScan.HasIllegalMods,
                        ModList = $"⚡SBGL.UnifiedMod|{UnifiedPlugin.Instance?.Info.Metadata.Version?.ToString() ?? "0.0.0"}"
                    };
                    // Show ourselves the same verdict everyone else now sees.
                    foreach (var tampered in selfScan.TamperedModNames)
                        selfEntry.FailedPlugins.Add($"{tampered} (HashMismatch)");
                    _playerComplianceStatus[SteamClient.SteamId] = selfEntry;
                    if (!_playerFirstSeenTime.ContainsKey(SteamClient.SteamId))
                    {
                        _playerFirstSeenTime[SteamClient.SteamId] = now;
                    }
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Added self ({SteamClient.SteamId}) to tracking as COMPLIANT (MelonLoader={selfHasMelon})");
                    _playerDisplayNames[SteamClient.SteamId] = SteamClient.Name ?? "Me";
                }
                
                // SIMPLE METHOD: Look for all PlayerCosmetics components in the scene
                // These represent all players currently in the game
                PlayerCosmetics[] allCosmeticComponents = new PlayerCosmetics[0];
                try
                {
                    allCosmeticComponents = UnityEngine.Object.FindObjectsByType<PlayerCosmetics>(UnityEngine.FindObjectsSortMode.None);
                    
                    if (isFirstDiscovery)
                    {
                        UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] 🔍 Scene discovery: Found {allCosmeticComponents.Length} PlayerCosmetics components");
                    }
                    
                    foreach (var cosmetics in allCosmeticComponents)
                    {
                        try
                        {
                            var playerObj = cosmetics.gameObject;
                            string objName = playerObj.name;
                            
                            if (isFirstDiscovery)
                            {
                                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]   → PlayerCosmetics object: '{objName}'");
                            }
                            
                            // Try to get Steam ID from the NetworkIdentity's owner
                            var netIdentity = playerObj.GetComponent<Mirror.NetworkIdentity>();
                            if (netIdentity != null)
                            {
                                if (isFirstDiscovery)
                                {
                                    LogVerbose($"[SBGL-CompPluginCheck]     → Has NetworkIdentity, checking for owner info");
                                }
                                
                                // Try to get the owner's Steam ID from the connectionToServer or connectionToClient
                                ulong extractedSteamId = 0;
                                bool foundSteamId = false;
                                
                                // Attempt 1: Check if connection has a connectionToClient (server-side)
                                try
                                {
                                    var connToClientProp = typeof(Mirror.NetworkIdentity).GetProperty("connectionToClient", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                    if (connToClientProp != null)
                                    {
                                        var connToClient = connToClientProp.GetValue(netIdentity);
                                        if (connToClient != null && isFirstDiscovery)
                                        {
                                            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]       → Has connectionToClient: {connToClient.GetType().Name}");
                                            
                                            // Try to extract Steam ID from connection
                                            var connType = connToClient.GetType();
                                            var authProp = connType.GetProperty("authenticationData", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                            if (authProp != null)
                                            {
                                                var authData = authProp.GetValue(connToClient);
                                                if (authData != null)
                                                {
                                                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]       → Auth data: {authData}");
                                                }
                                            }
                                        }
                                    }
                                }
                                catch { }
                                
                                // Attempt 2: Try parsing the object name as Steam ID
                                if (ulong.TryParse(objName, out ulong steamId))
                                {
                                    extractedSteamId = steamId;
                                    foundSteamId = true;
                                    if (isFirstDiscovery)
                                    {
                                        UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]     ✓ Extracted Steam ID from name: {steamId}");
                                    }
                                }
                                
                                if (foundSteamId)
                                {
                                    // Successfully extracted Steam ID
                                    if (extractedSteamId == SteamClient.SteamId)
                                    {
                                        if (isFirstDiscovery)
                                        {
                                            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]     ✓ Skipping self ({extractedSteamId})");
                                        }
                                        continue;
                                    }
                                    
                                    if (isFirstDiscovery)
                                    {
                                        UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]     ✓ Discovered player: {extractedSteamId}");
                                    }
                                    
                                    AddPlayerToTracking(extractedSteamId, now);
                                }
                                else
                                {
                                    // Name is not a Steam ID
                                    if (isFirstDiscovery)
                                    {
                                        UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]     ⚠️ PlayerCosmetics '{objName}' has no Steam ID in name. Logging details...");
                                        
                                        // Log all properties we can find
                                        var niType = netIdentity.GetType();
                                        var ownerIdProp = niType.GetProperty("ownerId", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                        if (ownerIdProp != null)
                                        {
                                            var ownerId = ownerIdProp.GetValue(netIdentity);
                                            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]       → ownerId: {ownerId}");
                                        }
                                        
                                        var netIdProp = niType.GetProperty("netId", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                        if (netIdProp != null)
                                        {
                                            var netId = netIdProp.GetValue(netIdentity);
                                            LogVerbose($"[SBGL-CompPluginCheck]       → netId: {netId}");
                                        }
                                    }
                                }
                            }
                            else
                            {
                                if (isFirstDiscovery)
                                {
                                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck]     ⚠️ PlayerCosmetics has no NetworkIdentity");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            if (isFirstDiscovery)
                            {
                                UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] Error processing PlayerCosmetics: {ex.Message}");
                            }
                        }
                    }
                    
                    if (isFirstDiscovery)
                    {
                        UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Discovery complete: {_playerComplianceStatus.Count} players added to tracking");
                    }
                }
                catch (Exception ex)
                {
                    if (isFirstDiscovery)
                    {
                        UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] Error in PlayerCosmetics discovery: {ex.Message}");
                    }
                }
                
                // FALLBACK: Refresh from the current Steam lobby if we have one
                if (_inLobby)
                {
                    try
                    {
                        foreach (var member in _currentLobby.Members)
                        {
                            if (member.Id.Value == 0) continue; // skip invalid/stale entries
                            if (member.Id.Value == (ulong)Steamworks.SteamClient.SteamId) continue;
                            if (!_knownPeers.Contains(member.Id.Value))
                            {
                                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Lobby refresh found new peer: {member.Name} ({member.Id.Value})");
                                AddPlayerToTracking(member.Id.Value, now);
                            }
                            // Always refresh display name — it gets cleared on scene change
                            if (!string.IsNullOrEmpty(member.Name))
                                _playerDisplayNames[member.Id.Value] = member.Name;
                        }
                    }
                    catch (Exception lobbyEx)
                    {
                        if (isFirstDiscovery)
                        {
                            UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Lobby member refresh error: {lobbyEx.Message}");
                        }
                    }
                }
                else if (isFirstDiscovery)
                {
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ⚠️ Not in a tracked lobby yet - OnLobbyEntered has not fired");
                }

                RefreshUnresolvedDisplayNames();
                RefreshLobbyRoster();

                _hasLoggedDiscoveryInfo = true;
                
                // Mark players as having timed out if they haven't reported mods
                var playersToMarkNonCompliant = new List<ulong>();
                
                foreach (var kvp in _playerComplianceStatus)
                {
                    var steamId = kvp.Key;
                    var status = kvp.Value;
                    
                    // Skip if they already reported
                    if (status.HasReportedMods) continue;
                    
                    // Check if enough time has passed since we first saw them
                    if (_playerFirstSeenTime.TryGetValue(steamId, out float firstSeenTime))
                    {
                        if (now - firstSeenTime >= COMPLIANCE_TIMEOUT)
                        {
                            playersToMarkNonCompliant.Add(steamId);
                        }
                    }
                }
                
                // Mark timed-out players as non-compliant (missing mod)
                foreach (var steamId in playersToMarkNonCompliant)
                {
                    var status = _playerComplianceStatus[steamId];
                    // TimedOut also gates this block: it used to re-run every tick for the
                    // life of the lobby, logging the same warning thousands of times and
                    // burying every other event in the log.
                    if (!status.HasReportedMods && !status.TimedOut)
                    {
                        UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Player {steamId} timed out without reporting mods - marking as non-compliant");
                        status.TimedOut = true;
                        status.IsCompliant = false; // They don't have the mod
                        status.ModList = "(No report received)";
                        SendComplianceNotification(steamId, status);
                        UpdateUIReport();
                    }
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] Fatal error in DiscoverLobbyPlayers: {ex.Message}\n{ex.StackTrace}");
            }
        }
        
        /// <summary>
        /// Steam delivers persona names asynchronously, and the lobby-member refresh only
        /// covers players still listed in the current lobby. A peer discovered over P2P
        /// before its name was cached previously stayed a raw SteamID for the rest of the
        /// session - which is what put a 17-digit number on the compliance banner.
        /// Retried every discovery tick until a name comes back.
        /// </summary>
        /// <summary>
        /// Names of players in the lobby that the Steam-based check never sees: console and
        /// crossplay players, who have no Steam ID. They used to be skipped silently, so the
        /// panel under-reported the lobby and gave no hint that anyone was missing.
        /// </summary>
        private void RefreshLobbyRoster()
        {
            if (!GameApiCompat.HasPlayerRoster) return;

            float now = Time.time;
            _consoleLobbyNames.Clear();
            _unverifiedLobbyNames.Clear();

            // Names of players the Steam check already covers, ourselves included. When a client
            // has no EOS account info (crossplay login failed or still pending), every roster entry
            // comes back Unknown, which listed the whole lobby - verified players and the local
            // player too - as "cannot be checked". Each Steam name clears at most one roster entry,
            // so a second player copying a verified name is still listed.
            var steamCovered = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var steamId in _playerComplianceStatus.Keys)
            {
                if (!_playerDisplayNames.TryGetValue(steamId, out string steamName) || string.IsNullOrWhiteSpace(steamName)) continue;
                steamName = steamName.Trim();
                steamCovered[steamName] = steamCovered.TryGetValue(steamName, out int n) ? n + 1 : 1;
            }

            foreach (var player in GameApiCompat.GetLobbyRoster())
            {
                if (player.Platform == PlayerPlatform.Unknown
                    && steamCovered.TryGetValue(player.Name, out int remaining) && remaining > 0)
                {
                    steamCovered[player.Name] = remaining - 1;
                    continue;
                }

                switch (player.Platform)
                {
                    case PlayerPlatform.Steam when player.SteamId != 0:
                        // Their real Steam ID, straight from the platform. Tracking them here means
                        // a Steam player is held to the mod check even if the mod never saw them
                        // join a Steam lobby, which is otherwise a way to avoid being checked.
                        _playerDisplayNames[player.SteamId] = player.Name;
                        if (player.SteamId != (ulong)Steamworks.SteamClient.SteamId)
                            AddPlayerToTracking(player.SteamId, now);
                        break;

                    case PlayerPlatform.Console:
                        // Closed platform: mods are not possible, so there is nothing to check.
                        if (!_consoleLobbyNames.Contains(player.Name))
                            _consoleLobbyNames.Add(player.Name);
                        break;

                    default:
                        // A PC platform we can't reach, or account info that hasn't arrived yet.
                        // Never treated as passing: for ranked this needs a human decision.
                        string label = player.Platform == PlayerPlatform.OtherPc && !string.IsNullOrWhiteSpace(player.AccountType)
                            ? $"{player.Name} ({player.AccountType})"
                            : player.Name;
                        if (!_unverifiedLobbyNames.Contains(label))
                            _unverifiedLobbyNames.Add(label);
                        break;
                }
            }

            _consoleLobbyNames.Sort(StringComparer.OrdinalIgnoreCase);
            _unverifiedLobbyNames.Sort(StringComparer.OrdinalIgnoreCase);
        }

        private void RefreshUnresolvedDisplayNames()
        {
            if (!SteamClient.IsValid) return;

            foreach (var steamId in _playerComplianceStatus.Keys.ToList())
            {
                if (_playerDisplayNames.TryGetValue(steamId, out string existing)
                    && !string.IsNullOrWhiteSpace(existing)
                    && existing != steamId.ToString())
                {
                    continue; // already have a real name
                }

                string resolved = null;
                try { resolved = new Steamworks.Friend(steamId).Name; } catch { }

                if (!string.IsNullOrWhiteSpace(resolved))
                {
                    _playerDisplayNames[steamId] = resolved;
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Resolved display name for {steamId}: {resolved}");
                    continue;
                }

                // Nothing cached locally yet - ask Steam to fetch it so a later tick can
                // pick it up, rather than giving up on this player permanently.
                try { Steamworks.SteamFriends.RequestUserInformation(steamId, true); } catch { }
            }
        }

        private void AddPlayerToTracking(ulong steamId, float now)
        {
            // Add player to tracking if not already there
            if (!_playerComplianceStatus.ContainsKey(steamId))
            {
                _playerComplianceStatus[steamId] = new PlayerComplianceStatus 
                { 
                    SteamId = steamId,
                    FirstSeenTime = now,
                    IsCompliant = false, // Assume non-compliant until they report
                    HasReportedMods = false
                };
                
                if (!_playerFirstSeenTime.ContainsKey(steamId))
                {
                    _playerFirstSeenTime[steamId] = now;
                }
                
                _knownPeers.Add(steamId);
                LogVerbose($"[SBGL-CompPluginCheck] Added player {steamId} to tracking (knownPeers={_knownPeers.Count})");
                TrySendCurrentMatchIdToPeer(steamId, "peer discovered");
                SendMyModsToNewPeer(steamId);
                UpdateUIReport();
            }
        }

        private static bool ShouldShareCurrentMatchId()
        {
            string matchId = SBGLeagueAutomation.SBGLPlugin.CurrentMatchId;
            if (string.IsNullOrWhiteSpace(matchId)) return false;

            string sceneName = SceneManager.GetActiveScene().name?.ToLowerInvariant() ?? string.Empty;
            if (sceneName.Contains("menu") || sceneName.Contains("driving") || sceneName.Contains("range") || sceneName.Contains("lobby"))
                return false;

            return true;
        }

        public IEnumerable<ulong> GetKnownPeerIds()
        {
            var peers = new HashSet<ulong>(_knownPeers);
            peers.UnionWith(_remotePlayerMods.Keys);
            peers.Remove(SteamClient.SteamId);
            return peers;
        }

        private void TrySendCurrentMatchIdToPeer(ulong peerId, string reason, bool peerConfirmed = false)
        {
            if (!SteamClient.IsValid || peerId == 0 || peerId == SteamClient.SteamId) return;
            if (!ShouldShareCurrentMatchId()) return;

            string matchId = SBGLeagueAutomation.SBGLPlugin.CurrentMatchId;
            if (string.IsNullOrWhiteSpace(matchId)) return;

            // Once the peer's own report has arrived, one reliable send per match ID is enough
            if (peerConfirmed && _matchIdSentAfterReport.TryGetValue(peerId, out string alreadySent) && alreadySent == matchId) return;

            try
            {
                byte[] data = Encoding.UTF8.GetBytes($"SBGL_MATCH_ID:{matchId}");
                SteamNetworking.SendP2PPacket(peerId, data, -1, SBGL_NET_CHANNEL, P2PSend.Reliable);
                if (peerConfirmed) _matchIdSentAfterReport[peerId] = matchId;
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Sent active match ID {matchId} to peer {peerId} ({reason})");
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Failed to send active match ID to peer {peerId} ({reason}): {ex.Message}");
            }
        }

        private void AcceptIncomingP2PSessions()
        {
            if (!SteamClient.IsValid) return;
            
            try
            {
                // Accept P2P sessions from all discovered peers
                foreach (var peerId in _playerComplianceStatus.Keys.ToList())
                {
                    if (peerId != SteamClient.SteamId)
                    {
                        try
                        {
                            SteamNetworking.AcceptP2PSessionWithUser(peerId);
                        }
                        catch { }
                    }
                }
                
                // Also accept from peers we've heard from via P2P
                foreach (var peerId in _knownPeers.ToList())
                {
                    if (peerId != SteamClient.SteamId)
                    {
                        try
                        {
                            SteamNetworking.AcceptP2PSessionWithUser(peerId);
                        }
                        catch { }
                    }
                }
                
                // Log SteamClient state for diagnostics
                if (Time.frameCount % 1200 == 0) // Every 20 seconds
                {
                    LogVerbose($"[SBGL-CompPluginCheck] SteamClient.IsValid={SteamClient.IsValid}, SteamClient.SteamId={SteamClient.SteamId}, Known Peers={_knownPeers.Count}, Tracked Players={_playerComplianceStatus.Count}");
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Error in AcceptIncomingP2PSessions: {ex.Message}");
            }
        }

        /// <summary>
        /// Sends our report to a peer the first time we see or hear from them, so they don't
        /// have to wait for the next periodic broadcast and time us out in the meantime.
        /// </summary>
        private void SendMyModsToNewPeer(ulong peerId)
        {
            if (peerId == 0 || peerId == SteamClient.SteamId) return;
            if (!_peersSentModReport.Add(peerId)) return;
            BroadcastMyMods(peerId);
        }

        /// <summary>
        /// Asks peers we're still waiting on to send their report, until it arrives or they time out.
        /// </summary>
        private void RequestMissingModReports()
        {
            if (!SteamClient.IsValid || _playerComplianceStatus.Count == 0) return;
            float now = Time.time;
            byte[] request = null;
            foreach (var kvp in _playerComplianceStatus)
            {
                ulong peer = kvp.Key;
                var status = kvp.Value;
                if (peer == SteamClient.SteamId || status.HasReportedMods || status.TimedOut) continue;
                if (!_playerFirstSeenTime.TryGetValue(peer, out float firstSeen) || now - firstSeen < REPORT_REQUEST_DELAY) continue;
                if (_lastReportRequestTime.TryGetValue(peer, out float last) && now - last < REPORT_REQUEST_INTERVAL) continue;

                _lastReportRequestTime[peer] = now;
                request = request ?? Encoding.UTF8.GetBytes(REPORT_REQUEST_MSG);
                try { SteamNetworking.SendP2PPacket(peer, request, -1, SBGL_NET_CHANNEL, P2PSend.Reliable); }
                catch (Exception ex) { UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Failed to request report from {peer}: {ex.Message}"); }
            }
        }

        private void BroadcastMyMods(ulong? onlyPeer = null)
        {
            if (!SteamClient.IsValid)
            {
                UnityEngine.Debug.Log("[SBGL-CompPluginCheck] BroadcastMyMods: SteamClient not valid");
                return;
            }
            try
            {
                StringBuilder sb = new StringBuilder("SBGL_REPORT:");
                
                // Broadcast our own mod signature FIRST so others know we're compliant
                string myModVer = UnifiedPlugin.Instance?.Info.Metadata.Version?.ToString() ?? "0.0.0";
                sb.Append($"⚡SBGL.UnifiedMod|{myModVer};");
                
                // Check for MelonLoader first
                bool hasMelonLoader = HasMelonLoaderLoaded();
                if (hasMelonLoader)
                {
                    sb.Append("⚠️USER_HAS_MELONLOADER;");
                    // Only log the MelonLoader warning once per session, not every broadcast
                    if (_lastMelonLoaderAnnouncementTime < 0)
                        UnityEngine.Debug.LogWarning("[SBGL-CompPluginCheck] MelonLoader detected on this client.");
                }
                
                foreach (var plugin in Chainloader.PluginInfos.Values)
                {
                    if (ShouldIgnorePluginGuid(plugin.Metadata.GUID)) continue;
                    sb.Append($"{plugin.Metadata.Name}|{plugin.Metadata.Version};");
                }
                
                // Add debug logging
                LogVerbose($"[SBGL-CompPluginCheck] BroadcastMyMods (MelonLoader={hasMelonLoader})");

                // Store our own mod list locally so the UI can display it (same format as received reports)
                // Keep the MelonLoader token so the UI renders the warning line
                string selfModList = sb.ToString().Substring("SBGL_REPORT:".Length);
                _remotePlayerMods[SteamClient.SteamId] = selfModList;
                // Also keep compliance status in sync with current MelonLoader state
                if (_playerComplianceStatus.TryGetValue(SteamClient.SteamId, out var selfStatus))
                    selfStatus.HasMelonLoader = hasMelonLoader;
                if (!_playerDisplayNames.ContainsKey(SteamClient.SteamId))
                    _playerDisplayNames[SteamClient.SteamId] = SteamClient.Name ?? "Me";

                if (_cachedReportV1 == null || Time.unscaledTime - _cachedReportTime > MOD_REPORT_CACHE_SECONDS)
                {
                    _cachedReportV1 = Encoding.UTF8.GetBytes(sb.ToString());
                    _cachedReportV2 = Encoding.UTF8.GetBytes(BuildVerifiableReport(hasMelonLoader));
                    _cachedReportTime = Time.unscaledTime;
                }
                byte[] data = _cachedReportV1;
                byte[] dataV2 = _cachedReportV2;

                // Collect all known peers
                var peersToSend = new HashSet<ulong>();
                if (onlyPeer.HasValue)
                {
                    peersToSend.Add(onlyPeer.Value);
                }
                else
                {
                    peersToSend.UnionWith(_knownPeers);
                    peersToSend.UnionWith(_remotePlayerMods.Keys);
                }

                // Also add peers from active P2P connections
                // Suppress the "Found active NetworkManager" log — not useful in steady state

                // Remove self
                peersToSend.Remove(SteamClient.SteamId);

                // Only log broadcast details if there are actually peers to send to
                if (peersToSend.Count > 0)
                    LogVerbose($"[SBGL-CompPluginCheck] Broadcasting to {peersToSend.Count} peers");

                // Both formats go out during the rollout: clients on the old build only
                // understand SBGL_REPORT and would otherwise time this player out as
                // non-compliant. Receivers that understand v2 prefer it and ignore the v1
                // copy from the same peer.
                foreach (var peer in peersToSend)
                {
                    try
                    {
                        SteamNetworking.SendP2PPacket(peer, data, -1, SBGL_NET_CHANNEL, P2PSend.Reliable);
                        SteamNetworking.SendP2PPacket(peer, dataV2, -1, SBGL_NET_CHANNEL, P2PSend.Reliable);
                    }
                    catch (Exception sendEx) { UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Failed to send to peer {peer}: {sendEx.Message}"); }
                }
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] Error in BroadcastMyMods: {ex.Message}\n{ex.StackTrace}");
            }
        }

        // ==========================================
        // VERIFIABLE COMPLIANCE REPORT (v2)
        // ==========================================
        // The v1 report carried only "Name|Version" per plugin, and the receiver's entire
        // verdict was a substring test for the SBGL.UnifiedMod marker. Both the plugin
        // names and that marker are attacker-chosen strings, so a cheat shipped under a
        // borrowed allow-listed name read as fully compliant to every other player.
        //
        // v2 sends the GUID and the SHA-256 of each loaded assembly so the RECEIVER can run
        // the manifest check itself, rather than trusting the sender's own claim.
        internal const string REPORT_V2_PREFIX = "SBGL_REPORT2:";

        /// <summary>Strips the field/record delimiters so a crafted plugin name can't forge extra records.</summary>
        private static string SanitizeReportField(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace(";", " ").Replace("|", " ").Replace("\n", " ").Replace("\r", " ").Trim();
        }

        private string BuildVerifiableReport(bool hasMelonLoader)
        {
            var sb = new StringBuilder(REPORT_V2_PREFIX);

            // MOD record: this mod's own version and assembly hash. The receiver checks that
            // hash against the manifest's pinned entry for com.sbgl.unified, so compliance is
            // no longer "the payload contained a magic string".
            string ownVersion = UnifiedPlugin.Instance?.Info.Metadata.Version?.ToString() ?? "0.0.0";
            sb.Append($"MOD|{SanitizeReportField(ownVersion)}|{GetOwnUnifiedModSha256()};");

            sb.Append($"ML|{(hasMelonLoader ? 1 : 0)};");

            // The sender's own local scan verdict. Self-reported and therefore not trusted on
            // its own, but a peer whose self-report disagrees with our independent check is a
            // strong signal worth surfacing to staff.
            var localScan = BuildLocalPluginScanResult();
            sb.Append($"SCAN|{(localScan.HasIllegalMods ? 1 : 0)}|{localScan.TamperedModNames.Count}|{localScan.SuspiciousRuntimeAssemblies.Count};");

            foreach (var plugin in Chainloader.PluginInfos.Values)
            {
                string guid = plugin.Metadata.GUID;
                if (!string.IsNullOrWhiteSpace(guid) && guid.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)) continue;

                sb.Append($"P|{SanitizeReportField(guid)}|{SanitizeReportField(plugin.Metadata.Name)}|{SanitizeReportField(plugin.Metadata.Version?.ToString())}|{GetPluginSha256(plugin)};");
            }

            return sb.ToString();
        }

        /// <summary>
        /// Verifies a peer's v2 report against OUR copy of the manifest. Nothing the sender
        /// says about its own legitimacy is taken at face value.
        /// </summary>
        private void ApplyVerifiableReport(PlayerComplianceStatus status, string payload)
        {
            status.LastVerifiablePayload = payload;
            status.CannotVerify = false;
            status.HasReportedMods = true;
            status.HasVerifiedReport = true;
            status.IsLegacyReport = false;
            status.TimedOut = false; // a late report clears the timeout verdict
            status.FailedPlugins.Clear();
            status.UnifiedVersionState = UnifiedVersionState.Current;
            status.UpdateDeadlineUtc = null;

            bool unifiedModVerified = false;
            bool manifestMissing = false;
            var displayList = new StringBuilder();

            foreach (var record in payload.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(record)) continue;
                string[] f = record.Split('|');

                switch (f[0])
                {
                    case "MOD":
                        // Compliance = the peer is running an assembly that matches the
                        // manifest's pinned hash for this mod. If we hold no manifest we
                        // cannot judge, so treat the report as unverifiable rather than
                        // declaring the peer non-compliant.
                        if (f.Length >= 3)
                        {
                            var modVerdict = EvaluatePlugin("com.sbgl.unified", f[2]);
                            if (modVerdict == PluginVerdict.ManifestUnavailable)
                                manifestMissing = true;
                            unifiedModVerified = modVerdict == PluginVerdict.Approved;
                            displayList.Append($"⚡SBGL.UnifiedMod|{f[1]};");
                            if (unifiedModVerified)
                                status.UpdateDeadlineUtc = _allowedModsSnapshot.GetHashExpiryUtc(f[2]);

                            // A failed pin is usually just an old release. Say so, so the
                            // panel reads "needs to update" rather than looking like tampering.
                            if (modVerdict == PluginVerdict.HashMismatch && System.Version.TryParse(f[1], out var peerVersion))
                            {
                                RefreshReleaseIfPeerIsAhead(peerVersion);
                                status.UnifiedVersionState = GetUnifiedVersionState(peerVersion);
                                string versionNote = DescribeUnifiedVersionProblem(status.UnifiedVersionState, peerVersion);
                                if (versionNote != null) status.FailedPlugins.Add(versionNote);
                            }
                        }
                        break;

                    case "ML":
                        status.HasMelonLoader = f.Length >= 2 && f[1] == "1";
                        break;

                    case "SCAN":
                        status.SelfReportedIllegal = f.Length >= 2 && f[1] == "1";
                        break;

                    case "P":
                        if (f.Length >= 5)
                        {
                            string guid = f[1], name = f[2], version = f[3], hash = f[4];
                            if (string.Equals(guid, "com.sbgl.unified", StringComparison.OrdinalIgnoreCase)) break;

                            var verdict = EvaluatePlugin(guid, hash);
                            if (IsFailingVerdict(verdict))
                                status.FailedPlugins.Add($"{name} ({verdict})");

                            displayList.Append($"{name}|{version};");
                        }
                        break;
                }
            }

            status.ModList = displayList.ToString();
            _remotePlayerMods[status.SteamId] = status.ModList;

            if (manifestMissing)
            {
                // We received a well-formed report but have nothing to check it against.
                status.HasVerifiedReport = false;
                status.FailedPlugins.Clear();
                if (IsManifestUnavailable)
                {
                    // The fetch failed: fail closed. The peer is not cleared and shows as
                    // unchecked. The report is kept and re-checked once the list loads.
                    status.CannotVerify = true;
                    status.IsLegacyReport = false;
                    status.IsCompliant = false;
                    status.FailedPlugins.Add("Can't verify - approved mods list unavailable on this PC");
                    if (status.LastLoggedVerdict != "cannot-verify")
                    {
                        status.LastLoggedVerdict = "cannot-verify";
                        UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] Cannot verify player {status.SteamId}: the approved-mods list failed to load ({_manifestFailureReason}). Treating as unverified, not compliant.");
                    }
                }
                else
                {
                    // Still loading at startup: shown as unverified for a few seconds, then
                    // re-checked when the list lands.
                    status.IsLegacyReport = true;
                    status.IsCompliant = true;
                }
                return;
            }

            status.IsCompliant = unifiedModVerified;

            // Log only when this player's verdict actually changes - the same report arrives
            // every few seconds and previously re-logged both errors each time.
            string verdictSignature = $"{unifiedModVerified}|{status.HasMelonLoader}|{string.Join(",", status.FailedPlugins.ToArray())}";
            if (verdictSignature != status.LastLoggedVerdict)
            {
                status.LastLoggedVerdict = verdictSignature;

                if (!unifiedModVerified)
                    UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] ⚠️ Player {status.SteamId} is not running a manifest-matching SBGL.UnifiedMod.");

                if (status.FailedPlugins.Count > 0)
                    UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] ⚠️ Player {status.SteamId} reported plugins failing verification: {string.Join(", ", status.FailedPlugins.ToArray())}");

                if (unifiedModVerified && status.FailedPlugins.Count == 0)
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Player {status.SteamId} verified clean.");
            }
        }

        private void ListenForModReports()
        {
            if (!SteamClient.IsValid) return;
            uint size;
            while (SteamNetworking.IsP2PPacketAvailable(out size, SBGL_NET_CHANNEL))
            {
                byte[] buffer = new byte[size];
                uint bytesRead = 0;
                SteamId remoteId = default;

                if (SteamNetworking.ReadP2PPacket(buffer, ref bytesRead, ref remoteId, SBGL_NET_CHANNEL))
                {
                    string msg = Encoding.UTF8.GetString(buffer);
                    LogVerbose($"[SBGL-CompPluginCheck] Received from peer {remoteId.Value}: {msg}");
                    
                    // Add this peer to our known peers so we broadcast back to them
                    _knownPeers.Add(remoteId.Value);
                    SendMyModsToNewPeer(remoteId.Value);
                    
                    if (msg == REPORT_REQUEST_MSG)
                    {
                        float now = Time.time;
                        if (!_lastReportReplyTime.TryGetValue(remoteId.Value, out float lastReply) || now - lastReply >= REPORT_REPLY_COOLDOWN)
                        {
                            _lastReportReplyTime[remoteId.Value] = now;
                            LogVerbose($"[SBGL-CompPluginCheck] Peer {remoteId.Value} asked for our report - resending");
                            BroadcastMyMods(remoteId.Value);
                        }
                    }
                    else if (msg.StartsWith("SBGL_POLL_"))
                    {
                        Features.Poll.PollManager.Instance?.HandlePacket(msg, remoteId.Value);
                    }
                    else if (msg.StartsWith("SBGL_MATCH_ID:"))
                    {
                        string matchId = msg.Replace("SBGL_MATCH_ID:", "").Trim();
                        // Forward the incoming Match ID to the MatchResultSubmissionService, but delay slightly
                        // to avoid non-host clients adopting a host Match ID during mid-round scoreboard flashes.
                        try
                        {
                            StartCoroutine(ForwardP2PMatchIdWithDelay(matchId, 2.0f, remoteId.Value));
                        }
                        catch
                        {
                            // If coroutine cannot be started for any reason, fall back to immediate forwarding.
                            SBGLeagueAutomation.MatchResultSubmissionService.HandleIncomingMatchIdBroadcast(matchId);
                            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Forwarded P2P Match ID (immediate fallback) from {remoteId.Value}: {matchId}");
                        }
                    }
                    else if (msg.StartsWith(REPORT_V2_PREFIX))
                    {
                        TrySendCurrentMatchIdToPeer(remoteId.Value, "mod report received", peerConfirmed: true);

                        if (!_playerComplianceStatus.ContainsKey(remoteId.Value))
                            _playerComplianceStatus[remoteId.Value] = new PlayerComplianceStatus { FirstSeenTime = Time.time };

                        var v2Status = _playerComplianceStatus[remoteId.Value];
                        v2Status.SteamId = remoteId.Value;
                        ApplyVerifiableReport(v2Status, msg.Substring(REPORT_V2_PREFIX.Length));

                        if (!v2Status.IsCompliant || v2Status.FailedPlugins.Count > 0 || v2Status.HasMelonLoader)
                            SendComplianceNotification(remoteId.Value, v2Status);

                        UpdateUIReport();
                    }
                    else if (msg.StartsWith("SBGL_REPORT:"))
                    {
                        string modList = msg.Replace("SBGL_REPORT:", "");

                        // A verified v2 report always wins over the legacy copy the same peer
                        // sends alongside it during the rollout.
                        if (_playerComplianceStatus.TryGetValue(remoteId.Value, out var existing) && existing.HasVerifiedReport)
                            continue;

                        // A mod report from a peer guarantees the P2P path is live, so reply with the
                        // current active match ID when we're already in a round. This lets late joiners or
                        // reconnecting players adopt the existing match instead of creating a new one.
                        TrySendCurrentMatchIdToPeer(remoteId.Value, "mod report received", peerConfirmed: true);
                        
                        // Create/update compliance status for this player
                        if (!_playerComplianceStatus.ContainsKey(remoteId.Value))
                        {
                            _playerComplianceStatus[remoteId.Value] = new PlayerComplianceStatus { FirstSeenTime = Time.time };
                        }
                        
                        var status = _playerComplianceStatus[remoteId.Value];
                        status.SteamId = remoteId.Value;
                        status.HasReportedMods = true;
                        status.ModList = modList;
                        status.HasMelonLoader = modList.Contains("⚠️USER_HAS_MELONLOADER");

                        // Legacy report: the payload carries no GUIDs and no hashes, so this
                        // marker check proves only that something claimed to be the mod. It is
                        // retained for peers still on the old build and is surfaced in the UI as
                        // unverified rather than as a clean pass.
                        //
                        // ROLLOUT: this branch is a downgrade path. A client can decline to send
                        // the v2 packet and be graded as "unverified" instead of "flagged".
                        // DELETE this entire branch once the fleet is on a v2-capable build, so
                        // that anything not sending a verifiable report simply times out as
                        // non-compliant.
                        status.IsLegacyReport = true;
                        status.HasVerifiedReport = false;
                        status.TimedOut = false; // a late report clears the timeout verdict
                        status.FailedPlugins.Clear();
                        status.IsCompliant = modList.Contains("⚡SBGL.UnifiedMod");
                        
                        // Check for MelonLoader alert in the mod list
                        if (status.HasMelonLoader)
                        {
                            UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] ⚠️⚠️⚠️ ALERT: Player {remoteId.Value} HAS MELONLOADER INSTALLED ⚠️⚠️⚠️");
                            modList = modList.Replace("⚠️USER_HAS_MELONLOADER;", "");
                        }
                        
                        // Check if player is missing the SBGL mod
                        if (!status.IsCompliant)
                        {
                            UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] ⚠️ MISSING MOD ALERT: Player {remoteId.Value} does NOT have SBGL.UnifiedMod installed! Their mod list: {modList}");
                            SendComplianceNotification(remoteId.Value, status);
                        }
                        
                        _remotePlayerMods[remoteId.Value] = modList;
                        UpdateUIReport();
                    }
                }
            }
        }

        private System.Collections.IEnumerator ForwardP2PMatchIdWithDelay(string matchId, float delaySeconds, ulong senderId)
        {
            yield return new WaitForSeconds(delaySeconds);
            try
            {
                SBGLeagueAutomation.MatchResultSubmissionService.HandleIncomingMatchIdBroadcast(matchId);
                LogVerbose($"[SBGL-CompPluginCheck] Forwarded P2P Match ID (delayed {delaySeconds:0.#}s) from {senderId}: {matchId}");
            }
            catch (System.Exception ex)
            {
                UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Error forwarding Match ID: {ex.Message}");
            }
        }

        // --- END NEW P2P NETWORKING LOGIC ---

        /// <summary>Returns all known peer Steam IDs (excluding self) for use by other features.</summary>
        internal static IEnumerable<ulong> GetKnownPeers()
        {
            var instance = UnityEngine.Object.FindFirstObjectByType<CompetitivePluginCheck>();
            if (instance == null) return System.Array.Empty<ulong>();
            var peers = new HashSet<ulong>(instance._knownPeers);
            peers.UnionWith(instance._remotePlayerMods.Keys);
            if (SteamClient.IsValid) peers.Remove(SteamClient.SteamId);
            return peers;
        }

        /// <summary>
        /// Returns true if any known peer is broadcasting a newer version of SBGL.UnifiedMod than this client.
        /// Used by MatchResultSubmission to defer Match record creation to the highest-version player.
        /// </summary>
        internal static bool HasHigherVersionPeer()
        {
            var instance = UnityEngine.Object.FindFirstObjectByType<CompetitivePluginCheck>();
            if (instance == null) return false;

            System.Version myVersion = UnifiedPlugin.Instance?.Info.Metadata.Version ?? new System.Version(0, 0, 0);

            foreach (var modList in instance._remotePlayerMods.Values)
            {
                if (string.IsNullOrEmpty(modList)) continue;
                foreach (var entry in modList.Split(';'))
                {
                    if (!entry.StartsWith("⚡SBGL.UnifiedMod|")) continue;
                    string versionStr = entry.Substring("⚡SBGL.UnifiedMod|".Length).Trim();
                    if (System.Version.TryParse(versionStr, out System.Version peerVersion) && peerVersion > myVersion)
                        return true;
                    break;
                }
            }
            return false;
        }

        internal static string GetCurrentSteamLobbyId()
        {
            var instance = UnityEngine.Object.FindFirstObjectByType<CompetitivePluginCheck>();
            if (instance == null || !instance._inLobby || !instance._currentLobby.Id.IsValid)
                return string.Empty;

            return instance._currentLobby.Id.Value.ToString();
        }

        private void SendComplianceNotification(ulong steamId, PlayerComplianceStatus status)
        {
            if (_playersNotifiedAbout.Contains(steamId)) return; // Already notified about this player
            
            _playersNotifiedAbout.Add(steamId);
            
            string reason;
            if (status.HasMelonLoader)
                reason = "MelonLoader detected";
            else if (status.FailedPlugins.Count > 0)
                reason = "failed plugin verification: " + string.Join(", ", status.FailedPlugins.ToArray());
            else if (!status.IsCompliant)
                reason = "no manifest-matching SBGL.UnifiedMod";
            else
                reason = "unverified report";

            string message = $"[SBGL] ⚠️ Player {steamId} failed compliance check: {reason}";
            
            // Log the notification
            UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] NOTIFICATION: {message}");
            
            // Attempt to send via game chat API (using reflection)
            try
            {
                // Try to find and use game chat system
                var chatType = System.Type.GetType("GameAssembly+Chat, GameAssembly");
                if (chatType != null)
                {
                    var sendMethod = chatType.GetMethod("SendChatMessage", 
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    if (sendMethod != null)
                    {
                        sendMethod.Invoke(null, new object[] { message });
                        UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Chat message sent via game API");
                    }
                }
            }
            catch (System.Exception ex)
            {
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Chat API not available (this is OK): {ex.Message}");
            }
        }

        private void AnnounceOwnMelonLoaderToChat()
        {
            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ AnnounceOwnMelonLoaderToChat() called");
            
            // Only announce if the config option is enabled
            if (!ConfigMelonLoaderChatEnabled)
            {
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] MelonLoader chat announcement is disabled in config - skipping");
                return;
            }

            // Only announce in SBGL-marked lobbies (lobby name starts with "SBGL-")
            // Must be in an active lobby first
            if (!_inLobby) return;

            // Use the lobby name captured in real-time by the Harmony patch on BNetworkManager.set_LobbyName
            string lobbyName = _currentLobbyName;

            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Lobby name check: '{lobbyName}'");
            if (!lobbyName.StartsWith("SBGL-"))
            {
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Lobby '{lobbyName}' is not an SBGL lobby - skipping announcement");
                return;
            }
            
            // Send chat announcement about our own MelonLoader installation
            // This is sent EVERY 10 SECONDS - security concern overrides config preference
            
            // Get display name - try to get from shared player profile, fallback to Steam ID
            string displayName = UnifiedPlugin.GetPlayerProfile()?.DisplayName;
            if (string.IsNullOrEmpty(displayName))
            {
                displayName = SteamClient.SteamId.ToString();
            }
            
            string message = $"⚠️ MELONLOADER DETECTED: Player {displayName} is running MelonLoader!";
            
            UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Announcing MelonLoader presence: {message}");
            
            // Attempt to send via game chat API (using reflection) - try multiple API paths
            bool sentSuccessfully = TrySendChatMessage(message);
            
            if (!sentSuccessfully)
            {
                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ℹ️ Chat API not available (game may not have public chat API). MelonLoader detection is still being broadcast via P2P to other SBGL mod users.");
            }
        }
        
        private bool TrySendChatMessage(string message)
        {
            // Try TextChatManager - the in-game chat system
            string[] textChatManagerPaths = new[]
            {
                "GameAssembly+TextChatManager, GameAssembly",
                "GameAssembly.TextChatManager, GameAssembly",
                "TextChatManager, GameAssembly"
            };
            
            string[] methodNames = new[] 
            { 
                "SendChatMessage", 
                "PostMessage", 
                "AddMessage",
                "Send",
                "SendMessage"
            };
            
            foreach (var typePath in textChatManagerPaths)
            {
                try
                {
                    var chatType = System.Type.GetType(typePath);
                    if (chatType == null) continue;
                    
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Found TextChatManager type: {typePath}");
                    
                    // Try static methods
                    foreach (var methodName in methodNames)
                    {
                        try
                        {
                            var sendMethod = chatType.GetMethod(methodName, 
                                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                                null, new System.Type[] { typeof(string) }, null);
                            
                            if (sendMethod != null)
                            {
                                sendMethod.Invoke(null, new object[] { message });
                                UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Chat message sent via static {typePath}.{methodName}");
                                return true;
                            }
                        }
                        catch { }
                    }
                    
                    // Try instance method through singleton (Instance, Singleton, or _instance)
                    var instanceProp = chatType.GetProperty("Instance", 
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static) 
                        ?? chatType.GetProperty("Singleton",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                        ?? chatType.GetField("_instance",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static 
                        | System.Reflection.BindingFlags.NonPublic)?.DeclaringType?.GetProperty("_instance", 
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    
                    if (instanceProp == null)
                    {
                        // Try to find Instance field
                        var instanceField = chatType.GetField("Instance",
                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                        if (instanceField != null)
                        {
                            var instance = instanceField.GetValue(null);
                            if (instance != null)
                            {
                                foreach (var methodName in methodNames)
                                {
                                    try
                                    {
                                        var sendMethod = chatType.GetMethod(methodName,
                                            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                        if (sendMethod != null)
                                        {
                                            sendMethod.Invoke(instance, new object[] { message });
                                            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Chat message sent via {typePath}.{methodName}() [instance field]");
                                            return true;
                                        }
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                    else if (instanceProp is System.Reflection.PropertyInfo prop)
                    {
                        var instance = prop.GetValue(null);
                        if (instance != null)
                        {
                            foreach (var methodName in methodNames)
                            {
                                try
                                {
                                    var sendMethod = chatType.GetMethod(methodName,
                                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                                    if (sendMethod != null)
                                    {
                                        sendMethod.Invoke(instance, new object[] { message });
                                        UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] ✓ Chat message sent via {typePath}.{methodName}() [singleton]");
                                        return true;
                                    }
                                }
                                catch { }
                            }
                        }
                    }
                    
                    // List available methods for debugging
                    var methods = chatType.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance);
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Available methods on {typePath}: {string.Join(", ", System.Linq.Enumerable.Select(methods, m => m.Name).Distinct())}");
                }
                catch (System.Exception ex)
                {
                    UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] Error trying {typePath}: {ex.Message}");
                }
            }
            
            UnityEngine.Debug.Log($"[SBGL-CompPluginCheck] TextChatManager not found or no compatible method available");
            return false;
        }

        public void TriggerManualSync()
        {
            StopAllCoroutines();
            _isSyncing = false;
            StartCoroutine(AutoUpdateLoop());
        }

        private string GetOrdinal(int number)
        {
            if (number <= 0) return number.ToString();
            switch (number % 100)
            {
                case 11:
                case 12:
                case 13:
                    return number + "th";
            }
            switch (number % 10)
            {
                case 1: return number + "st";
                case 2: return number + "nd";
                case 3: return number + "rd";
                default: return number + "th";
            }
        }

        private void ResetPlayerData(string userStatus = "Updating...")
        {
            _activeUsername = userStatus;
            _playerRank = "N/A"; _playerMMR = "0"; _playerPeak = "0"; _matches = "0";
            _lastChange = "0"; _top3s = "0"; _avgScore = "0.0"; _winRate = "0%";
            if (_profileIcon != null) _profileIcon.color = new Color(1, 1, 1, 0); // hide avatar, keep placeholder visible
            if (_flagIcon != null) _flagIcon.color = new Color(1, 1, 1, 0);
            _clanTag = "";
        }

        private string GetInGameName()
        {
            try
            {
                var steamAssembly = System.AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "com.rlabrecque.steamworks.net" || a.GetName().Name.Contains("Steamworks"));

                if (steamAssembly != null)
                {
                    var steamType = steamAssembly.GetType("Steamworks.SteamClient");
                    if (steamType != null)
                    {
                        var nameProp = steamType.GetProperty("Name", BindingFlags.Public | BindingFlags.Static);
                        string foundName = nameProp?.GetValue(null)?.ToString();
                        if (!string.IsNullOrEmpty(foundName)) return foundName;
                    }
                }
            }
            catch (Exception e)
            {
                UnityEngine.Debug.Log($"[SBGL] Steam Reflection failed (Safe): {e.Message}");
            }
            return "";
        }

        IEnumerator AutoUpdateLoop()
        {            // Wait for player profile to be resolved by UnifiedPlugin before starting
            float waitTimeout = 0f;
            while (!UnifiedPlugin.IsPlayerProfileResolved() && waitTimeout < 12f)
            {
                yield return new WaitForSeconds(0.5f);
                waitTimeout += 0.5f;
            }
            
            if (UnifiedPlugin.IsPlayerProfileResolved())
            {
                var profile = UnifiedPlugin.GetPlayerProfile();
                UnityEngine.Debug.Log($"[CompetitivePluginCheck] Profile now resolved: {profile.DisplayName} (ID: {profile.ID})");
            }
                        while (true)
            {
                yield return TriggerFullSync(ConfigPlayerId?.Trim());
                float timer = _configUpdateInterval.Value * 60f;
                while (timer > 0)
                {
                    _timeUntilNextUpdate = timer;
                    if (_manifestState != ManifestState.Loaded && !_manifestFetchInFlight
                        && Time.realtimeSinceStartup >= _nextManifestRetryTime)
                        StartCoroutine(FetchManifestRoutine());
                    UpdateUIReport();
                    yield return new WaitForSeconds(1f);
                    timer -= 1f;
                }
            }
        }

        IEnumerator TriggerFullSync(string configId)
        {
            if (_isSyncing) yield break;
            if (!string.IsNullOrEmpty(_spectatedPlayerName)) yield break; // keep spectated view
            _isSyncing = true;
            _syncStatus = "Syncing...";
            ResetPlayerData();
            UpdateUIReport();

            string idToUse = "";
            
            // Try to get profile from centralized UnifiedPlugin resolution
            if (UnifiedPlugin.IsPlayerProfileResolved())
            {
                var profile = UnifiedPlugin.GetPlayerProfile();
                idToUse = profile.ID;
                ResolvedID = profile.ID;
                ResolvedName = profile.DisplayName;
            }
            else
            {
                // Fallback: try to resolve from Steam name if unified resolution hasn't completed
                string steamName = GetInGameName();
                if (!string.IsNullOrEmpty(steamName))
                {
                    yield return ResolvePlayerIdFromName(steamName);
                    if (ResolvedID != "None") idToUse = ResolvedID;
                }
            }

            if (string.IsNullOrEmpty(idToUse) || idToUse == "None")
            {
                if (!string.IsNullOrEmpty(configId) && configId != "PASTE_ID_HERE")
                {
                    idToUse = configId;
                    ResolvedID = configId;
                }
            }

            // Always fetch the allowed mods list regardless of whether the player has a linked ID
            yield return CheckPluginsRoutine();

            if (!string.IsNullOrEmpty(idToUse) && idToUse != "None" && idToUse != "PASTE_ID_HERE")
            {
                yield return FetchPlayerData(idToUse);
                yield return FetchLeaderboardRank(idToUse);
                yield return GetNetworkTime();
                yield return FetchEvents();
                yield return FetchRecentMatches(idToUse);
                _syncStatus = (_activeUsername == "Invalid ID" || _activeUsername == "API Offline") ? "Error" : "Connected";
            }
            else
            {
                _syncStatus = "ID Required";
                ResetPlayerData("Link ID in Settings");
            }

            var menuTabs = UnityEngine.Object.FindFirstObjectByType<MenuTabs>();
            if (menuTabs != null) SBGLTabManager.Inject(menuTabs);

            _isSyncing = false;
            UpdateUIReport();
        }

        IEnumerator FetchRecentMatches(string id)
        {
            string authToken = UnifiedPlugin.GetCurrentAuthToken();
            string url = $"{UnifiedPlugin.GetCurrentBaseApi()}/match_entry?player_id=eq.{UnityWebRequest.EscapeURL(id)}&order=match_date.desc&limit=5";

            using (UnityWebRequest r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("apikey", authToken);
                r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                r.certificateHandler = new BypassCertificate();
                yield return r.SendWebRequest();
                if (r.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var ja = JArray.Parse(r.downloadHandler.text);
                        _recentMatches.Clear();

                        foreach (var item in ja.OfType<JObject>())
                        {
                            int pos = (int)(item["finish_position"]?.Value<float>() ?? 0);
                            int adj = (int)(item["adjusted_match_score"]?.Value<float>() ?? 0);
                            int par = (int)(item["score_vs_par"]?.Value<float>() ?? 0);
                            int mmr = (int)(item["mmr_change"]?.Value<float>() ?? 0);
                            int post = (int)(item["post_match_mmr"]?.Value<float>() ?? 0);
                            string dtRaw = item["match_date"]?.ToString() ?? "";
                            string dateStr = DateTime.TryParse(dtRaw, out DateTime dt) ? dt.ToString("MM/dd") : "??/??";

                            string posStr = GetOrdinal(pos);
                            string mmrColor = mmr >= 0 ? "#55FF55" : "#FF5555";
                            string parSign = par > 0 ? "+" : "";

                            string summary =
                                $"<color=#888888>{dateStr}</color> | <b>Pos: {posStr}</b> | Score: {adj} ({parSign}{par}) | MMR: {post} (<color={mmrColor}>{(mmr >= 0 ? "+" : "")}{mmr}</color>)";

                            _recentMatches.Add(new MatchEntry
                            {
                                match_summary = summary,
                                match_date = dtRaw
                            });
                        }
                    }
                    catch { }
                }
            }
        }

        IEnumerator FetchEvents()
        {
            string authToken = UnifiedPlugin.GetCurrentAuthToken();
            string url = $"{UnifiedPlugin.GetCurrentBaseApi()}/pro_series_event?order=event_date.asc&limit=50";
            using (UnityWebRequest r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("apikey", authToken);
                r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                r.certificateHandler = new BypassCertificate();
                yield return r.SendWebRequest();
                if (r.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var ja = JArray.Parse(r.downloadHandler.text);
                        _upcomingEvents.Clear();
                        DateTime today = DateTime.Now.Date;
                        foreach (var item in ja)
                        {
                            string dateStr = item["event_date"]?.ToString() ?? "";
                            if (DateTime.TryParse(dateStr, out DateTime dt) && dt.Date >= today)
                            {
                                _upcomingEvents.Add(new ProSeriesEvent
                                {
                                    name = item["name"]?.ToString() ?? "Tournament",
                                    event_date = dateStr
                                });
                                if (_upcomingEvents.Count >= 5) break;
                            }
                        }
                    }
                    catch { }
                }
            }
        }

        IEnumerator ResolvePlayerIdFromName(string playerName)
        {
            string authToken = UnifiedPlugin.GetCurrentAuthToken();
            string url = $"{UnifiedPlugin.GetCurrentBaseApi()}/match_entry?display_name=ilike.{UnityWebRequest.EscapeURL(playerName)}&order=match_date.desc&limit=5";
            using (UnityWebRequest r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("apikey", authToken);
                r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                r.certificateHandler = new BypassCertificate();
                yield return r.SendWebRequest();
                if (r.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var res = JArray.Parse(r.downloadHandler.text);
                        if (res.Count > 0)
                        {
                            ResolvedID = res[0]["id"]?.ToString() ?? "None";
                            ResolvedName = res[0]["display_name"]?.ToString() ?? "Not Found";
                            if (ConfigPlayerId == "PASTE_ID_HERE") { ConfigPlayerId = ResolvedID; }
                        }
                        else { ResolvedID = "None"; }
                    }
                    catch { ResolvedID = "None"; }
                }
            }
        }
        

        IEnumerator FetchPlayerData(string id)
        {
            string authToken = UnifiedPlugin.GetCurrentAuthToken();
            string url = $"{UnifiedPlugin.GetCurrentPlayerApi()}?id=eq.{UnityWebRequest.EscapeURL(id)}";
            using (UnityWebRequest r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("apikey", authToken);
                r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                r.certificateHandler = new BypassCertificate();
                yield return r.SendWebRequest();
                if (r.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var ja = JArray.Parse(r.downloadHandler.text);
                        if (ja.Count == 0) { ResetPlayerData("Invalid ID"); yield break; }
                        var p = ja[0];
                        _activeUsername = p["display_name"]?.ToString() ?? "Player";
                        _playerMMR = p["current_mmr"]?.ToString() ?? "0";
                        _playerPeak = p["highest_mmr_ever"]?.ToString() ?? "0";
                        _matches = p["matches_played"]?.ToString() ?? "0";
                        _lastChange = p["latest_mmr_change"]?.ToString() ?? "0";
                        _top3s = p["top_3_finishes"]?.ToString() ?? "0";
                        float.TryParse(p["average_score_vs_par"]?.ToString() ?? "0", out float avg); _avgScore = avg.ToString("F1");
                        float w = 0, t = 0; float.TryParse(p["wins"]?.ToString(), out w); float.TryParse(p["matches_played"]?.ToString(), out t);
                        _winRate = t > 0 ? $"{(w / t * 100):F0}%" : "0%";
                        if (p["profile_pic_url"] != null && !string.IsNullOrEmpty(p["profile_pic_url"].ToString()))
                            StartCoroutine(DownloadProfilePic(p["profile_pic_url"].ToString()));
                        StartCoroutine(FetchFlag(_activeUsername));

                        StartCoroutine(FetchClanTag(p["id"]?.ToString() ?? id));
                    }
                    catch { ResetPlayerData("Data Error"); }
                }
                else { ResetPlayerData("API Offline"); }
            }
        }

        /// <summary>
        /// Looks up the player's faction and caches its clan tag for display on the stats card.
        /// The faction table stores its roster as a member_player_ids array, so a single
        /// containment query resolves the tag without needing a join.
        /// </summary>
        IEnumerator FetchClanTag(string playerId)
        {
            _clanTag = "";
            if (string.IsNullOrWhiteSpace(playerId)) yield break;

            string authToken = UnifiedPlugin.GetCurrentAuthToken();
            string filter = UnityWebRequest.EscapeURL($"cs.[\"{playerId}\"]");
            string url = $"{UnifiedPlugin.GetCurrentBaseApi()}/faction?member_player_ids={filter}&select=clan_tag&limit=1";

            using (UnityWebRequest r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("apikey", authToken);
                r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                r.certificateHandler = new BypassCertificate();
                yield return r.SendWebRequest();

                if (r.result != UnityWebRequest.Result.Success) yield break;

                try
                {
                    var ja = JArray.Parse(r.downloadHandler.text);
                    if (ja.Count > 0)
                    {
                        _clanTag = ja[0]["clan_tag"]?.ToString()?.Trim() ?? "";
                    }
                }
                catch { _clanTag = ""; }
            }

            UpdateUIReport();
        }

        IEnumerator FetchLeaderboardRank(string id)
        {
            string authToken = UnifiedPlugin.GetCurrentAuthToken();
            string url = $"{UnifiedPlugin.GetCurrentPlayerApi()}?active_status=eq.true&matches_played=gt.0&order=current_mmr.desc&select=id,current_mmr";

            using (UnityWebRequest r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("apikey", authToken);
                r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                r.certificateHandler = new BypassCertificate();

                yield return r.SendWebRequest();

                if (r.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var ps = JArray.Parse(r.downloadHandler.text);
                        _totalPlayers = ps.Count.ToString();

                        int rank = 1;
                        foreach (var p in ps)
                        {
                            if (p["id"]?.ToString() == id)
                            {
                                _playerRank = rank.ToString();
                                break;
                            }
                            rank++;
                        }
                    }
                    catch { }
                }
            }
        }

        IEnumerator GetNetworkTime()
        {
            string url = "https://timeapi.io/api/Time/current/zone?timeZone=UTC";
            using (UnityWebRequest webRequest = UnityWebRequest.Get(url))
            {
                webRequest.timeout = 5;
                yield return webRequest.SendWebRequest();
                if (webRequest.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var json = JObject.Parse(webRequest.downloadHandler.text);
                        string timeStr = json["dateTime"]?.ToString();
                        if (DateTime.TryParse(timeStr, out DateTime dt))
                        {
                            _lastSyncTime = dt.ToLocalTime().ToString("HH:mm:ss");
                            yield break;
                        }
                    }
                    catch { }
                }
            }
            _lastSyncTime = DateTime.Now.ToString("HH:mm:ss") + " (Local)";
        }

        IEnumerator DownloadProfilePic(string url)
        {
            if (string.IsNullOrEmpty(url)) yield break;
            if (url.StartsWith("http://")) url = url.Replace("http://", "https://");
            using (UnityWebRequest request = UnityWebRequestTexture.GetTexture(url))
            {
                request.certificateHandler = new BypassCertificate();
                yield return request.SendWebRequest();
                if (request.result == UnityWebRequest.Result.Success)
                {
                    var tex = DownloadHandlerTexture.GetContent(request);
                    _profileIcon.texture = tex;
                    // Center-crop non-square images using uvRect so they aren't stretched
                    if (tex != null && tex.width != tex.height)
                    {
                        if (tex.width > tex.height)
                        {
                            float u = (float)tex.height / tex.width;
                            _profileIcon.uvRect = new Rect((1f - u) / 2f, 0f, u, 1f);
                        }
                        else
                        {
                            float v = (float)tex.width / tex.height;
                            _profileIcon.uvRect = new Rect(0f, (1f - v) / 2f, 1f, v);
                        }
                    }
                    else
                    {
                        _profileIcon.uvRect = new Rect(0f, 0f, 1f, 1f);
                    }
                    _profileIcon.color = Color.white;
                }
            }
        }

        private static Texture2D _sbglLogoCache;
        private const string SBGL_LOGO_URL = "https://liquipedia.net/commons/images/1/19/Super_Battle_Golf_League_allmode.png";

        /// <summary>
        /// Looks up the player's country from player_public_flag. The view returns no row
        /// for players who keep their region private, which falls through to the SBGL logo.
        /// </summary>
        IEnumerator FetchFlag(string displayName)
        {
            JToken row = null;
            if (!string.IsNullOrWhiteSpace(displayName))
            {
                string authToken = UnifiedPlugin.GetCurrentAuthToken();
                string url = $"{UnifiedPlugin.GetCurrentBaseApi()}/player_public_flag?display_name=ilike.{UnityWebRequest.EscapeURL(displayName)}";
                using (UnityWebRequest r = UnityWebRequest.Get(url))
                {
                    r.SetRequestHeader("apikey", authToken);
                    r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                    r.certificateHandler = new BypassCertificate();
                    yield return r.SendWebRequest();
                    if (r.result == UnityWebRequest.Result.Success)
                    {
                        try
                        {
                            // ilike treats _ and % as wildcards; keep only the exact case-insensitive match
                            row = JArray.Parse(r.downloadHandler.text).FirstOrDefault(x =>
                                string.Equals(x["display_name"]?.ToString(), displayName, StringComparison.OrdinalIgnoreCase));
                        }
                        catch { row = null; }
                    }
                }
            }
            ResolveAndShowFlag(row);
        }

        private void ResolveAndShowFlag(JToken flagRow)
        {
            string country = NormalizeFlagCode(flagRow?["country"]?.ToString());
            if (!string.IsNullOrEmpty(country))
                StartCoroutine(DownloadFlagWithFallback(country, null));
            else
                StartCoroutine(ShowSbglLogoCoroutine());
        }

        private string NormalizeFlagCode(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string code = raw.Trim().ToLower();
            if (code == "uk") code = "gb";
            return code.Length >= 2 ? code : null;
        }

        IEnumerator DownloadFlagWithFallback(string primaryCode, string fallbackCode)
        {
            using (UnityWebRequest req = UnityWebRequestTexture.GetTexture($"https://flagcdn.com/48x36/{primaryCode}.png"))
            {
                req.timeout = 5;
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success && _flagIcon != null)
                {
                    SetFlagTexture(DownloadHandlerTexture.GetContent(req));
                    yield break;
                }
            }
            if (!string.IsNullOrEmpty(fallbackCode))
                StartCoroutine(DownloadFlagWithFallback(fallbackCode, null));
            else
                StartCoroutine(ShowSbglLogoCoroutine());
        }

        void SetFlagTexture(Texture2D tex)
        {
            if (_flagIcon == null || tex == null) return;
            _flagIcon.texture = tex;
            if (tex.width != tex.height)
            {
                if (tex.width > tex.height)
                {
                    float u = (float)tex.height / tex.width;
                    _flagIcon.uvRect = new Rect((1f - u) / 2f, 0f, u, 1f);
                }
                else
                {
                    float v = (float)tex.width / tex.height;
                    _flagIcon.uvRect = new Rect(0f, (1f - v) / 2f, 1f, v);
                }
            }
            else
            {
                _flagIcon.uvRect = new Rect(0f, 0f, 1f, 1f);
            }
            _flagIcon.color = Color.white;
        }

        IEnumerator ShowSbglLogoCoroutine()
        {
            if (_sbglLogoCache != null)
            {
                if (_flagIcon != null) SetFlagTexture(_sbglLogoCache);
                yield break;
            }
            using (UnityWebRequest req = UnityWebRequestTexture.GetTexture(SBGL_LOGO_URL))
            {
                req.timeout = 10;
                yield return req.SendWebRequest();
                if (req.result == UnityWebRequest.Result.Success && _flagIcon != null)
                {
                    _sbglLogoCache = DownloadHandlerTexture.GetContent(req);
                    SetFlagTexture(_sbglLogoCache);
                }
            }
        }

        private string GetSpectatedPlayerName()
        {
            try
            {
                var spectator = GameManager.LocalPlayerAsSpectator;
                if (spectator == null) return "";
                var target = spectator.TargetPlayer;
                if (target == null) return "";
                return target.GetComponent<PlayerId>()?.PlayerName ?? "";
            }
            catch { return ""; }
        }

        IEnumerator FetchPlayerDataByName(string displayName)
        {
            // Clear up front so the previous player's tag can't linger while this one resolves
            _clanTag = "";
            string authToken = UnifiedPlugin.GetCurrentAuthToken();
            // ilike, not eq: in-game names differ in case from the registered display_name
            // (e.g. "JaBoB" in game vs "JaBob" on the site), and eq is case-sensitive so the
            // card would fall through to "Not Registered" while the scoreboard resolved fine.
            string url = $"{UnifiedPlugin.GetCurrentPlayerApi()}?display_name=ilike.{UnityWebRequest.EscapeURL(displayName)}";
            using (UnityWebRequest r = UnityWebRequest.Get(url))
            {
                r.SetRequestHeader("apikey", authToken);
                r.SetRequestHeader("Authorization", $"Bearer {authToken}");
                r.certificateHandler = new BypassCertificate();
                yield return r.SendWebRequest();
                if (r.result == UnityWebRequest.Result.Success)
                {
                    try
                    {
                        var ja = JArray.Parse(r.downloadHandler.text);

                        // ilike treats _ and % as wildcards, so a name containing them can match
                        // the wrong player. Keep only an exact case-insensitive match.
                        var exact = ja.FirstOrDefault(row =>
                            string.Equals(row["display_name"]?.ToString(), displayName, StringComparison.OrdinalIgnoreCase));
                        if (exact != null) ja = new JArray(exact);

                        if (ja.Count == 0)
                        {
                            // Player not found in SBGL database — show name only
                            _activeUsername = displayName;
                            _playerMMR = "---"; _playerRank = "---"; _winRate = "---";
                            _matches = "---"; _top3s = "---"; _avgScore = "---";
                            _lastChange = "0"; _syncStatus = "Not Registered";
                            UpdateUIReport();
                            yield break;
                        }
                        var p = ja[0];
                        _activeUsername = p["display_name"]?.ToString() ?? displayName;
                        _playerMMR     = p["current_mmr"]?.ToString() ?? "0";
                        _playerPeak    = p["highest_mmr_ever"]?.ToString() ?? "0";
                        _matches       = p["matches_played"]?.ToString() ?? "0";
                        _lastChange    = p["latest_mmr_change"]?.ToString() ?? "0";
                        _top3s         = p["top_3_finishes"]?.ToString() ?? "0";
                        float.TryParse(p["average_score_vs_par"]?.ToString() ?? "0", out float avg);
                        _avgScore = avg.ToString("F1");
                        float w = 0, t = 0;
                        float.TryParse(p["wins"]?.ToString(), out w);
                        float.TryParse(p["matches_played"]?.ToString(), out t);
                        _winRate = t > 0 ? $"{(w / t * 100):F0}%" : "0%";

                        string foundId = p["id"]?.ToString() ?? "";
                        if (!string.IsNullOrEmpty(foundId))
                        {
                            StartCoroutine(FetchLeaderboardRank(foundId));
                            StartCoroutine(FetchClanTag(foundId));
                        }

                        if (p["profile_pic_url"] != null && !string.IsNullOrEmpty(p["profile_pic_url"].ToString()))
                            StartCoroutine(DownloadProfilePic(p["profile_pic_url"].ToString()));

                        StartCoroutine(FetchFlag(_activeUsername));

                        _syncStatus = "Spectating";
                        UpdateUIReport();
                    }
                    catch { _activeUsername = displayName; UpdateUIReport(); }
                }
                else { _activeUsername = displayName; UpdateUIReport(); }
            }
        }

        IEnumerator CheckPluginsRoutine()
        {
            yield return FetchManifestRoutine();

            if (Time.realtimeSinceStartup >= _nextReleaseCheckTime)
            {
                _nextReleaseCheckTime = Time.realtimeSinceStartup + RELEASE_CHECK_INTERVAL;
                yield return CheckLatestReleaseRoutine();
            }
        }

        /// <summary>
        /// Fetches the approved-mods list. A response only replaces the list we hold if it is
        /// a usable manifest that pins a hash for this mod. A garbage, truncated or permissive
        /// (unpinned) response is rejected instead of quietly switching checking off. If we end
        /// up holding no valid list, checking fails closed and the fetch is retried every
        /// MANIFEST_RETRY_INTERVAL seconds instead of waiting for the next full sync.
        /// </summary>
        IEnumerator FetchManifestRoutine()
        {
            if (_manifestFetchInFlight) yield break;
            _manifestFetchInFlight = true;
            string failure = null;

            string url = ALLOWED_MODS_URL + "?t=" + DateTime.Now.Ticks;
            using (UnityWebRequest w = UnityWebRequest.Get(url))
            {
                w.timeout = MANIFEST_FETCH_TIMEOUT;
                yield return w.SendWebRequest();
                if (w.result != UnityWebRequest.Result.Success)
                {
                    failure = $"request failed: {w.error}";
                }
                else
                {
                    var parsed = AllowedModsSnapshot.Parse(w.downloadHandler.text);
                    var ownHashes = parsed.GetAllowedHashes(UNIFIED_MOD_GUID);
                    if (parsed.Count == 0)
                        failure = "response was empty or not a valid manifest";
                    else if (ownHashes == null || ownHashes.Count == 0)
                        failure = "response pins no hash for SBGL Unified Mod (rejected as permissive)";
                    else
                        _allowedModsSnapshot = parsed;
                }
            }
            _manifestFetchInFlight = false;

            var previous = _manifestState;
            if (failure == null)
            {
                _manifestState = ManifestState.Loaded;
                _manifestFailureReason = "";
            }
            else
            {
                // A failed refresh keeps the last good list; only having no list fails closed.
                _manifestState = _allowedModsSnapshot.Count > 0 ? ManifestState.Loaded : ManifestState.Unavailable;
                _manifestFailureReason = failure;
                _nextManifestRetryTime = Time.realtimeSinceStartup + MANIFEST_RETRY_INTERVAL;
                if (_manifestState == ManifestState.Unavailable)
                    UnityEngine.Debug.LogError($"[SBGL-CompPluginCheck] Approved-mods list unavailable ({failure}). Compliance checking is failing closed: nobody is shown as compliant. Retrying in {MANIFEST_RETRY_INTERVAL:0}s.");
                else
                    UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Approved-mods refresh failed ({failure}); keeping the list already loaded.");
            }

            if (previous != ManifestState.Loaded && _manifestState == ManifestState.Loaded)
                RecheckStoredReports();
        }

        /// <summary>Re-checks every peer's last report against the manifest we now hold.</summary>
        private void RecheckStoredReports()
        {
            foreach (var status in _playerComplianceStatus.Values.ToList())
            {
                if (status == null || string.IsNullOrEmpty(status.LastVerifiablePayload)) continue;
                ApplyVerifiableReport(status, status.LastVerifiablePayload);
            }
        }

        /// <summary>
        /// Reads the newest published version and its publish time from Thunderstore. Only
        /// used for the wording of update notices; compliance itself still comes from the
        /// approved-mods manifest.
        /// </summary>
        IEnumerator CheckLatestReleaseRoutine()
        {
            using (UnityWebRequest w = UnityWebRequest.Get(THUNDERSTORE_PACKAGE_URL))
            {
                w.timeout = 10;
                yield return w.SendWebRequest();
                if (w.result != UnityWebRequest.Result.Success) yield break;

                try
                {
                    var latest = JObject.Parse(w.downloadHandler.text)["latest"];
                    if (System.Version.TryParse((string)latest?["version_number"], out var version))
                        _latestPublishedVersion = version;
                    if (DateTime.TryParse((string)latest?["date_created"], System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var published))
                        _latestPublishedUtc = published;
                }
                catch (Exception ex)
                {
                    UnityEngine.Debug.LogWarning($"[SBGL-CompPluginCheck] Could not read the latest release from Thunderstore: {ex.Message}");
                }
            }
        }

        private enum UnifiedVersionState
        {
            Unknown,          // no manifest version to compare against
            Current,          // matches the approved version
            Outdated,         // older than the approved version: must update
            AwaitingApproval  // the newest Thunderstore release, not yet on the approved list
        }

        private static System.Version OwnUnifiedVersion => UnifiedPlugin.Instance?.Info.Metadata.Version ?? new System.Version(0, 0, 0);

        /// <summary>
        /// Where a reported Unified Mod version stands against the approved list. This only
        /// explains a failed hash check; it never makes a build pass. A version string is
        /// self-reported, so "outdated" can be claimed by a modified client too - it is still
        /// non-compliant, only described differently.
        /// </summary>
        /// <param name="trustNewerVersion">
        /// True for our own copy: the version is read from our own plugin, not claimed by a
        /// peer, so a newer-than-approved build is simply waiting for approval. This covers the
        /// window between a Thunderstore upload and the approved-list update, even before
        /// Thunderstore's listing refreshes or when it can't be reached.
        /// </param>
        private UnifiedVersionState GetUnifiedVersionState(System.Version version, bool trustNewerVersion = false)
        {
            var approved = _allowedModsSnapshot.GetApprovedVersion(UNIFIED_MOD_GUID);
            if (approved == null || version == null) return UnifiedVersionState.Unknown;
            if (version < approved) return UnifiedVersionState.Outdated;
            if (version == approved) return UnifiedVersionState.Current;
            // A peer's newer version is only believable if Thunderstore has actually published it.
            return trustNewerVersion || (_latestPublishedVersion != null && version == _latestPublishedVersion)
                ? UnifiedVersionState.AwaitingApproval
                : UnifiedVersionState.Unknown;
        }

        private float _lastPeerTriggeredReleaseCheck = -1000f;
        private const float PEER_RELEASE_CHECK_COOLDOWN = 120f;

        /// <summary>
        /// A peer reported a Unified Mod newer than both the approved list and the release we
        /// last saw - most likely one just uploaded. Re-check Thunderstore now rather than
        /// waiting up to RELEASE_CHECK_INTERVAL, so they read as "awaiting approval" quickly.
        /// </summary>
        private void RefreshReleaseIfPeerIsAhead(System.Version peerVersion)
        {
            var approved = _allowedModsSnapshot.GetApprovedVersion(UNIFIED_MOD_GUID);
            if (approved == null || peerVersion <= approved) return;
            if (_latestPublishedVersion != null && peerVersion <= _latestPublishedVersion) return;
            if (Time.realtimeSinceStartup - _lastPeerTriggeredReleaseCheck < PEER_RELEASE_CHECK_COOLDOWN) return;

            _lastPeerTriggeredReleaseCheck = Time.realtimeSinceStartup;
            _nextReleaseCheckTime = Time.realtimeSinceStartup + RELEASE_CHECK_INTERVAL;
            StartCoroutine(CheckLatestReleaseRoutine());
        }

        /// <summary>"Oct 1, 3:18 PM (2 days ago)" in the player's local time, or "" if unknown.</summary>
        private static string DescribeReleaseTime(DateTime? publishedUtc)
        {
            if (publishedUtc == null) return "";
            var local = publishedUtc.Value.ToLocalTime();
            var age = DateTime.UtcNow - publishedUtc.Value;
            string ago = age.TotalMinutes < 60 ? $"{Math.Max(1, (int)age.TotalMinutes)} min ago"
                       : age.TotalHours < 24  ? $"{(int)age.TotalHours} hours ago"
                       : $"{(int)age.TotalDays} days ago";
            return $"{local:MMM d, h:mm tt} ({ago})";
        }

        /// <summary>"in 2 hours" / "in 25 min" until the given UTC time.</summary>
        private static string DescribeTimeLeft(DateTime deadlineUtc)
        {
            var left = deadlineUtc - DateTime.UtcNow;
            if (left.TotalMinutes < 60) return $"in {Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))} min";
            if (left.TotalHours < 48) return $"in {(int)left.TotalHours} hours";
            return $"in {(int)left.TotalDays} days";
        }

        /// <summary>Release time for the approved version, when Thunderstore's latest is that version.</summary>
        private string DescribeApprovedReleaseTime()
        {
            var approved = _allowedModsSnapshot.GetApprovedVersion(UNIFIED_MOD_GUID);
            return approved != null && approved == _latestPublishedVersion ? DescribeReleaseTime(_latestPublishedUtc) : "";
        }

        private void UpdateUIReport()
        {
            var localPluginScan = BuildLocalPluginScanResult();
            RefreshSelfComplianceEntry(localPluginScan);

            float.TryParse(_playerMMR, out float mmrValue);
            float.TryParse(_lastChange, out float delta);
            string rankName  = SBGL.UnifiedMod.Core.Season2RuleSet.GetRankName(mmrValue);
            string rankColor = SBGL.UnifiedMod.Core.Season2RuleSet.GetRankColor(mmrValue);

            if (_cardNameText != null)
            {
                // The name keeps its real casing; only the clan tag is uppercased.
                // Rich text is disabled on this field (so display names can't inject markup),
                // so the tag is plain text rather than coloured.
                string cardName = _activeUsername ?? "---";
                if (!string.IsNullOrWhiteSpace(_clanTag))
                    cardName = $"[{_clanTag.ToUpper()}] {cardName}";
                _cardNameText.text = cardName;
            }

            if (_cardMMRText != null)
            {
                string deltaColor = delta >= 0 ? "#55FF55" : "#FF5555";
                string deltaStr   = $"({(delta >= 0 ? "+" : "")}{_lastChange})";
                _cardMMRText.text = $"<color={rankColor}><b>{_playerMMR} MMR</b>  {rankName}</color>  <color={deltaColor}><size=10>{deltaStr}</size></color>";
            }

            if (_rankColorStripImage != null && ColorUtility.TryParseHtmlString(rankColor, out Color sc))
                _rankColorStripImage.color = new Color(sc.r, sc.g, sc.b, 1f);

            if (_cardRankText != null)
                _cardRankText.text = $"<color=#88CC88>#{_playerRank}</color> / {_totalPlayers}  ·  <color=#FFA500>{_winRate}</color> Win Rate";

            if (_cardSecondaryText != null)
                _cardSecondaryText.text = $"<color=#CC88FF>{_avgScore}</color> Par  ·  <color=#FFFFFF>{_matches}</color> Matches  ·  <color=#00FF00>{_top3s}</color> Top 3s";

            if (_cardSyncText != null)
                _cardSyncText.text = $"Sync: {_lastSyncTime}  |  {_syncStatus}";

            UpdateDebugWindow(localPluginScan);

            if (_illegalWarningText != null && IsManifestUnavailable && !localPluginScan.HasIllegalMods)
            {
                _illegalWarningText.gameObject.SetActive(true);
                _illegalWarningText.text = "COMPLIANCE CHECK UNAVAILABLE\n<size=18>Couldn't load the approved mods list, so your install can't be verified. Retrying...</size>";
            }
            else if (_illegalWarningText != null)
            {
                _illegalWarningText.gameObject.SetActive(localPluginScan.HasIllegalMods);

                // Name what failed. The banner used to say only "ILLEGAL MODS DETECTED",
                // leaving the player to guess which mod to remove.
                var offenders = localPluginScan.TamperedModNames
                    .Concat(localPluginScan.UnapprovedModNames)
                    .ToList();
                _illegalWarningText.text = offenders.Count > 0
                    ? "ILLEGAL MODS DETECTED\n<size=18>" + string.Join(", ", offenders) + "</size>"
                    : "ILLEGAL MODS DETECTED";
            }
            if (_missingWarningText != null)
            {
                string scene = SceneManager.GetActiveScene().name;
                bool isRange = scene.Contains("Driving") || scene.Contains("Range");
                _missingWarningText.gameObject.SetActive(localPluginScan.MissingModNames.Count > 0 && isRange);
                if (_missingWarningText.gameObject.activeSelf) _missingWarningText.text = "<color=yellow>MISSING MODS:</color>\n<size=18>" + string.Join(", ", localPluginScan.MissingModNames) + "</size>";
            }

            UpdateOwnUpdateNotice(localPluginScan);

            UpdateNonCompliantPlayersBanner();
        }

        /// <summary>
        /// Tells the player when their Unified Mod is out of date and when the update came out.
        /// A required update (red) shows everywhere, since the player is already flagged. The
        /// yellow heads-ups - grace deadline, awaiting approval, update available - only show
        /// on the Driving Range, never in a match.
        /// </summary>
        private void UpdateOwnUpdateNotice(LocalPluginScanResult scan)
        {
            if (_updateNoticeText == null) return;

            var own = OwnUnifiedVersion;
            var approved = _allowedModsSnapshot.GetApprovedVersion(UNIFIED_MOD_GUID);
            string scene = SceneManager.GetActiveScene().name;
            bool isRange = scene.Contains("Driving") || scene.Contains("Range");
            string text = null;

            var deadline = _allowedModsSnapshot.GetHashExpiryUtc(GetOwnUnifiedModSha256());

            bool inGracePeriod = deadline != null && DateTime.UtcNow <= deadline.Value && approved != null && own < approved;

            if (!isRange && (inGracePeriod || scan.OwnUnifiedVersionState != UnifiedVersionState.Outdated))
            {
                // Off the Driving Range only the red non-compliant banner (Outdated, below) is shown.
            }
            else if (inGracePeriod)
            {
                // Still accepted, but only until the grace period ends.
                string released = DescribeApprovedReleaseTime();
                _updateNoticeText.color = Color.yellow;
                _updateNoticeText.fontStyle = FontStyles.Bold;
                _updateNoticeText.fontSize = 22;
                text = $"UPDATE REQUIRED BY {deadline.Value.ToLocalTime():MMM d, h:mm tt} ({DescribeTimeLeft(deadline.Value)})\n<size=16>"
                     + $"SBGL Unified Mod {approved} "
                     + (released.Length > 0 ? $"was released {released}" : "is on its way to Thunderstore - check your mod manager shortly")
                     + $". After the deadline, {own} is non-compliant.</size>";
            }
            else if (scan.OwnUnifiedVersionState == UnifiedVersionState.Outdated)
            {
                string released = DescribeApprovedReleaseTime();
                _updateNoticeText.color = Color.red;
                _updateNoticeText.fontStyle = FontStyles.Bold;
                _updateNoticeText.fontSize = 28;
                text = "NON-COMPLIANT: SBGL UNIFIED MOD OUT OF DATE\n<size=18>"
                     + $"You have {own}. Version {approved} is required"
                     + (released.Length > 0 ? $" (released {released})" : "")
                     + ". Update through your mod manager.</size>";
            }
            else if (scan.OwnUnifiedVersionState == UnifiedVersionState.AwaitingApproval)
            {
                _updateNoticeText.color = Color.yellow;
                _updateNoticeText.fontStyle = FontStyles.Normal;
                _updateNoticeText.fontSize = 18;
                text = $"SBGL Unified Mod {own} is waiting for league approval.\n<size=16>You are non-compliant until it is approved.</size>";
            }
            else if (_latestPublishedVersion != null && _latestPublishedVersion > own
                     && (approved == null || _latestPublishedVersion > approved))
            {
                _updateNoticeText.color = Color.yellow;
                _updateNoticeText.fontStyle = FontStyles.Normal;
                _updateNoticeText.fontSize = 18;
                string released = DescribeReleaseTime(_latestPublishedUtc);
                text = $"UPDATE AVAILABLE: SBGL Unified Mod {_latestPublishedVersion}"
                     + (released.Length > 0 ? $" - released {released}" : "")
                     + "\n<size=16>Once it is approved, older versions are non-compliant. Update before your next league match.</size>";
            }

            _updateNoticeText.gameObject.SetActive(text != null);
            if (text != null) _updateNoticeText.text = text;
        }

        /// <summary>
        /// Failing only because of an old Unified Mod release - nothing else wrong. They are
        /// non-compliant like anyone else; the banner adds the reason so they know to update.
        /// </summary>
        private static bool IsOnlyOutdated(PlayerComplianceStatus s)
        {
            return s != null && !s.TimedOut && !s.HasMelonLoader && !s.SelfReportedIllegal
                && s.UnifiedVersionState == UnifiedVersionState.Outdated
                && s.FailedPlugins.Count == 1;
        }

        /// <summary>
        /// A player has failed the check outright. Shared by the compliance panel and the
        /// on-screen banner so the two can never disagree about who is flagged.
        /// Players still inside the reporting window are not yet a verdict.
        /// </summary>
        private static bool IsNonCompliant(PlayerComplianceStatus s)
        {
            if (s == null) return false;
            if (s.TimedOut) return true;
            if (!s.HasReportedMods) return false;
            return s.CannotVerify || !s.IsCompliant || s.HasMelonLoader || s.FailedPlugins.Count > 0 || s.SelfReportedIllegal;
        }

        private void UpdateNonCompliantPlayersBanner()
        {
            if (_nonCompliantPlayersText == null) return;

            // Without the list every player is unchecked. Say that once rather than naming
            // the whole lobby as cheating; the panel still marks each of them red.
            if (IsManifestUnavailable)
            {
                _nonCompliantPlayersText.text = "CAN'T VERIFY PLAYERS\n<size=18>The approved mods list didn't load, so nobody in this lobby can be checked. Retrying...</size>";
                _nonCompliantPlayersText.gameObject.SetActive(true);
                return;
            }

            var names = new List<string>();
            bool anyOutdated = false;
            foreach (var kvp in _playerComplianceStatus)
            {
                if (!IsNonCompliant(kvp.Value)) continue;
                string name = _playerDisplayNames.TryGetValue(kvp.Key, out string dn) && !string.IsNullOrWhiteSpace(dn)
                    ? dn
                    : kvp.Key.ToString();
                if (IsOnlyOutdated(kvp.Value))
                {
                    name += " (outdated mod)";
                    anyOutdated = true;
                }
                names.Add(name);
            }

            if (names.Count == 0)
            {
                _nonCompliantPlayersText.gameObject.SetActive(false);
                return;
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            string text = names.Count == 1
                ? $"{names[0]} is non compliant!"
                : $"{string.Join(", ", names.ToArray())} are non compliant!";
            if (anyOutdated)
            {
                var approved = _allowedModsSnapshot.GetApprovedVersion(UNIFIED_MOD_GUID);
                text += $"\n<size=18>Outdated mods must update to SBGL Unified Mod {approved}</size>";
            }
            _nonCompliantPlayersText.text = text;
            _nonCompliantPlayersText.gameObject.SetActive(true);
        }
        
        private void UpdateDebugWindow(LocalPluginScanResult localPluginScan)
        {
            if (_debugWindowText == null || _debugWindowObj == null) return;
            
            if (ConfigShowDebugWindow)
            {
                StringBuilder debugSb = new StringBuilder();
                debugSb.AppendLine("--- DEBUG INFORMATION ---");
                debugSb.AppendLine($"Config Show Debug: {ConfigShowDebugWindow}");
                debugSb.AppendLine($"Remote Players Count: {_remotePlayerMods.Count}");
                debugSb.AppendLine($"Allowed Mods Count: {_allowedModsSnapshot.Count}");
                debugSb.AppendLine($"Hash Enforcement: {(_allowedModsSnapshot.HasHashConstraints ? "ON" : "OFF (legacy)")}");
                debugSb.AppendLine($"Missing Mods Count: {localPluginScan.MissingModNames.Count}");
                debugSb.AppendLine($"Tampered Mods Count: {localPluginScan.TamperedModNames.Count}");
                debugSb.AppendLine($"Suspicious Runtime Assemblies: {localPluginScan.SuspiciousRuntimeAssemblies.Count}");
                debugSb.AppendLine($"Any Illegal Mods: {localPluginScan.HasIllegalMods}");
                debugSb.AppendLine($"Sync Status: {_syncStatus}");
                debugSb.AppendLine($"Last Sync Time: {_lastSyncTime}");
                debugSb.AppendLine($"Player ID: {ConfigPlayerId}");
                debugSb.AppendLine($"Resolved ID: {ResolvedID}");
                if (localPluginScan.TamperedModNames.Count > 0)
                {
                    debugSb.AppendLine("--- HASH MISMATCH (TAMPERED) ---");
                    foreach (var modName in localPluginScan.TamperedModNames)
                        debugSb.AppendLine(modName);
                }
                if (localPluginScan.SuspiciousRuntimeAssemblies.Count > 0)
                {
                    debugSb.AppendLine("--- SUSPICIOUS RUNTIME ASSEMBLIES ---");
                    foreach (var assemblyPath in localPluginScan.SuspiciousRuntimeAssemblies)
                    {
                        debugSb.AppendLine(assemblyPath);
                    }
                }
                if (localPluginScan.UnapprovedModNames.Count > 0)
                {
                    debugSb.AppendLine("--- NOT ON APPROVED LIST ---");
                    foreach (var modName in localPluginScan.UnapprovedModNames)
                        debugSb.AppendLine(modName);
                }
                debugSb.AppendLine("--- REMOTE PLAYERS ---");
                
                foreach (var player in _remotePlayerMods)
                {
                    debugSb.AppendLine($"Player {player.Key}: {player.Value}");
                }
                
                _debugWindowText.text = debugSb.ToString();
                _debugWindowObj.SetActive(true);
            }
            else
            {
                _debugWindowObj.SetActive(false);
            }
        }

        private void CreateUI()
        {
            _canvasObj = new GameObject("SBG_Canvas");
            Canvas c = _canvasObj.AddComponent<Canvas>(); c.renderMode = RenderMode.ScreenSpaceOverlay; c.sortingOrder = 99999;

            // Card background — anchored bottom-left, auto-sized to content
            _bgObj = new GameObject("BG"); _bgObj.transform.SetParent(_canvasObj.transform, false);
            _bgImage = _bgObj.AddComponent<Image>(); _bgImage.color = new Color(0.04f, 0.06f, 0.08f, ConfigAlpha);
            _bgRect = _bgObj.GetComponent<RectTransform>();
            _bgRect.anchorMin = _bgRect.anchorMax = new Vector2(0.5f, 0f); // bottom-center anchor
            _bgRect.pivot = new Vector2(0.5f, 0f);
            ContentSizeFitter bgFit = _bgObj.AddComponent<ContentSizeFitter>();
            bgFit.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
            bgFit.verticalFit   = ContentSizeFitter.FitMode.PreferredSize;
            HorizontalLayoutGroup hlg = _bgObj.AddComponent<HorizontalLayoutGroup>();
            hlg.padding = new RectOffset(14, 12, 10, 10); hlg.spacing = 10;
            hlg.childAlignment = TextAnchor.MiddleLeft;
            hlg.childForceExpandWidth = false; hlg.childForceExpandHeight = false;
            hlg.childControlWidth = true;     hlg.childControlHeight = true;

            // Rank tier color left strip (absolute, bypasses layout)
            var stripObj = new GameObject("Strip"); stripObj.transform.SetParent(_bgObj.transform, false);
            _rankColorStripImage = stripObj.AddComponent<Image>(); _rankColorStripImage.color = new Color(0.5f, 0.5f, 0.5f, 1f);
            RectTransform stripRt = stripObj.GetComponent<RectTransform>();
            stripRt.anchorMin = Vector2.zero; stripRt.anchorMax = new Vector2(0, 1);
            stripRt.pivot = Vector2.zero; stripRt.anchoredPosition = Vector2.zero; stripRt.sizeDelta = new Vector2(4, 0);
            stripObj.AddComponent<LayoutElement>().ignoreLayout = true;

            // Avatar circle — always visible; grey placeholder shows until texture loads
            _profilePicContainer = new GameObject("PicContainer"); _profilePicContainer.transform.SetParent(_bgObj.transform, false);
            _profilePicContainer.AddComponent<RectMask2D>();
            LayoutElement picLE = _profilePicContainer.AddComponent<LayoutElement>();
            picLE.preferredWidth = 52; picLE.preferredHeight = 52; picLE.flexibleWidth = 0; picLE.flexibleHeight = 0;

            var placeholder = new GameObject("PH").AddComponent<Image>();
            placeholder.transform.SetParent(_profilePicContainer.transform, false);
            placeholder.color = new Color(0.22f, 0.25f, 0.28f, 1f);
            placeholder.rectTransform.anchorMin = Vector2.zero; placeholder.rectTransform.anchorMax = Vector2.one; placeholder.rectTransform.sizeDelta = Vector2.zero;

            _profileIcon = new GameObject("I").AddComponent<RawImage>(); _profileIcon.transform.SetParent(_profilePicContainer.transform, false);
            _profileIcon.rectTransform.anchorMin = Vector2.zero; _profileIcon.rectTransform.anchorMax = Vector2.one; _profileIcon.rectTransform.sizeDelta = Vector2.zero;
            _profileIcon.color = new Color(1, 1, 1, 0); // transparent until avatar loads

            // Stats section — stacked vertically to the right of avatar
            var statsSection = new GameObject("Stats"); statsSection.transform.SetParent(_bgObj.transform, false);
            statsSection.AddComponent<LayoutElement>().preferredWidth = 230;
            VerticalLayoutGroup vStats = statsSection.AddComponent<VerticalLayoutGroup>();
            vStats.spacing = 2; vStats.childAlignment = TextAnchor.UpperLeft;
            vStats.childForceExpandWidth = true; vStats.childForceExpandHeight = false;
            vStats.childControlWidth = true;    vStats.childControlHeight = true;
            statsSection.AddComponent<ContentSizeFitter>().verticalFit = ContentSizeFitter.FitMode.PreferredSize;

            _cardNameText      = MakeCardTMP(statsSection.transform, 17, FontStyles.Bold,   Color.white,                        richText: false);
            _cardMMRText       = MakeCardTMP(statsSection.transform, 13, FontStyles.Normal, Color.white,                        richText: true);
            _cardRankText      = MakeCardTMP(statsSection.transform, 11, FontStyles.Normal, new Color(0.65f, 0.65f, 0.7f),      richText: true);
            _cardSecondaryText = MakeCardTMP(statsSection.transform, 11, FontStyles.Normal, new Color(0.65f, 0.65f, 0.7f),      richText: true);
            _cardSyncText      = MakeCardTMP(statsSection.transform,  9, FontStyles.Normal, new Color(0.40f, 0.40f, 0.45f),     richText: false);

            // Flag image — right of stats section, hidden until a flag is downloaded
            _flagContainer = new GameObject("Flag"); _flagContainer.transform.SetParent(_bgObj.transform, false);
            LayoutElement flagLE = _flagContainer.AddComponent<LayoutElement>();
            flagLE.preferredWidth = 52; flagLE.preferredHeight = 52; flagLE.flexibleWidth = 0; flagLE.flexibleHeight = 0;
            _flagIcon = new GameObject("FlagImg").AddComponent<RawImage>(); _flagIcon.transform.SetParent(_flagContainer.transform, false);
            _flagIcon.rectTransform.anchorMin = Vector2.zero; _flagIcon.rectTransform.anchorMax = Vector2.one; _flagIcon.rectTransform.sizeDelta = Vector2.zero;
            _flagIcon.color = new Color(1, 1, 1, 0); // transparent until loaded

            // Warning overlay — screen bottom-center (unchanged)
            _warnContainer = new GameObject("WarnContainer"); _warnContainer.transform.SetParent(_canvasObj.transform, false);
            _warnRect = _warnContainer.AddComponent<RectTransform>();
            _warnRect.anchorMin = _warnRect.anchorMax = new Vector2(0.5f, 0); _warnRect.pivot = new Vector2(0.5f, 0);
            _warnRect.anchoredPosition = new Vector2(0, 15); _warnRect.sizeDelta = new Vector2(1000, 200);
            VerticalLayoutGroup warnVlg = _warnContainer.AddComponent<VerticalLayoutGroup>(); warnVlg.childAlignment = TextAnchor.LowerCenter;
            warnVlg.spacing = 4;

            _illegalWarningText = new GameObject("RT").AddComponent<TextMeshProUGUI>(); _illegalWarningText.transform.SetParent(_warnContainer.transform, false);
            _illegalWarningText.text = "ILLEGAL MODS DETECTED"; _illegalWarningText.color = Color.red; _illegalWarningText.fontSize = 32;
            _illegalWarningText.alignment = TextAlignmentOptions.Center; _illegalWarningText.fontStyle = FontStyles.Bold; _illegalWarningText.gameObject.SetActive(false);

            // Our own update status: required (outdated), awaiting approval, or available.
            _updateNoticeText = new GameObject("UP").AddComponent<TextMeshProUGUI>(); _updateNoticeText.transform.SetParent(_warnContainer.transform, false);
            _updateNoticeText.fontSize = 18; _updateNoticeText.alignment = TextAlignmentOptions.Center;
            _updateNoticeText.gameObject.SetActive(false);

            // Names the non-compliant players in the lobby. Every client evaluates the
            // lobby independently, so this appears for everyone rather than only staff.
            // Created before the missing-mods line so it sits directly under the banner.
            _nonCompliantPlayersText = new GameObject("NC").AddComponent<TextMeshProUGUI>(); _nonCompliantPlayersText.transform.SetParent(_warnContainer.transform, false);
            _nonCompliantPlayersText.color = Color.red; _nonCompliantPlayersText.fontSize = 24;
            _nonCompliantPlayersText.alignment = TextAlignmentOptions.Center; _nonCompliantPlayersText.fontStyle = FontStyles.Bold;
            _nonCompliantPlayersText.gameObject.SetActive(false);

            _missingWarningText = new GameObject("YT").AddComponent<TextMeshProUGUI>(); _missingWarningText.transform.SetParent(_warnContainer.transform, false);
            _missingWarningText.color = Color.yellow; _missingWarningText.fontSize = 18;
            _missingWarningText.alignment = TextAlignmentOptions.Center; _missingWarningText.gameObject.SetActive(false);

            UnityEngine.Object.DontDestroyOnLoad(_canvasObj);
        }

        private TextMeshProUGUI MakeCardTMP(Transform parent, float fontSize, FontStyles style, Color color, bool richText)
        {
            var go = new GameObject("T"); go.transform.SetParent(parent, false);
            var tmp = go.AddComponent<TextMeshProUGUI>();
            tmp.fontSize = fontSize; tmp.fontStyle = style; tmp.color = color;
            tmp.richText = richText; tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = TextOverflowModes.Overflow;
            return tmp;
        }
    }

    [HarmonyPatch]
    public static class MenuTabsPatch
    {
        [HarmonyPostfix][HarmonyPatch(typeof(MenuTabs), "Awake")]
        public static void Postfix(MenuTabs __instance) { SBGLTabManager.Inject(__instance); }
    }

    public static class SBGLTabManager
    {
        private const string TAB_NAME = "SBGL";
        public static void Inject(MenuTabs menuTabs)
        {
            if (menuTabs == null) return;
            Transform optionsTab = menuTabs.transform.Find("Menu/Options Tab");
            GameObject existingPage = ((IEnumerable<GameObject>)menuTabs.tabs).FirstOrDefault(t => t.name == TAB_NAME);

            if (existingPage != null)
            {
                var children = new List<GameObject>();
                foreach (Transform child in existingPage.transform) children.Add(child.gameObject);
                children.ForEach(UnityEngine.Object.DestroyImmediate);
                PopulateSBGLPage(existingPage);
                return;
            }

            Transform controlsButton = optionsTab?.Find("Controls");
            GameObject controlsPage = ((IEnumerable<GameObject>)menuTabs.tabs).FirstOrDefault(t => t.name.Contains("Controls"));
            if (controlsButton != null && controlsPage != null)
            {
                optionsTab.GetComponent<HorizontalLayoutGroup>().spacing = -45f;
                foreach (Button item in menuTabs.tabButtons) item.transform.localScale = new Vector3(0.8f, 0.8f, 0.8f);
                GameObject buttonObj = UnityEngine.Object.Instantiate(controlsButton.gameObject, optionsTab);
                buttonObj.name = TAB_NAME; SetupButtonText(buttonObj, TAB_NAME);
                GameObject pageObj = UnityEngine.Object.Instantiate(controlsPage, controlsPage.transform.parent);
                pageObj.name = TAB_NAME;
                if (pageObj.GetComponent<ControlsRebind>()) UnityEngine.Object.DestroyImmediate(pageObj.GetComponent<ControlsRebind>());
                foreach (Transform child in pageObj.transform) UnityEngine.Object.DestroyImmediate(child.gameObject);
                PopulateSBGLPage(pageObj);
                menuTabs.tabButtons = menuTabs.tabButtons.Append(buttonObj.GetComponent<Button>()).ToArray();
                menuTabs.tabs = menuTabs.tabs.Append(pageObj).ToArray();
                menuTabs.textColors = menuTabs.textColors.Append(new Color(0.0f, 0.71f, 0.50f)).ToArray();
                int newIndex = menuTabs.tabs.Length - 1;
                buttonObj.GetComponent<Button>().onClick.RemoveAllListeners();
                buttonObj.GetComponent<Button>().onClick.AddListener(() => { menuTabs.SelectTab(newIndex); });
            }
        }

        private static void SetupButtonText(GameObject btn, string txt)
        {
            // Destroy any localization/text-setter components that would re-override the label.
            foreach (var comp in btn.GetComponentsInChildren<MonoBehaviour>())
            {
                if (comp == null) continue;
                string typeName = comp.GetType().Name;
                if (typeName.IndexOf("Localiz", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    typeName.IndexOf("Translat", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    UnityEngine.Object.DestroyImmediate(comp);
                }
            }
            foreach (var tmp in btn.GetComponentsInChildren<TextMeshProUGUI>())
                tmp.text = txt;
        }

        // Helper Method to generate Text cleanly
        private static GameObject CreateText(Transform parent, string text, Color color, int fontSize, int height)
        {
            GameObject obj = new GameObject("TextInfo", typeof(RectTransform));
            obj.transform.SetParent(parent, false);
            obj.GetComponent<RectTransform>().sizeDelta = new Vector2(600, height);
            TextMeshProUGUI tmp = obj.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.color = color;
            tmp.fontSize = fontSize;
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.richText = true;
            return obj;
        }

        // Helper Method to generate Buttons cleanly
        private static GameObject CreateButton(Transform parent, string text, Color color, int width, int height)
        {
            GameObject obj = new GameObject("SBGButton", typeof(RectTransform), typeof(Image), typeof(Button));
            obj.transform.SetParent(parent, false);
            obj.GetComponent<RectTransform>().sizeDelta = new Vector2(width, height);
            obj.GetComponent<Image>().color = color;

            GameObject txtObj = new GameObject("BtnText", typeof(RectTransform));
            txtObj.transform.SetParent(obj.transform, false);
            txtObj.GetComponent<RectTransform>().anchorMin = Vector2.zero;
            txtObj.GetComponent<RectTransform>().anchorMax = Vector2.one;
            txtObj.GetComponent<RectTransform>().sizeDelta = Vector2.zero;

            TextMeshProUGUI tmp = txtObj.AddComponent<TextMeshProUGUI>();
            tmp.text = text;
            tmp.color = Color.white;
            tmp.fontSize = 18;
            tmp.alignment = TextAlignmentOptions.Center;
            return obj;
        }

        private static void PopulateSBGLPage(GameObject page)
        {
            var plugin = UnityEngine.Object.FindFirstObjectByType<CompetitivePluginCheck>();
            string currentId = (!string.IsNullOrEmpty(plugin?.ResolvedID) && plugin.ResolvedID != "None") ? plugin.ResolvedID : plugin?.ConfigPlayerId;
            bool isLinked = !string.IsNullOrEmpty(currentId) && currentId != "PASTE_ID_HERE" && currentId != "None";

            VerticalLayoutGroup vlg = page.GetComponent<VerticalLayoutGroup>() ?? page.AddComponent<VerticalLayoutGroup>();
            vlg.padding = new RectOffset(60, 60, 20, 20); vlg.spacing = 15f; vlg.childAlignment = TextAnchor.UpperCenter;
            vlg.childControlHeight = vlg.childForceExpandHeight = false;

            CreateText(page.transform, "<b>SBG LEAGUE INTEGRATION</b>", new Color(0.16f, 0.99f, 0.75f), 32, 50);

            if (isLinked)
            {
                CreateText(page.transform, "<color=#222222>--- ACCOUNT ACTIVE ---</color>", Color.black, 18, 30);
                
                var profileBtn = CreateButton(page.transform, "VIEW LEAGUE PROFILE", new Color(0.12f, 0.45f, 0.35f), 350, 45);
                profileBtn.GetComponent<Button>().onClick.AddListener(() => { Application.OpenURL($"https://sbgleague.com/PlayerProfile?id={currentId}"); });
                
                // Create account header with profile picture and user info
                GameObject accountHeaderObj = new GameObject("AccountHeader", typeof(RectTransform), typeof(HorizontalLayoutGroup));
                accountHeaderObj.transform.SetParent(page.transform, false);
                RectTransform headerRect = accountHeaderObj.GetComponent<RectTransform>();
                headerRect.sizeDelta = new Vector2(500, 80);
                
                HorizontalLayoutGroup hlg = accountHeaderObj.GetComponent<HorizontalLayoutGroup>();
                hlg.padding = new RectOffset(0, 0, 5, 5);
                hlg.spacing = 15f;
                hlg.childAlignment = TextAnchor.MiddleCenter;
                hlg.childControlHeight = hlg.childControlWidth = false;
                hlg.childForceExpandHeight = hlg.childForceExpandWidth = false;
                
                // Add profile picture
                Texture2D profilePic = UnifiedPlugin.GetProfilePicture();
                if (profilePic != null)
                {
                    GameObject picObj = new GameObject("ProfilePic", typeof(RectTransform), typeof(RawImage));
                    picObj.transform.SetParent(accountHeaderObj.transform, false);
                    RawImage picImage = picObj.GetComponent<RawImage>();
                    picImage.texture = profilePic;
                    RectTransform picRect = picObj.GetComponent<RectTransform>();
                    picRect.sizeDelta = new Vector2(65, 65);
                }
                
                // Add username/ID text
                GameObject textObj = new GameObject("UserInfo", typeof(RectTransform), typeof(TextMeshProUGUI));
                textObj.transform.SetParent(accountHeaderObj.transform, false);
                RectTransform textRect = textObj.GetComponent<RectTransform>();
                textRect.sizeDelta = new Vector2(300, 80);
                
                TextMeshProUGUI userText = textObj.GetComponent<TextMeshProUGUI>();
                userText.text = $"<b><size=32>{plugin?.ResolvedName ?? "Found"}</size></b>\n<color=#555555><size=18>ID: {currentId}</size></color>";
                userText.alignment = TextAlignmentOptions.Center;
                userText.verticalAlignment = VerticalAlignmentOptions.Middle;
                userText.color = Color.black;
                userText.textWrappingMode = TMPro.TextWrappingModes.NoWrap;

                // RECENT MATCHES
                CreateText(page.transform, "<b>RECENT MATCH HISTORY</b>", new Color(0.12f, 0.65f, 0.55f), 24, 40);
                if (plugin != null && plugin._recentMatches != null && plugin._recentMatches.Count > 0)
                {
                    foreach (var m in plugin._recentMatches)
                    {
                        var lineObj = CreateText(page.transform, m.match_summary ?? "", Color.black, 14, 25);
                        var tmp = lineObj.GetComponent<TextMeshProUGUI>();
                        if (tmp != null)
                        {
                            tmp.textWrappingMode = TextWrappingModes.NoWrap;
                            tmp.overflowMode = TextOverflowModes.Overflow;
                            tmp.alignment = TextAlignmentOptions.Center;
                            tmp.raycastTarget = false;
                        }
                    }
                }
                else CreateText(page.transform, "No matches found.", Color.gray, 14, 25);

                // PRO SERIES EVENTS
                CreateText(page.transform, "<b>PRO SERIES EVENTS</b>", new Color(0.12f, 0.65f, 0.55f), 24, 40);
                if (plugin != null && plugin._upcomingEvents != null && plugin._upcomingEvents.Count > 0)
                {
                    foreach (var e in plugin._upcomingEvents)
                    {
                        string d = DateTime.TryParse(e.event_date, out DateTime dt) ? dt.ToString("MM/dd") : "";
                        CreateText(page.transform, $"<color=#111111>{e.name}</color> - <size=14>{d}</size>", Color.black, 18, 25);
                    }
                }
                else CreateText(page.transform, "No upcoming events scheduled.", Color.gray, 16, 25);

                // Refresh Button
                CreateButton(page.transform, "REFRESH / AUTO-DETECT", new Color(0.2f, 0.2f, 0.25f), 350, 40).GetComponent<Button>().onClick.AddListener(() =>
                {
                    if (plugin != null) { plugin.ConfigPlayerId = "PASTE_ID_HERE"; plugin.ResolvedID = "None"; plugin.TriggerManualSync(); }
                });
            }
            else
            {
                // Manual Setup Logic
                CreateText(page.transform, "<color=#444444>--- MANUAL SETUP REQUIRED ---</color>", Color.black, 18, 30);
                CreateButton(page.transform, "FIND MY PLAYER ID", new Color(0.12f, 0.12f, 0.12f), 350, 45).GetComponent<Button>().onClick.AddListener(() => Application.OpenURL("https://sbgleague.com/AccountSettings"));
                
                GameObject inputBase = new GameObject("Box", typeof(RectTransform), typeof(Image));
                inputBase.transform.SetParent(page.transform, false);
                inputBase.GetComponent<Image>().color = new Color(0.05f, 0.05f, 0.05f, 1f); 
                inputBase.GetComponent<RectTransform>().sizeDelta = new Vector2(350, 50);
                
                GameObject tObj = new GameObject("T", typeof(RectTransform));
                tObj.transform.SetParent(inputBase.transform, false);
                TextMeshProUGUI tmp = tObj.AddComponent<TextMeshProUGUI>(); 
                tmp.fontSize = 20; tmp.color = Color.white; tmp.alignment = TextAlignmentOptions.Center;
                
                TMP_InputField input = inputBase.AddComponent<TMP_InputField>();
                input.textComponent = tmp; 
                input.text = plugin != null ? plugin.ConfigPlayerId : "";

                CreateButton(page.transform, "SAVE & SYNC PROFILE", new Color(0.1f, 0.6f, 0.45f), 400, 55).GetComponent<Button>().onClick.AddListener(() =>
                {
                    if (plugin != null) { plugin.ConfigPlayerId = input.text; plugin.TriggerManualSync(); }
                });
            } 




            // PRO SERIES EVENTS SECTION (Finished logic)
            CreateText(page.transform, "<b>PRO SERIES EVENTS</b>", new Color(0.12f, 0.65f, 0.55f), 24, 40);
            if (plugin != null && plugin._upcomingEvents.Count > 0)
            {
                foreach (var e in plugin._upcomingEvents)
                {
                    string d = DateTime.TryParse(e.event_date, out DateTime dt) ? dt.ToString("MM/dd") : "";
                    CreateText(page.transform, $"<color=#111111>{e.name}</color> - <size=14>{d}</size>", Color.black, 18, 25);
                }
            }
            else
            {
                CreateText(page.transform, "No upcoming events scheduled.", Color.gray, 16, 25);
            }
        }
    }

    // Captures the lobby name as the game sets it. The write path differs per game build, so
    // each patch resolves its own target and skips itself where that target doesn't exist
    // (see LobbyNameCompat). Clients on the newer build never run the server-side method, so
    // they pick the name up from the LobbyNameSet event and the polling in TryReadLobbyName.

    /// <summary>Retail 1.2.2-657: the name is assigned through the LobbyName property.</summary>
    [HarmonyPatch]
    public static class LobbyNameCapturePatch
    {
        public static bool Prepare() => LobbyNameCompat.PropertySetter != null;
        public static MethodBase TargetMethod() => LobbyNameCompat.PropertySetter;

        public static void Postfix(string value)
        {
            CompetitivePluginCheck._currentLobbyName = value ?? "";
        }
    }

    /// <summary>Playtest 1.2.2-691: the server sets the name here, and returns what it applied.</summary>
    [HarmonyPatch]
    public static class LobbyNameSanitizeCapturePatch
    {
        public static bool Prepare() => LobbyNameCompat.SanitizeSetter != null;
        public static MethodBase TargetMethod() => LobbyNameCompat.SanitizeSetter;

        public static void Postfix(string __result)
        {
            if (!string.IsNullOrWhiteSpace(__result))
                CompetitivePluginCheck._currentLobbyName = __result;
        }
    }
}

