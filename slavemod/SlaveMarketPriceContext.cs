using System;
using TaleWorlds.CampaignSystem;

namespace SlaveSystemPlus
{
    internal static class SlaveMarketPriceContext
    {
        private static Func<CharacterObject, int> _priceResolver;

        public static void Activate(
            Func<CharacterObject, int> priceResolver)
        {
            _priceResolver = priceResolver;
        }

        public static void Deactivate()
        {
            _priceResolver = null;
        }

        public static bool TryGetPrice(
            CharacterObject character,
            out int price)
        {
            Func<CharacterObject, int> resolver = _priceResolver;

            if (resolver == null || character == null)
            {
                price = 0;
                return false;
            }

            try
            {
                int resolvedPrice = resolver(character);

                if (resolvedPrice <= 0)
                {
                    price = 0;
                    return false;
                }

                price = resolvedPrice;
                return true;
            }
            catch
            {
                price = 0;
                return false;
            }
        }
    }
    }