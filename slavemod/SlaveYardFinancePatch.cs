using System;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.GameComponents;

namespace SlaveSystemPlus
{
    [HarmonyPatch]
    internal static class SlaveYardFinancePatch
    {
        [HarmonyPrepare]
        private static bool Prepare()
        {
            bool hasTarget = TargetMethod() != null;
            if (!hasTarget)
            {
                SlaveModLog.Write(
                    "SlaveYardFinancePatch skipped: CalculateClanIncomeInternal overload was not found.");
            }
            return hasTarget;
        }

        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(
                typeof(DefaultClanFinanceModel),
                "CalculateClanIncomeInternal",
                new Type[]
                {
                    typeof(Clan),
                    typeof(ExplainedNumber).MakeByRefType(),
                    typeof(bool),
                    typeof(bool)
                });
        }

        [HarmonyPostfix]
        private static void Postfix(
            Clan __0,
            ref ExplainedNumber __1)
        {
            if (__0 == null ||
                __0 != Clan.PlayerClan ||
                Campaign.Current == null)
            {
                return;
            }

            SlaveSystemCampaignBehavior behavior =
                Campaign.Current.GetCampaignBehavior
                    <SlaveSystemCampaignBehavior>();

            if (behavior != null)
            {
                behavior.AddSlaveYardIncome(__0, ref __1);
            }
        }
    }
}