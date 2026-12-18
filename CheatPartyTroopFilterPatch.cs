using System;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Roster;

namespace SlaveSystemPlus
{
    // يُثبَّت تلقائياً عبر Harmony.PatchAll (لا يعتمد على استدعاء خارجي)،
    // حتى لو كان ملف SubModule.cs في مشروع البناء قديماً.
    [HarmonyPatch]
    internal static class CheatPartyTroopFilterPatch
    {
        internal const string BuildStamp = "2026-12-18a";

        // الهدف الحقيقي (مؤكد من تقارير الكراش والتعديلات المشابهة):
        // PartyScreenManager.GetRosterWithAllGameTroops. نبقي المرشح
        // القديم كخطة بديلة للإصدارات المختلفة.
        private static readonly string[] CandidateTypeNames =
        {
            "TaleWorlds.CampaignSystem.Party.PartyScreenManager",
            "Helpers.PartyScreenHelper"
        };

        private const string TargetMethodName = "GetRosterWithAllGameTroops";

        private static MethodBase _target;
        private static bool _installed;

        // Harmony يستدعي Prepare أولاً: false = تخطي الكلاس بهدوء (بدون خطأ).
        private static bool Prepare()
        {
            if (_installed)
                return false;

            _target = ResolveTarget();

            if (_target == null)
            {
                SlaveModLog.Write(
                    "Cheat troop filter (build " + BuildStamp +
                    ") NOT installed: target not found.");
                return false;
            }

            _installed = true;
            SlaveModLog.Write(
                "Cheat troop filter (build " + BuildStamp +
                ") installed on " + _target);
            return true;
        }

        private static MethodBase TargetMethod()
        {
            return _target;
        }

        // استدعاء اختياري من SubModule.cs (للتوافق) — يكتشف إن كان
        // PatchAll قد سبقه فلا يثبّت مرتين.
        internal static bool Install(Harmony harmony)
        {
            try
            {
                if (_installed)
                {
                    SlaveModLog.Write(
                        "Cheat troop filter (build " + BuildStamp +
                        ") already active via PatchAll.");
                    return true;
                }

                _target = ResolveTarget();

                if (_target == null)
                {
                    SlaveModLog.Write(
                        "Cheat troop filter (build " + BuildStamp +
                        ") NOT installed: target not found.");
                    return false;
                }

                MethodInfo postfix = AccessTools.Method(
                    typeof(CheatPartyTroopFilterPatch),
                    nameof(Postfix));

                if (postfix == null)
                {
                    SlaveModLog.Write(
                        "Cheat troop filter (build " + BuildStamp +
                        ") NOT installed: postfix not found.");
                    return false;
                }

                harmony.Patch(
                    _target,
                    null,
                    new HarmonyMethod(postfix));

                _installed = true;
                SlaveModLog.Write(
                    "Cheat troop filter (build " + BuildStamp +
                    ") installed on " + _target);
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

        private static MethodBase ResolveTarget()
        {
            foreach (string typeName in CandidateTypeNames)
            {
                Type candidateType = AccessTools.TypeByName(typeName);

                if (candidateType == null)
                    continue;

                MethodInfo target = AccessTools.Method(
                    candidateType,
                    TargetMethodName);

                if (target != null)
                    return target;
            }

            return null;
        }

        private static void Postfix(ref TroopRoster __result)
        {
            // لا تدع أي فشل في التصفية يكسر شاشة البارتي أبداً.
            try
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
            catch (Exception exception)
            {
                SlaveModLog.Exception(
                    "CheatPartyTroopFilterPatch.Postfix",
                    exception);
            }
        }
    }
}
