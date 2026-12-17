using System;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.Localization;

namespace SlaveSystemPlus
{
    internal static class PartyCharacterPriceHarmonyPatch
    {
        private const string PartyCharacterVmTypeName =
            "TaleWorlds.CampaignSystem.ViewModelCollection.Party.PartyCharacterVM";

        private static Harmony _harmony;
        private static PropertyInfo _characterProperty;
        private static bool _installed;

        public static bool Install()
        {
            if (_installed)
                return true;

            Type vmType = AccessTools.TypeByName(
                PartyCharacterVmTypeName);

            if (vmType == null)
                return false;

            BindingFlags flags =
                BindingFlags.Instance |
                BindingFlags.Public |
                BindingFlags.NonPublic;

            PropertyInfo nameProperty =
                vmType.GetProperty("Name", flags);

            MethodInfo nameGetter = nameProperty == null
                ? null
                : nameProperty.GetGetMethod(true);

            _characterProperty =
                vmType.GetProperty("Character", flags);

            MethodInfo postfix = typeof(PartyCharacterPriceHarmonyPatch)
                .GetMethod(
                    "NameGetterPostfix",
                    BindingFlags.Static | BindingFlags.NonPublic);

            if (nameGetter == null ||
                _characterProperty == null ||
                postfix == null)
            {
                return false;
            }

            _harmony = new Harmony(
                "SlaveSystemPlus.PartyRowPrice");

            _harmony.Patch(
                nameGetter,
                null,
                new HarmonyMethod(postfix));

            _installed = true;
            return true;
        }

        private static void NameGetterPostfix(
            object __instance,
            ref string __result)
        {
            // PartyCharacterVM.Name is evaluated by the game's regular party UI
            // as well as our market transfer screen. Never let this optional
            // label decoration break construction/refresh of a normal party row.
            try
            {
                if (__instance == null ||
                    string.IsNullOrEmpty(__result) ||
                    _characterProperty == null)
                {
                    return;
                }

                CharacterObject character =
                    _characterProperty.GetValue(__instance, null)
                    as CharacterObject;

                int price;
                if (!SlaveMarketPriceContext.TryGetPrice(
                        character,
                        out price))
                {
                    return;
                }

                bool isIndividualHero =
                    character.IsHero || character.HeroObject != null;

                TextObject pricedName = isIndividualHero
                    ? new TextObject(
                        "{=SSP_MARKET_ROW_PRICE_HERO}{PRICE} denars — {NAME}")
                    : new TextObject(
                        "{=SSP_MARKET_ROW_PRICE_TROOP}{PRICE} denars each — {NAME}");

                pricedName.SetTextVariable("PRICE", price);
                pricedName.SetTextVariable("NAME", __result);
                __result = pricedName.ToString();
            }
            catch
            {
                // Harmony postfixes must not propagate a UI-only decoration failure.
            }
        }
    }
}