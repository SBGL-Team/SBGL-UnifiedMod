using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using System.Collections.Generic;
using SBGL.UnifiedMod.Core;

namespace SBGL.UnifiedMod.Patches
{
    [HarmonyPatch]
    public static class RulePatches
    {
        /// <summary>
        /// HostRuleset value for the Driving Range 2V2 button. It applies the 2v2 rules and sets
        /// the team 2v2 match type, so the result uploads as an official 2v2 with Red/Blue
        /// rosters. Submission is refused unless the in-game teams are two a side.
        /// </summary>
        public const string HOST_RULESET_2V2 = "ranked_2v2";

        /// <summary>
        /// Set by the NO RULESET button: rules are off for this lobby only, and it clears when
        /// the host picks another ruleset or returns to the main menu. Deliberately not saved to
        /// config — a stray click shouldn't leave every future match unenforced. The saved
        /// "Apply Rulesets" setting is the lasting off switch for when rules misbehave.
        /// </summary>
        public static bool SuspendedForLobby = false;

        private static ManualLogSource _logger = null;
        private static BepInEx.Configuration.ConfigEntry<bool> _applyRulesets = null;

        public static void SetLogger(ManualLogSource logger)
        {
            _logger = logger;
        }

        public static void SetApplyRulesetsConfig(BepInEx.Configuration.ConfigEntry<bool> applyRulesets)
        {
            _applyRulesets = applyRulesets;
        }

        private static void Log(string message)
        {
            if (_logger != null)
                _logger.LogInfo($"[RulePatches] {message}");
        }

        private static void LogError(string message)
        {
            if (_logger != null)
                _logger.LogError($"[RulePatches] {message}");
        }

        /// <summary>
        /// Hook after MatchSetupRules.Initialize on the server. On the host,
        /// MatchSetupMenu.OnStartClient does nothing: the menu loads Lobby.json asynchronously,
        /// and once that finishes it runs rules.Initialize(), which resets every rule to the saved
        /// preset unless that preset is Custom. Anything applied before this point is wiped, so
        /// this is the first moment the rules can be set and stay set. It runs once per scene
        /// (the Driving Range and every hole).
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(MatchSetupRules), nameof(MatchSetupRules.Initialize))]
        public static void PatchMatchSetupRulesInitialize(MatchSetupRules __instance)
        {
            try
            {
                if (__instance == null || !__instance.isServer) return;

                var menu = SingletonNetworkBehaviour<MatchSetupMenu>.HasInstance
                    ? SingletonNetworkBehaviour<MatchSetupMenu>.Instance
                    : Object.FindAnyObjectByType<MatchSetupMenu>();
                if (menu == null)
                {
                    LogError("MatchSetupMenu not found after rules initialized");
                    return;
                }

                // The saved setting is the escape hatch for when rule enforcement itself is
                // misbehaving, so it wins everywhere, including matches from the queue.
                if (!(_applyRulesets?.Value ?? true))
                {
                    Log("Apply Rulesets is turned off in the mod settings — skipping rule enforcement");
                    return;
                }

                // The NO RULESET button only covers the host's own lobby. A match the league's
                // matchmaking created still plays by the league rules.
                bool fromMatchmaking = SBGLeagueAutomation.SBGLPlugin.IsRankedTriggered;
                if (SuspendedForLobby && !fromMatchmaking)
                {
                    Log("NO RULESET selected for this lobby — skipping rule enforcement");
                    return;
                }

                string matchType = PlayerPrefs.GetString("MatchType", "");
                bool isManagedMatch = Season2RuleSet.IsManagedMatchType(matchType)
                    || (!string.IsNullOrEmpty(matchType) && matchType.Contains("season_1"))
                    || string.Equals(matchType, Season1RuleSet.MATCH_TYPE_CASUAL, System.StringComparison.OrdinalIgnoreCase);
                if (!isManagedMatch)
                {
                    Log($"Not a managed ruleset match (MatchType='{matchType}'), skipping");
                    return;
                }

                var matchSetup = __instance;

                Log($"=== APPLYING SEASON {SeasonRuleSets.Current.Season} RULES (rules initialized) ===");
                Log($"  Website Season: {(SeasonRuleSets.WebsiteSeason > 0 ? SeasonRuleSets.WebsiteSeason.ToString() : "unknown")}");
                Log($"  Match Type: {matchType}");
                Log($"  Host Ruleset: {PlayerPrefs.GetString("HostRuleset", "ranked")}");

                ApplyRulesToMatchSetup(matchSetup);
                ApplyCourseSelection(menu);
                // Queue matches are held to their format; a host's own lobby keeps its mode
                ApplyGameMode(menu, enforceRankedSingles: fromMatchmaking);

                Log($"============================");
            }
            catch (System.Exception ex)
            {
                LogError($"Exception in PatchMatchSetupRulesInitialize: {ex}");
            }
        }

        /// <summary>
        /// Applies Season 1 rules to a MatchSetupRules instance using the game's own private API.
        /// Uses IgnoresAccessChecksTo("GameAssembly") for direct private member access.
        /// Modelled on https://github.com/ryaghain/CustomRulesPresets
        /// </summary>
        public static void ApplyRulesToMatchSetup(MatchSetupRules matchSetup)
        {
            string hostRuleset = PlayerPrefs.GetString("HostRuleset", "ranked");
            bool isProSeries = hostRuleset == "pro_series";
            bool isCasual    = hostRuleset == "casual";

            // Reset to Classic first so our values override any previous state cleanly.
            matchSetup.SetPreset(MatchSetupRules.Preset.Classic);
            Log("✓ Reset to Classic preset");

            // All formats use the same base settings (game defaults) with
            // only Wind, Comeback, and WhiteFlag overridden.
            var season = SeasonRuleSets.Current;
            Dictionary<MatchSetupRules.Rule, float> rulesDict;
            if (isCasual)
                rulesDict = season.GetCasualRules();
            else if (isProSeries)
                rulesDict = season.GetProSeriesRules();
            else
                rulesDict = season.GetRankedRules();

            // 2v2 has its own rules on top of ranked. This covers both a 2v2 from the queue,
            // which arrives as a team match type, and a host picking 2V2 on the Driving Range.
            // 3v3, 4v4 and singles are untouched.
            string matchType = PlayerPrefs.GetString("MatchType", "");
            bool is2v2 = hostRuleset == HOST_RULESET_2V2 || Season2RuleSet.GetTeamSize(matchType) == 2;
            if (is2v2 && season.GetTwoVsTwoOverrides != null)
            {
                foreach (var kvp in season.GetTwoVsTwoOverrides())
                    rulesDict[kvp.Key] = kvp.Value;
                Log("  2v2 ruleset: applying 2v2 rule overrides");
            }

            int appliedCount = 0;
            foreach (var kvp in rulesDict)
            {
                try
                {
                    matchSetup.SetValue(kvp.Key, kvp.Value);

                    if (matchSetup.onOffDropdownLookup.TryGetValue(kvp.Key, out var dropdown))
                        dropdown.SetValue((!matchSetup.GetValueAsBoolInternal(kvp.Key)) ? 1 : 0);
                    else if (matchSetup.sliderLookup.TryGetValue(kvp.Key, out var slider))
                        slider.SetValue(matchSetup.GetValueInternal(kvp.Key));
                    else if (matchSetup.dropdownLookup.TryGetValue(kvp.Key, out var multiDropdown))
                        multiDropdown.SetValue((int)matchSetup.GetValueInternal(kvp.Key));

                    matchSetup.UpdateRule(kvp.Key);
                    Log($"  ✓ Set {kvp.Key} = {kvp.Value}");
                    appliedCount++;
                }
                catch (System.Exception ex)
                {
                    LogError($"  ✗ Failed to set {kvp.Key}: {ex.Message}");
                }
            }

            // Mark the rules as Custom. Setting values directly leaves the preset on Classic, and
            // the game treats a non-Custom preset as "use the defaults": the next scene's
            // Lobby.json load and rules.Initialize() would both reset everything to Classic.
            matchSetup.SetPreset(MatchSetupRules.Preset.Custom);

            Log($"✓ Applied {appliedCount}/{rulesDict.Count} Season {season.Season} rules, preset Custom (item weights at game defaults)");
        }

        public static void ApplyCourseSelection(MatchSetupMenu menu)
        {
            string hostRuleset = PlayerPrefs.GetString("HostRuleset", "ranked");
            bool isProSeries = hostRuleset == "pro_series";
            bool isCasual = hostRuleset == "casual";

            // Pro Series and Casual: maps are set manually — skip all course selection logic
            if (isProSeries)
            {
                Log("  Pro Series: skipping course selection (maps set manually)");
                return;
            }

            if (isCasual)
            {
                Log("  Casual: skipping course selection (maps set manually)");
                return;
            }

            var allHoles = GameManager.AllCourses.allHoles;
            var season = SeasonRuleSets.Current;

            // Every hole except the ones banned this season
            var bannedNames = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var course in season.BannedCourses)
                bannedNames.Add(course.Name);

            var eligibleHoles = new System.Collections.Generic.List<HoleData>();
            var matchedNames = new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            foreach (var hole in allHoles)
            {
                if (bannedNames.Contains(hole.name))
                    matchedNames.Add(hole.name);
                else
                    eligibleHoles.Add(hole);
            }

            // A banned name that matches no hole asset silently bans nothing — surface it loudly.
            foreach (var name in bannedNames)
            {
                if (!matchedNames.Contains(name))
                    LogError($"  [UNMATCHED] Banned name '{name}' not found in allHoles — check MapPoolConfig spelling");
            }

            if (eligibleHoles.Count == 0)
            {
                LogError("  No eligible holes found — aborting course selection");
                return;
            }

            // Inject all holes into CustomCourseData and switch to custom mode
            MatchSetupMenu.CustomCourseData.OverrideHoles(eligibleHoles.ToArray());
            menu.SetCourse(-1);

            // Enable random order and set the season's hole count (team matches come through here too)
            int numHoles = season.RankedNumHoles;
            menu.NetworkrandomEnabled = true;
            if (menu.courseRandomToggle != null)
                menu.courseRandomToggle.isOn = true;
            menu.NetworkrandomCupNumHoles = numHoles;
            if (menu.numberOfHolesSlider != null)
                menu.numberOfHolesSlider.value = numHoles;

            Log($"  ✓ Season {season.Season}: set {eligibleHoles.Count} eligible holes ({matchedNames.Count} banned excluded), random order ON, {numHoles} holes");
        }

        /// <summary>
        /// Puts the lobby in the game mode the ruleset calls for, the same way the host's Game
        /// Mode dropdown does. The 2V2 button and any team match type from the queue switch to
        /// Teams. Ranked singles switches to Free For All, but only when the host clicks RANKED
        /// or the match came from the queue: a lobby that merely opens on the default ranked
        /// ruleset keeps the host's own mode. Casual and Pro Series never change it. Server
        /// only; the game redistributes teams and updates the Steam lobby data from its hook.
        /// </summary>
        public static void ApplyGameMode(MatchSetupMenu menu, bool enforceRankedSingles)
        {
            if (menu == null || !menu.isServer) return;

            string hostRuleset = PlayerPrefs.GetString("HostRuleset", "ranked");
            string matchType = PlayerPrefs.GetString("MatchType", "");
            bool isTeamMatch = hostRuleset == HOST_RULESET_2V2 || Season2RuleSet.GetTeamSize(matchType) >= 2;

            GameMode wanted;
            if (isTeamMatch)
                wanted = GameMode.Teams;
            else if (hostRuleset == "ranked" && enforceRankedSingles)
                wanted = GameMode.FreeForAll;
            else
                return;

            if (menu.gameMode == wanted)
            {
                Log($"  Game mode already {wanted}");
                return;
            }

            try
            {
                menu.NetworkgameMode = wanted;
                // The server-side hook updates the lobby but not the host's own dropdown
                if (menu.gameModeDropdown != null)
                    menu.gameModeDropdown.SetValue((int)wanted);
                Log($"  ✓ Game mode set to {wanted} (ruleset '{hostRuleset}', match type '{matchType}')");
            }
            catch (System.Exception ex)
            {
                LogError($"  ✗ Failed to set game mode to {wanted}: {ex.Message}");
            }
        }
    }
}
