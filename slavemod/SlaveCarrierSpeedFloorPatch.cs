using System;
using System.Collections.Concurrent;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem.Party;

[HarmonyPatch]
internal static class SlaveCarrierSpeedFloorPatch
{
    private const float MinimumSpeed = 3f;

    private static readonly ConcurrentDictionary<string, byte> RegisteredCarrierIds =
        new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

    internal static void Register(MobileParty party)
    {
        if (party == null || string.IsNullOrEmpty(party.StringId))
        {
            return;
        }

        RegisteredCarrierIds[party.StringId] = 0;
    }

    internal static void Unregister(string partyId)
    {
        if (string.IsNullOrEmpty(partyId))
            return;

        byte ignored;
        RegisteredCarrierIds.TryRemove(partyId, out ignored);
    }

    internal static void Unregister(MobileParty party)
    {
        if (party != null)
            Unregister(party.StringId);
    }

    [HarmonyPrepare]
    private static bool Prepare()
    {
        bool hasTarget = TargetMethod() != null;
        if (!hasTarget)
        {
            SlaveSystemPlus.SlaveModLog.Write(
                "SlaveCarrierSpeedFloorPatch skipped: CalculateSpeedForPartyUnified was not found.");
        }
        return hasTarget;
    }

    private static MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(MobileParty), "CalculateSpeedForPartyUnified");
    }

    private static void Postfix(MobileParty __instance, ref float __result)
    {
        if (__instance == null || string.IsNullOrEmpty(__instance.StringId))
        {
            return;
        }

        byte ignored;
        if (RegisteredCarrierIds.TryGetValue(__instance.StringId, out ignored) &&
            __result < MinimumSpeed)
        {
            __result = MinimumSpeed;
        }
    }
}