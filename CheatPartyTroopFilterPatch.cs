using System;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Roster;

namespace SlaveSystemPlus
{
    internal static class CheatPartyTroopFilterPatch
    {
        internal static bool Install(Harmony harmony)
        {
            try
            {
                Type helperType =
                    AccessTools.TypeByName("Helpers.PartyScreenHelper");

                MethodInfo target = helperType == null
                    ? null
                    : AccessTools.Method(
                        helperType,
                        "GetRosterWithAllGameTroops");

                MethodInfo postfix = AccessTools.Method(
                    typeof(CheatPartyTroopFilterPatch),
                    nameof(Postfix));

                if (target == null || postfix == null)
                {
                    SlaveModLog.Write(
                        "Cheat troop filter not installed: target not found.");
                    return false;
                }

                harmony.Patch(
                    target,
                    null,
                    new HarmonyMethod(postfix));

                SlaveModLog.Write(
                    "Cheat troop filter installed on " + target);
                return true;
            }
            catch (Exception exception)
            {
                SlaveModLog.Exception(
                    "CheatPartyTroopFilterPatch.Install",
                    exception);
                return false;
            }
        }

        private static void Postfix(ref TroopRoster __result)
        {
            if (__result == null)
                return;

            TroopRoster filtered =
                TroopRoster.CreateDummyTroopRoster();

            foreach (TroopRosterElement entry
                     in __result.GetTroopRoster())
            {
                CharacterObject character = entry.Character;

                if (character == null || entry.Number <= 0)
                    continue;

                string id = character.StringId ?? string.Empty;

                // وحدات هذا المود فقط تُستبعد من قائمة قوات الغش.
                if (id.StartsWith(
                        "ssp_slave_",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                filtered.AddToCounts(character, entry.Number);
            }

            __result = filtered;
        }
    }
}