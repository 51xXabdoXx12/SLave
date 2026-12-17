using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.MountAndBlade;

namespace SlaveSystemPlus
{
    /// <summary>
    /// The scene name marker caches a hero's original lord/enemy styling.
    /// Track heroes recruited from the yard and update their live marker each
    /// frame once they are genuinely companions in the player's party.
    /// </summary>
    internal static class SlaveLeaderNameMarkerRegistry
    {
        private static readonly HashSet<Hero> RecruitedHeroes =
            new HashSet<Hero>();

        internal static void Register(Hero hero)
        {
            if (hero != null)
                RecruitedHeroes.Add(hero);
        }

        internal static bool Contains(Hero hero)
        {
            return hero != null && RecruitedHeroes.Contains(hero);
        }

        internal static bool HasHeroes
        {
            get { return RecruitedHeroes.Count > 0; }
        }
    }

    [HarmonyPatch]
    internal static class SlaveLeaderNameMarkerPatch
    {
        private const string MarkerVmTypeName =
            "SandBox.ViewModelCollection.Missions.NameMarker." +
            "MissionNameMarkerVM";
        private const string MarkerTargetTypeName =
            "SandBox.ViewModelCollection.Missions.NameMarker." +
            "Targets.MissionAgentMarkerTargetVM";

        private static Type _markerType;
        private static PropertyInfo _targetsProperty;
        private static PropertyInfo _targetProperty;
        private static PropertyInfo _iconTypeProperty;
        private static PropertyInfo _nameTypeProperty;
        private static PropertyInfo _isEnemyProperty;
        private static PropertyInfo _isFriendlyProperty;
        private static bool _disabledAfterError;

        internal static void RegisterRecruitedHero(Hero hero)
        {
            SlaveLeaderNameMarkerRegistry.Register(hero);
        }

        private static bool Prepare()
        {
            Type vmType = AccessTools.TypeByName(MarkerVmTypeName);
            _markerType = AccessTools.TypeByName(MarkerTargetTypeName);
            if (vmType == null || _markerType == null)
            {
                SlaveModLog.Write(
                    "SlaveLeaderNameMarkerPatch skipped: mission marker view-model type unavailable.");
                return false;
            }

            _targetsProperty = AccessTools.Property(vmType, "Targets");
            _targetProperty = AccessTools.Property(_markerType, "Target");
            _iconTypeProperty = AccessTools.Property(_markerType, "IconType");
            _nameTypeProperty = AccessTools.Property(_markerType, "NameType");
            _isEnemyProperty = AccessTools.Property(_markerType, "IsEnemy");
            _isFriendlyProperty = AccessTools.Property(_markerType, "IsFriendly");

            return AccessTools.Method(vmType, "Tick", new[] { typeof(float) }) != null &&
                   _targetsProperty != null && _targetProperty != null &&
                   _iconTypeProperty != null && _nameTypeProperty != null &&
                   _isEnemyProperty != null && _isFriendlyProperty != null;
        }

        private static MethodBase TargetMethod()
        {
            Type vmType = AccessTools.TypeByName(MarkerVmTypeName);
            return AccessTools.Method(vmType, "Tick", new[] { typeof(float) });
        }

        private static void Postfix(object __instance)
        {
            if (_disabledAfterError ||
                !SlaveLeaderNameMarkerRegistry.HasHeroes ||
                __instance == null)
                return;

            try
            {
                IEnumerable targets = _targetsProperty.GetValue(__instance, null)
                    as IEnumerable;
                if (targets == null)
                    return;

                foreach (object marker in targets)
                {
                    if (marker == null || !_markerType.IsInstanceOfType(marker))
                        continue;

                    Agent agent = _targetProperty.GetValue(marker, null) as Agent;
                    if (agent == null || !agent.IsActive())
                        continue;

                    CharacterObject character = agent.Character as CharacterObject;
                    Hero hero = character != null ? character.HeroObject : null;
                    if (!SlaveLeaderNameMarkerRegistry.Contains(hero) ||
                        !hero.IsAlive ||
                        hero.CompanionOf != Clan.PlayerClan ||
                        hero.PartyBelongedTo != MobileParty.MainParty)
                        continue;

                    // Remove the stale lord marker styling and render the
                    // recruited companion as a friendly character immediately.
                    _iconTypeProperty.SetValue(marker, "character", null);
                    _nameTypeProperty.SetValue(marker, "Friendly", null);
                    _isEnemyProperty.SetValue(marker, false, null);
                    _isFriendlyProperty.SetValue(marker, true, null);
                }
            }
            catch (Exception exception)
            {
                _disabledAfterError = true;
                SlaveModLog.Exception(
                    "SlaveLeaderNameMarkerPatch.Postfix", exception);
            }
        }
    }
}